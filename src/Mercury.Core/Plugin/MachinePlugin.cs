using Mercury.Core.Groups.Store;

namespace Mercury.Core.Plugin;

/// <summary>A profile on the machine and its home (where its <c>plugins/</c> folder is).</summary>
public sealed record PluginProfile(string Name, string Home);

/// <summary>One profile's copy of the plugin: the version its <c>plugin.yaml</c> names, or null when it has none.</summary>
public sealed record PluginCopy(string Profile, string Home, string? Version);

/// <summary>What installing needs from one machine: its profiles, its files (the dashboard file API) and Hermes's own switch
/// for a plugin (<c>plugins.manage</c> toggle), plus its gateway restart.</summary>
public interface IPluginMachine
{
    IMachineFiles Files { get; }

    Task<IReadOnlyList<PluginProfile>> ProfilesAsync(CancellationToken ct);

    /// <summary>Turns the plugin on for the profile; true when Hermes says its gateway must restart to load it.</summary>
    Task<bool> EnableAsync(string profile, CancellationToken ct);

    Task RestartAsync(CancellationToken ct);
}

public enum PluginState { Unknown, Checking, NotInstalled, Outdated, Current, Failed }

public enum PluginPhase { None, Confirm, Installing, Done, Failed, ConfirmRestart, Restarting }

/// <summary>The machine menu's plugin row: its label and whether choosing it starts an install or update.</summary>
public sealed record PluginMenuItem(string Label, bool Actionable);

/// <summary>
/// The Mercury plugin on one machine: which version each profile has (read from its installed <c>plugin.yaml</c>), and the
/// install/update flow, which asks first, writes the files into every profile that lacks the current version, turns the plugin
/// on for each through Hermes, and says whether the gateway must restart (Hermes's answer, or an update: a running gateway keeps
/// the old code loaded). A restart is offered after its own confirm. Rules: <c>docs/mercury-plugin.md</c>.
/// </summary>
public sealed class MachinePlugin(string id, string label, Func<IPluginMachine?> machine, string? bundled = null, IReadOnlyList<PluginFile>? files = null)
{
    private readonly Lock _lock = new();
    private readonly string _bundled = bundled ?? MercuryPluginPackage.Version;
    private readonly IReadOnlyList<PluginFile> _files = files ?? MercuryPluginPackage.Files;
    private IReadOnlyList<PluginCopy> _copies = [];

    public string Id => id;

    public string Label => label;

    /// <summary>The version this Mercury ships.</summary>
    public string Bundled => _bundled;

    public PluginState State { get; private set; }

    public PluginPhase Phase { get; private set; }

    /// <summary>Why the check or the install failed, in plain words.</summary>
    public string? Error { get; private set; }

    /// <summary>What the install is doing now.</summary>
    public string? Progress { get; private set; }

    /// <summary>The gateway must restart before new sessions get the installed version.</summary>
    public bool RestartNeeded { get; private set; }

    /// <summary>Profiles written by the last install.</summary>
    public IReadOnlyList<string> Written { get; private set; } = [];

    public IReadOnlyList<PluginCopy> Copies { get { lock (_lock) return _copies; } }

    /// <summary>The lowest version installed on any profile, or null when none has it.</summary>
    public string? Installed => Copies.Select(c => c.Version).OfType<string>().OrderBy(v => v, Comparer<string>.Create(PluginManifest.Compare)).FirstOrDefault();

    /// <summary>The profiles an install would write: no copy, or an older one.</summary>
    public IReadOnlyList<PluginCopy> Pending => [.. Copies.Where(c => c.Version is null || PluginManifest.Compare(c.Version, _bundled) < 0)];

    public event Action? Changed;

    private void Set(Action change)
    {
        change();
        Changed?.Invoke();
    }

