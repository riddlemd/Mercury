using Mercury.Core.Gateway.Health;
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

    /// <summary>The gateway's supervisor and whether a turn is running on it (reads only).</summary>
    Task<GatewayFacts> GatewayAsync(CancellationToken ct);

    Task RestartAsync(CancellationToken ct);
}

/// <summary>What Mercury may do about the gateway restart an install needs: <see cref="Unread"/> until the machine was asked,
/// <see cref="Ready"/> (a service brings it back: restart when idle), <see cref="NeedsService"/> (no service: the person installs one)
/// or <see cref="Unknown"/> (the supervisor couldn't be read: Mercury doesn't restart).</summary>
public enum RestartPlan { Unread, Ready, NeedsService, Unknown }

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

    /// <summary>How long one try of the check may take before it counts as slow (a dropped request otherwise left it Checking).
    /// Generous: Hermes answers each agent's plugin list from a full catalogue scan, which takes many seconds on a slow machine.</summary>
    public TimeSpan CheckTimeout { get; set; } = TimeSpan.FromSeconds(90);

    /// <summary>How many tries a slow machine gets before the check fails.</summary>
    public int SlowTries { get; set; } = 3;

    /// <summary>The pause before trying a slow machine again.</summary>
    public TimeSpan SlowRetryDelay { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>The machine is slow to answer and the check is trying again: still checking, not an error.</summary>
    public bool Slow { get; private set; }

    /// <summary>Which try a slow check is on (2 = the first retry).</summary>
    public int Try { get; private set; }

    private const int ParallelFileReads = 3;

    /// <summary>A line for the peer log about how a check try went (which try, how many agents it read, how long it took).</summary>
    public event Action<string>? Note;

    public PluginPhase Phase { get; private set; }

    /// <summary>Why the check or the install failed, in plain words.</summary>
    public string? Error { get; private set; }

    /// <summary>What the install is doing now.</summary>
    public string? Progress { get; private set; }

    /// <summary>The gateway must restart before new sessions get the installed version.</summary>
    public bool RestartNeeded { get; private set; }

    /// <summary>The gateway was restarted by something other than this flow (the machine warning's button): no restart is owed any more.</summary>
    public void MarkRestarted()
    {
        if (!RestartNeeded) return;
        Set(() => (RestartNeeded, RestartPlan, RestartNote) = (false, RestartPlan.Unread, null));
    }

    /// <summary>Whether Mercury may restart the gateway for this install, read once the install finished.</summary>
    public RestartPlan RestartPlan { get; private set; }

    /// <summary>Why a restart that was asked for didn't happen (the gateway stayed busy), in plain words.</summary>
    public string? RestartNote { get; private set; }

    /// <summary>How long to wait between looks at a busy gateway before restarting it.</summary>
    public TimeSpan RestartPoll { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>How many looks at a busy gateway before the restart is given up.</summary>
    public int RestartMaxPolls { get; set; } = 120;

    /// <summary>How many looks for a new gateway after the restart was asked for.</summary>
    public int RestartMaxBackPolls { get; set; } = 36;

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

    /// <summary>A new connection (or none): what was read belongs to the old one, so the machine is read again. A machine that was
    /// ready stays usable meanwhile (a laptop waking from sleep reconnects every machine, and a slow one would otherwise sit gated
    /// for a minute); the read that follows gates it if anything changed. Any other answer is dropped and the machine waits for the read.</summary>
    public void Forget()
    {
        if (_settled == PluginState.Current)
        {
            Set(() => Error = null);
            return;
        }
        lock (_lock) _copies = [];
        Set(() => (State, _settled, Error) = (PluginState.Unknown, PluginState.Unknown, null));
    }

    /// <summary>At startup: the machine was ready last time (for this bundled version), so it opens at once and is read again in the
    /// background. Never overrides an answer this session already read.</summary>
    public void Remember(bool ready)
    {
        if (!ready || _settled != PluginState.Unknown) return;
        Set(() => _settled = PluginState.Current);
    }

    /// <summary>The last answer a finished read gave (what <see cref="Gate"/> follows).</summary>
    public PluginState Settled => _settled;

    /// <summary>Reads every profile's installed <c>plugin.yaml</c> and whether Hermes has it on (reads only).</summary>
    public async Task CheckAsync(CancellationToken ct = default)
    {
        if (machine() is not { } m)
        {
            Set(() => (State, _settled) = (PluginState.Unknown, PluginState.Unknown));
            return;
        }
        Set(() => (State, Slow, Try) = (PluginState.Checking, false, 1));
        // What this check already learned: a try that runs out of time keeps it, so the next try asks only the rest.
        var known = new Dictionary<string, PluginCopy>(StringComparer.Ordinal);
        for (var attempt = 1; ; attempt++)
        {
            var started = DateTimeOffset.UtcNow;
            // A dropped request can hang or arrive as a "cancelled" error; only the caller's own cancel may leave the check unfinished.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(CheckTimeout);
            try
            {
                var copies = await ReadCopiesAsync(m, known, deadline.Token).ConfigureAwait(false);
                Note?.Invoke($"check try {attempt} done: {copies.Count} agents in {(DateTimeOffset.UtcNow - started).TotalSeconds:0.0} s");
                lock (_lock) _copies = copies;
                var gaps = copies.Select(c => c.GapFor(_bundled)).ToList();
                var state = copies.Count == 0 ? PluginState.Failed
                    : gaps.All(g => g == PluginGap.NotInstalled) ? PluginState.NotInstalled
                    : gaps.All(g => g == PluginGap.None) ? PluginState.Current
                    : gaps.All(g => g is PluginGap.None or PluginGap.TurnedOff) ? PluginState.TurnedOff
                    : PluginState.Outdated;
                Set(() => (State, _settled, Error, Slow) = (state, state, copies.Count == 0 ? $"{label} reported no agents." : null, false));
                return;
            }
            catch (Exception e) when (!ct.IsCancellationRequested && IsSlow(e, deadline))
            {
                Note?.Invoke($"check try {attempt} slow: {known.Count} agents read in {(DateTimeOffset.UtcNow - started).TotalSeconds:0.0} s");
                if (attempt >= SlowTries)
                {
                    var waited = CheckTimeout.TotalSeconds * SlowTries;
                    Set(() => (State, _settled, Error, Slow) = (PluginState.Failed, PluginState.Failed,
                        $"{label} didn't answer the plugin check in {SlowTries} tries ({waited:0} s in all). It may be busy or asleep: check again once it answers.", false));
                    return;
                }
                // A slow answer is not a broken plugin: keep the last known answer (a ready machine stays usable) and try again.
                var next = attempt + 1;
                Set(() => (State, Error, Slow, Try) = (_settled is PluginState.Unknown or PluginState.Checking ? PluginState.Checking : _settled, null, true, next));
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                Set(() => (State, _settled, Error, Slow) = (PluginState.Failed, PluginState.Failed, $"Couldn't read the plugin on {label}: {e.Message}", false));
                return;
            }
            await Task.Delay(SlowRetryDelay, ct).ConfigureAwait(false);
        }
    }

    // Our own deadline, a transport timeout surfacing as a cancel, or the gateway's own request timeout.
    private static bool IsSlow(Exception e, CancellationTokenSource deadline) =>
        e is OperationCanceledException or TimeoutException || deadline.IsCancellationRequested
        || e is Gateway.GatewayRpcException { Reason: "request_timeout" };

    // Versions and whether the plugin is on are cheap file reads (plugin.yaml, config.yaml), read a few side by side. Only a config
    // the reader can't be sure of asks Hermes's plugin list, which scans the whole plugin catalogue per call: one agent at a time,
    // since parallel scans slow a slow machine past every deadline.
    private static async Task<List<PluginCopy>> ReadCopiesAsync(IPluginMachine m, Dictionary<string, PluginCopy> known, CancellationToken ct)
    {
        var profiles = await m.ProfilesAsync(ct).ConfigureAwait(false);
        using var gate = new SemaphoreSlim(ParallelFileReads);
        var reads = await Task.WhenAll(profiles.Select(async p =>
        {
            if (known.TryGetValue(KnownKey(p), out var done)) return (done.Version, (bool?)null);
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var version = PluginManifest.Version(await m.Files.ReadTextAsync(PluginPaths.File(p.Home, "plugin.yaml"), ct).ConfigureAwait(false));
                if (version is null) return (version, (bool?)false);
                string? config;
                try { config = await m.Files.ReadTextAsync(StorePaths.Join(p.Home, "config.yaml"), ct).ConfigureAwait(false); }
                catch (MachineFilesException) { config = null; }
                return (version, PluginConfig.IsOn(config, MercuryPluginPackage.Key));
            }
            finally { gate.Release(); }
        })).ConfigureAwait(false);
        var copies = new List<PluginCopy>(profiles.Count);
        for (var i = 0; i < profiles.Count; i++)
        {
            var p = profiles[i];
            if (!known.TryGetValue(KnownKey(p), out var copy))
            {
                var (version, on) = reads[i];
                copy = new PluginCopy(p.Name, p.Home, version, on ?? await m.IsOnAsync(p.Name, ct).ConfigureAwait(false));
                known[KnownKey(p)] = copy;
            }
            copies.Add(copy);
        }
        return copies;
    }

    private static string KnownKey(PluginProfile p) => p.Name + "\n" + p.Home;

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
        var plan = restart && written.Count > 0 ? await PlanAsync(m, ct).ConfigureAwait(false) : RestartPlan.Unread;
        Set(() =>
        {
            (Written, RestartNeeded, Progress, RestartPlan, RestartNote) = (written, restart && written.Count > 0, null, plan, null);
            (Phase, Error) = failures.Count == 0 ? (PluginPhase.Done, (string?)null)
                : (PluginPhase.Failed, $"Not installed for {string.Join("; ", failures)}");
        });
    }

    /// <summary>Whether the gateway may be restarted for an install: only when a service brings it back. A gateway that can't be read
    /// is held back like one without a service, so the person is asked instead.</summary>
    private async Task<RestartPlan> PlanAsync(IPluginMachine m, CancellationToken ct)
    {
        try { return ToPlan((await m.GatewayAsync(ct).ConfigureAwait(false)).Supervision); }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { return RestartPlan.Unknown; }
    }

    private static RestartPlan ToPlan(GatewaySupervision supervision) => supervision switch
    {
        GatewaySupervision.Installed => RestartPlan.Ready,
        GatewaySupervision.None => RestartPlan.NeedsService,
        _ => RestartPlan.Unknown,
    };

    /// <summary>Asks before restarting the gateway. Not asked at all when no service would bring it back.</summary>
    public void RequestRestart()
    {
        if (!RestartNeeded || Busy || RestartPlan is RestartPlan.NeedsService or RestartPlan.Unknown) return;
        Set(() => Phase = PluginPhase.ConfirmRestart);
    }

    /// <summary>The confirm's Restart: waits until no chat runs on the machine, then restarts it (<see cref="SafeGatewayRestart"/>).
    /// A gateway with no service, or whose supervisor can't be read, is left running and the install stays "restart needed".</summary>
    public async Task ConfirmRestartAsync(CancellationToken ct = default)
    {
        if (Phase != PluginPhase.ConfirmRestart || machine() is not { } m) return;
        Set(() => (Phase, Progress, RestartNote) = (PluginPhase.Restarting, null, null));
        try
        {
            RestartPlan plan = RestartPlan.Ready;
            string? kind = null;
            var restart = new SafeGatewayRestart(async token =>
            {
                var facts = await m.GatewayAsync(token).ConfigureAwait(false);
                plan = ToPlan(facts.Supervision);
                kind = facts.ServiceKind;
                return facts;
            }, m.RestartAsync) { Poll = RestartPoll, MaxPolls = RestartMaxPolls, MaxBackPolls = RestartMaxBackPolls, Progress = text => Set(() => Progress = text) };
            var outcome = await restart.RunAsync(ct).ConfigureAwait(false);
            if (outcome == RestartOutcome.NotBack)
            {
                Set(() => (Phase, Progress, Error, RestartNeeded, RestartPlan) = (PluginPhase.Failed, null, PluginWording.NotBack(label, kind), true, plan));
                return;
            }
            Set(() =>
            {
                (Phase, Progress, Error) = (PluginPhase.Done, null, null);
                (RestartNeeded, RestartPlan) = outcome == RestartOutcome.Restarted ? (false, RestartPlan) : (true, plan);
                RestartNote = outcome == RestartOutcome.StillBusy ? PluginWording.StillBusy(label) : null;
            });
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Set(() => (Phase, Progress, Error) = (PluginPhase.Failed, null, $"Couldn't restart the gateway on {label}: {e.Message}"));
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

    public const string RestartBody = "Waits for running chats to finish first.";

    public static string RestartNote(string machineLabel) => $"Restart the gateway on {machineLabel} to load it.";

    public static string StillBusy(string machineLabel) => $"Chats are still running on {machineLabel}, so its gateway wasn't restarted. Try again when they finish.";

    /// <summary>What to tell the person after a safe restart ended as <paramref name="outcome"/>; null when it worked.</summary>
    public static string? OutcomeNote(RestartOutcome outcome, string machineLabel, string? serviceKind) => outcome switch
    {
        RestartOutcome.Restarted => null,
        RestartOutcome.NoService => NeedsService(machineLabel),
        RestartOutcome.ServiceUnknown => UnknownService(machineLabel),
        RestartOutcome.NotBack => NotBack(machineLabel, serviceKind),
        _ => StillBusy(machineLabel),
    };

    /// <summary>The gateway was asked to restart but no new one answered: says so and gives the command that starts it, by service kind.</summary>
    public static string NotBack(string machineLabel, string? serviceKind) =>
        $"{machineLabel}'s gateway was asked to restart but no new one came up, so the machine isn't answering. On {machineLabel}, run: {StartCommand(serviceKind)}";

    /// <summary>The command that starts a stopped gateway under its service: the scheduled task on Windows, else Hermes's own.</summary>
    public static string StartCommand(string? serviceKind) =>
        string.Equals(serviceKind, "windows", StringComparison.OrdinalIgnoreCase) ? "schtasks /Run /TN Hermes_Gateway" : "hermes gateway start";

    /// <summary>Why Mercury leaves a restart to the person when the gateway has no service: a restart would stop it and nothing would start it again.</summary>
    public static string NeedsService(string machineLabel) =>
        $"{machineLabel}'s gateway isn't set up to come back by itself, so Mercury won't restart it. On {machineLabel}, run hermes gateway install, then hermes gateway start.";

    public static string UnknownService(string machineLabel) =>
        $"Mercury couldn't tell how {machineLabel}'s gateway runs, so it won't restart it. Restart it yourself on {machineLabel}: hermes gateway restart.";
}
