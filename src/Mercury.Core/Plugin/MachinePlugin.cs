using Mercury.Core.Groups.Store;

namespace Mercury.Core.Plugin;

/// <summary>A profile on the machine and its home (where its <c>plugins/</c> folder is).</summary>
public sealed record PluginProfile(string Name, string Home);

/// <summary>One profile's copy of the plugin: the version its <c>plugin.yaml</c> names (null when it has none) and whether Hermes
/// has it turned on for that profile.</summary>
public sealed record PluginCopy(string Profile, string Home, string? Version, bool On = true)
{
    /// <summary>What this profile lacks against <paramref name="bundled"/>: the plugin, a current copy, or the switch.</summary>
    public PluginGap GapFor(string bundled) =>
        Version is null ? PluginGap.NotInstalled
        : PluginManifest.Compare(Version, bundled) < 0 ? PluginGap.Outdated
        : !On ? PluginGap.TurnedOff
        : PluginGap.None;
}

public enum PluginGap { None, NotInstalled, Outdated, TurnedOff }

/// <summary>Whether a machine is usable: Open (plugin ready, or not connected), Checking (connected, not read yet) or Blocked.</summary>
public enum PluginGate { Open, Checking, Blocked }

/// <summary>What installing needs from one machine: its profiles, its files (the dashboard file API) and Hermes's own switch
/// for a plugin (<c>plugins.manage</c> list and toggle), plus its gateway restart.</summary>
public interface IPluginMachine
{
    IMachineFiles Files { get; }

    Task<IReadOnlyList<PluginProfile>> ProfilesAsync(CancellationToken ct);

    /// <summary>Whether Hermes has the plugin turned on for the profile.</summary>
    Task<bool> IsOnAsync(string profile, CancellationToken ct);

    /// <summary>Turns the plugin on for the profile; true when Hermes says its gateway must restart to load it.</summary>
    Task<bool> EnableAsync(string profile, CancellationToken ct);

    Task RestartAsync(CancellationToken ct);
}

public enum PluginState { Unknown, Checking, NotInstalled, Outdated, TurnedOff, Current, Failed }

public enum PluginPhase { None, Confirm, Installing, Done, Failed, ConfirmRestart, Restarting }

/// <summary>The machine menu's plugin row: its label and whether choosing it starts an install or update.</summary>
public sealed record PluginMenuItem(string Label, bool Actionable);

/// <summary>
/// The Mercury plugin on one machine, which Mercury requires: which version each profile has (read from its installed
/// <c>plugin.yaml</c>) and whether Hermes has it on there. Any gap gates the machine (<see cref="Gate"/>) until the install/update
/// flow, which asks first, writes the files into every profile that lacks the current version, turns the plugin on for each through
/// Hermes, and says whether the gateway must restart (Hermes's answer, or an update: a running gateway keeps the old code loaded).
/// A restart is offered after its own confirm. Rules: <c>docs/mercury-plugin.md</c>.
/// </summary>
/// <param name="connected">Whether the machine is connected now; a connected machine not read yet is <see cref="PluginGate.Checking"/>.</param>
public sealed class MachinePlugin(string id, string label, Func<IPluginMachine?> machine, string? bundled = null, IReadOnlyList<PluginFile>? files = null, Func<bool>? connected = null)
{
    private readonly Lock _lock = new();
    private readonly string _bundled = bundled ?? MercuryPluginPackage.Version;
    private readonly IReadOnlyList<PluginFile> _files = files ?? MercuryPluginPackage.Files;
    private IReadOnlyList<PluginCopy> _copies = [];
    private PluginState _settled;

    public string Id => id;

    public string Label => label;

    /// <summary>The version this Mercury ships.</summary>
    public string Bundled => _bundled;

    public PluginState State { get; private set; }

    /// <summary>How long one check may take before it fails as "didn't answer" (a dropped request otherwise left it Checking).</summary>
    public TimeSpan CheckTimeout { get; set; } = TimeSpan.FromSeconds(45);

    public PluginPhase Phase { get; private set; }

    /// <summary>Why the check or the install failed, in plain words.</summary>
    public string? Error { get; private set; }

    /// <summary>What the install is doing now.</summary>
    public string? Progress { get; private set; }

    /// <summary>The gateway must restart before new sessions get the installed version.</summary>
    public bool RestartNeeded { get; private set; }

    /// <summary>Profiles written or turned on by the last install.</summary>
    public IReadOnlyList<string> Written { get; private set; } = [];

    public IReadOnlyList<PluginCopy> Copies { get { lock (_lock) return _copies; } }

    /// <summary>The lowest version installed on any profile, or null when none has it.</summary>
    public string? Installed => Copies.Select(c => c.Version).OfType<string>().OrderBy(v => v, Comparer<string>.Create(PluginManifest.Compare)).FirstOrDefault();