    /// <summary>Reads every profile's installed <c>plugin.yaml</c> (reads only).</summary>
    public async Task CheckAsync(CancellationToken ct = default)
    {
        if (machine() is not { } m)
        {
            Set(() => State = PluginState.Unknown);
            return;
        }
        Set(() => State = PluginState.Checking);
        try
        {
            var profiles = await m.ProfilesAsync(ct).ConfigureAwait(false);
            var copies = new List<PluginCopy>();
            foreach (var p in profiles)
                copies.Add(new PluginCopy(p.Name, p.Home, PluginManifest.Version(await m.Files.ReadTextAsync(PluginPaths.File(p.Home, "plugin.yaml"), ct).ConfigureAwait(false))));
            lock (_lock) _copies = copies;
            Set(() =>
            {
                Error = null;
                State = copies.Count == 0 ? PluginState.Failed
                    : copies.All(c => c.Version is null) ? PluginState.NotInstalled
                    : Pending.Count > 0 ? PluginState.Outdated
                    : PluginState.Current;
                if (copies.Count == 0) Error = $"{label} reported no agents.";
            });
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Set(() => (State, Error) = (PluginState.Failed, $"Couldn't read the plugin on {label}: {e.Message}"));
        }
    }

    private bool Busy => Phase is PluginPhase.Installing or PluginPhase.Restarting;

    /// <summary>Asks first: shows the confirm (nothing is written until <see cref="ConfirmAsync"/>).</summary>
    public void RequestInstall()
    {
        if (Busy || State is not (PluginState.NotInstalled or PluginState.Outdated)) return;
        Set(() => (Phase, Error) = (PluginPhase.Confirm, null));
    }

    /// <summary>Closes the confirm or a result.</summary>
    public void Dismiss()
    {
        if (Busy) return;
        Set(() => Phase = PluginPhase.None);
    }

    /// <summary>The confirm's Install/Update: writes each pending profile's copy, turns the plugin on for it, then reads again.</summary>
    public async Task ConfirmAsync(CancellationToken ct = default)
    {
        if (Phase != PluginPhase.Confirm || machine() is not { } m) return;
        var pending = Pending;
        var update = pending.Any(c => c.Version is not null);
        Set(() => (Phase, Progress, RestartNeeded) = (PluginPhase.Installing, "Writing the plugin…", false));
        var written = new List<string>();
        var failures = new List<string>();
        var restart = update;
        foreach (var copy in pending)
        {
            try
            {
                Set(() => Progress = $"Writing the plugin for {copy.Profile}…");
                await m.Files.MkdirAsync(PluginPaths.Dir(copy.Home), ct).ConfigureAwait(false);
                foreach (var file in _files) await m.Files.WriteTextAsync(PluginPaths.File(copy.Home, file.Name), file.Text, ct).ConfigureAwait(false);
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

/// <summary>The words of the plugin's menu row, confirm and results.</summary>
public static class PluginWording
{
    /// <summary>"Install Mercury plugin", "Update Mercury plugin (vX → vY)", "Mercury plugin vX"; null while unknown or failed.</summary>
    public static string? MenuLabel(MachinePlugin plugin) => plugin.State switch
    {
        PluginState.NotInstalled => "Install Mercury plugin",
        PluginState.Outdated => $"Update Mercury plugin (v{plugin.Installed} → v{plugin.Bundled})",
        PluginState.Current => $"Mercury plugin v{plugin.Installed}",
        _ => null,
    };

    /// <summary>The menu row: actionable when there is something to install.</summary>
    public static PluginMenuItem? MenuItem(MachinePlugin plugin) =>
        MenuLabel(plugin) is { } text ? new PluginMenuItem(text, plugin.State is PluginState.NotInstalled or PluginState.Outdated) : null;

    /// <summary>One line per profile the confirm would change: "scribe: install v0.2.0", "default: update v0.1.0 → v0.2.0".</summary>
    public static IReadOnlyList<string> PlanLines(MachinePlugin plugin) =>
        [.. plugin.Pending.Select(c => c.Version is { } from ? $"{c.Profile}: update v{from} → v{plugin.Bundled}" : $"{c.Profile}: install v{plugin.Bundled}")];

    public const string ConfirmBody =
        "Writes the plugin into each agent's plugins folder on that machine and turns it on there (Hermes's plugins.enabled). " +
        "It serves group rules from the group store and adds board tools for groups with a task board. New sessions pick it up.";

    public const string RestartBody = "Restarting the gateway interrupts running chats on that machine. New sessions then load the plugin.";

    public static string RestartNote(string machineLabel) => $"Restart the gateway on {machineLabel} so it loads the new plugin.";
}