    /// <summary>The profiles an install would change: no copy, an older one, or one turned off.</summary>
    public IReadOnlyList<PluginCopy> Pending => [.. Copies.Where(c => c.GapFor(_bundled) != PluginGap.None)];

    /// <summary>Whether Mercury may use the machine. A re-check keeps the last answer until it ends, so a ready machine never flickers.</summary>
    public PluginGate Gate => _settled switch
    {
        PluginState.Current => PluginGate.Open,
        PluginState.NotInstalled or PluginState.Outdated or PluginState.TurnedOff or PluginState.Failed => PluginGate.Blocked,
        _ => (connected?.Invoke() ?? machine() is not null) ? PluginGate.Checking : PluginGate.Open,
    };

    public event Action? Changed;

    private void Set(Action change)
    {
        change();
        Changed?.Invoke();
    }

    /// <summary>A new connection (or none): what was read belongs to the old one, so the machine is read again before use.</summary>
    public void Forget()
    {
        lock (_lock) _copies = [];
        Set(() => (State, _settled, Error) = (PluginState.Unknown, PluginState.Unknown, null));
    }

    /// <summary>Reads every profile's installed <c>plugin.yaml</c> and whether Hermes has it on (reads only).</summary>
    public async Task CheckAsync(CancellationToken ct = default)
    {
        if (machine() is not { } m)
        {
            Set(() => (State, _settled) = (PluginState.Unknown, PluginState.Unknown));
            return;
        }
        Set(() => State = PluginState.Checking);
        // A dropped request can hang or arrive as a "cancelled" error; only the caller's own cancel may leave the check unfinished.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(CheckTimeout);
        try
        {
            var profiles = await m.ProfilesAsync(deadline.Token).ConfigureAwait(false);
            var copies = new List<PluginCopy>();
            foreach (var p in profiles)
            {
                var version = PluginManifest.Version(await m.Files.ReadTextAsync(PluginPaths.File(p.Home, "plugin.yaml"), deadline.Token).ConfigureAwait(false));
                copies.Add(new PluginCopy(p.Name, p.Home, version, version is not null && await m.IsOnAsync(p.Name, deadline.Token).ConfigureAwait(false)));
            }
            lock (_lock) _copies = copies;
            var gaps = copies.Select(c => c.GapFor(_bundled)).ToList();
            var state = copies.Count == 0 ? PluginState.Failed
                : gaps.All(g => g == PluginGap.NotInstalled) ? PluginState.NotInstalled
                : gaps.All(g => g == PluginGap.None) ? PluginState.Current
                : gaps.All(g => g is PluginGap.None or PluginGap.TurnedOff) ? PluginState.TurnedOff
                : PluginState.Outdated;
            Set(() => (State, _settled, Error) = (state, state, copies.Count == 0 ? $"{label} reported no agents." : null));
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            Set(() => (State, _settled, Error) = (PluginState.Failed, PluginState.Failed, $"{label} didn't answer the plugin check in {CheckTimeout.TotalSeconds:0} s."));
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            Set(() => (State, _settled, Error) = (PluginState.Failed, PluginState.Failed, $"Couldn't read the plugin on {label}: {e.Message}"));
        }
    }

    private bool Busy => Phase is PluginPhase.Installing or PluginPhase.Restarting;

    /// <summary>Asks first: shows the confirm (nothing is written until <see cref="ConfirmAsync"/>).</summary>
    public void RequestInstall()
    {
        if (Busy || State is not (PluginState.NotInstalled or PluginState.Outdated or PluginState.TurnedOff)) return;
        Set(() => (Phase, Error) = (PluginPhase.Confirm, null));
    }

    /// <summary>The setup card's button: the card already lists what changes, so pressing it is the confirm.</summary>
    public Task InstallAsync(CancellationToken ct = default)
    {
        RequestInstall();
        return ConfirmAsync(ct);
    }

    /// <summary>Closes the confirm or a result.</summary>
    public void Dismiss()
    {
        if (Busy) return;
        Set(() => Phase = PluginPhase.None);
    }

    /// <summary>The confirm's Install/Update/Turn on: writes each pending profile's copy (a turned-off current copy is only switched
    /// on), turns the plugin on for it, then reads again.</summary>
    public async Task ConfirmAsync(CancellationToken ct = default)
    {
        if (Phase != PluginPhase.Confirm || machine() is not { } m) return;
        var pending = Pending;
        var restart = pending.Any(c => c.GapFor(_bundled) == PluginGap.Outdated);
        Set(() => (Phase, Progress, RestartNeeded) = (PluginPhase.Installing, "Writing the plugin…", false));
        var written = new List<string>();
        var failures = new List<string>();
        foreach (var copy in pending)
        {
            try
            {
                if (copy.GapFor(_bundled) != PluginGap.TurnedOff)
                {
                    Set(() => Progress = $"Writing the plugin for {copy.Profile}…");
                    await m.Files.MkdirAsync(PluginPaths.Dir(copy.Home), ct).ConfigureAwait(false);
                    foreach (var file in _files) await m.Files.WriteTextAsync(PluginPaths.File(copy.Home, file.Name), file.Text, ct).ConfigureAwait(false);
                }
                Set(() => Progress = $"Turning it on for {copy.Profile}…");
                if (await m.EnableAsync(copy.Profile, ct).ConfigureAwait(false)) restart = true;
                written.Add(copy.Profile);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                failures.Add($"{copy.Profile}: {e.Message}");
            }
        }
        await CheckAsync(ct).ConfigureAwait(false);
        Set(() =>
        {
            (Written, RestartNeeded, Progress) = (written, restart && written.Count > 0, null);
            (Phase, Error) = failures.Count == 0 ? (PluginPhase.Done, (string?)null)
                : (PluginPhase.Failed, $"Not installed for {string.Join("; ", failures)}");
        });
    }

    /// <summary>Asks before restarting the gateway (running chats there are interrupted).</summary>
    public void RequestRestart()
    {
        if (!RestartNeeded || Busy) return;
        Set(() => Phase = PluginPhase.ConfirmRestart);
    }

    public async Task ConfirmRestartAsync(CancellationToken ct = default)
    {
        if (Phase != PluginPhase.ConfirmRestart || machine() is not { } m) return;
        Set(() => Phase = PluginPhase.Restarting);
        try
        {
            await m.RestartAsync(ct).ConfigureAwait(false);
            Set(() => (Phase, RestartNeeded, Error) = (PluginPhase.Done, false, null));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Set(() => (Phase, Error) = (PluginPhase.Failed, $"Couldn't restart the gateway on {label}: {e.Message}"));
        }
    }
}

/// <summary>The words of the plugin's menu row, gate card, confirm and results.</summary>
public static class PluginWording
{
    private static bool Any(MachinePlugin plugin, PluginGap gap) => plugin.Pending.Any(c => c.GapFor(plugin.Bundled) == gap);

    /// <summary>The button: Update when an agent has an older copy, Install when one has none, else Turn on.</summary>
    public static string Action(MachinePlugin plugin) =>
        Any(plugin, PluginGap.Outdated) ? "Update" : Any(plugin, PluginGap.NotInstalled) ? "Install" : "Turn on";

    /// <summary>What one agent lacks, for the gate card: "not installed", "v0.1.0 → v0.2.0", "turned off" (or "ready").</summary>
    public static string GapText(PluginCopy copy, string bundled) => copy.GapFor(bundled) switch
    {
        PluginGap.NotInstalled => "not installed",
        PluginGap.Outdated => $"v{copy.Version} → v{bundled}",
        PluginGap.TurnedOff => "turned off",
        _ => "ready",
    };

    public static string GateTitle(string machineLabel) => $"Mercury needs its plugin on {machineLabel}";

    /// <summary>"Install Mercury plugin", "Update Mercury plugin (vX → vY)", "Turn on Mercury plugin", "Mercury plugin vX"; null while
    /// unknown or failed.</summary>
    public static string? MenuLabel(MachinePlugin plugin) => plugin.State switch
    {
        PluginState.NotInstalled => "Install Mercury plugin",
        PluginState.Outdated => Any(plugin, PluginGap.Outdated) ? $"Update Mercury plugin (v{plugin.Installed} → v{plugin.Bundled})" : "Install Mercury plugin",
        PluginState.TurnedOff => "Turn on Mercury plugin",
        PluginState.Current => $"Mercury plugin v{plugin.Installed}",
        _ => null,
    };

    /// <summary>The menu row: actionable when there is something to install or turn on.</summary>
    public static PluginMenuItem? MenuItem(MachinePlugin plugin) =>
        MenuLabel(plugin) is { } text ? new PluginMenuItem(text, plugin.State is PluginState.NotInstalled or PluginState.Outdated or PluginState.TurnedOff) : null;

    /// <summary>One line per profile the confirm would change: "scribe: install v0.2.0", "default: update v0.1.0 → v0.2.0", "helper: turn on".</summary>
    public static IReadOnlyList<string> PlanLines(MachinePlugin plugin) =>
    [
        .. plugin.Pending.Select(c => c.GapFor(plugin.Bundled) switch
        {
            PluginGap.Outdated => $"{c.Profile}: update v{c.Version} → v{plugin.Bundled}",
            PluginGap.TurnedOff => $"{c.Profile}: turn on",
            _ => $"{c.Profile}: install v{plugin.Bundled}",
        }),
    ];

    public const string ConfirmBody = "Adds the plugin to each agent below and turns it on.";

    public const string GateBody = "Group rules and board tools come through this plugin. This machine's chats stay closed until it's installed.";

    public const string RestartBody = "Running chats on that machine are interrupted.";

    public static string RestartNote(string machineLabel) => $"Restart the gateway on {machineLabel} to load it.";
}
