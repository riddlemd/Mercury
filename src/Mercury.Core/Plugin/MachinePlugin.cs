using Mercury.Core.Gateway.Health;
using Mercury.Core.Groups.Store;

namespace Mercury.Core.Plugin;

/// <summary>A profile on the machine and its home (where its <c>plugins/</c> folder is).</summary>
public sealed record PluginProfile(string Name, string Home);

/// <summary>One profile's copy of the plugin: the version its <c>plugin.yaml</c> names (null when it has none), whether Hermes
/// has it turned on for that profile, and whether its files are the bundled ones (<paramref name="Intact"/>; only checked when
/// the version is the bundled one).</summary>
public sealed record PluginCopy(string Profile, string Home, string? Version, bool On = true, bool Intact = true)
{
    /// <summary>What this profile lacks against <paramref name="bundled"/>: the plugin, a current copy, or the switch. A copy that
    /// names the bundled version but whose files differ (an install cut off part way, a hand edit) is outdated: it gets rewritten.</summary>
    public PluginGap GapFor(string bundled) =>
        Version is null ? PluginGap.NotInstalled
        : PluginManifest.Compare(Version, bundled) is var order && (order < 0 || order == 0 && !Intact) ? PluginGap.Outdated
        : !On ? PluginGap.TurnedOff
        : PluginGap.None;

    /// <summary>Its version as shown: "0.7.4", or "0.7.4, incomplete" when its files aren't that version's.</summary>
    public string? Shown => Version is null || Intact ? Version : $"{Version}, incomplete";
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

    /// <summary>Starts the full gateway (<c>POST /api/gateway/start</c>), replacing a sessions-only stand-in; a machine without the route
    /// restarts instead.</summary>
    Task StartGatewayAsync(CancellationToken ct) => RestartAsync(ct);

    /// <summary>Hermes's list of what runs on the machine (<c>GET /api/hermes/update/active-work</c>); null when the machine has no such
    /// route (an older Hermes). Other failures throw.</summary>
    Task<Updates.ActiveWork?> ActiveWorkAsync(CancellationToken ct) => Task.FromResult<Updates.ActiveWork?>(null);
}

/// <summary>What Mercury may do about the gateway restart an install needs: <see cref="Unread"/> until the machine was asked,
/// <see cref="Ready"/> (a service brings it back: restart when idle), <see cref="NeedsService"/> (no service: the person installs one)
/// or <see cref="Unknown"/> (the supervisor couldn't be read: Mercury doesn't restart).</summary>
public enum RestartPlan { Unread, Ready, NeedsService, Unknown }

public enum PluginState { Unknown, Checking, NotInstalled, Outdated, TurnedOff, Current, Failed }

/// <summary>Where the install flow is. <see cref="WaitingForIdle"/>: installed, the gateway restart waits for the machine's agents to
/// finish; <see cref="StillBusy"/>: they were still working at the wait's cap, so the person decides; <see cref="CheckingGateway"/>:
/// restarted, reading whether every platform came back; <see cref="PlatformDown"/>: a platform is still parked after the retry.</summary>
public enum PluginPhase { None, Confirm, Installing, Done, Failed, WaitingForIdle, Restarting, StillBusy, CheckingGateway, PlatformDown }

/// <summary>The machine menu's plugin row: its label and whether choosing it starts an install or update.</summary>
public sealed record PluginMenuItem(string Label, bool Actionable);

/// <summary>
/// The Mercury plugin on one machine, which Mercury requires: which version each profile has (read from its installed
/// <c>plugin.yaml</c>) and whether Hermes has it on there. Any gap gates the machine (<see cref="Gate"/>) until the install/update
/// flow, which asks first, writes the files into every profile that lacks the current version, turns the plugin on for each through
/// Hermes, and says whether the gateway must restart (Hermes's answer, or an update: a running gateway keeps the old code loaded).
/// That restart is part of the same confirm: it runs once the machine's agents are idle (<see cref="IdleRestart"/>), and only when a
/// service brings the gateway back; otherwise it is held with the commands. Rules: <c>docs/mercury-plugin.md</c>.
/// </summary>
/// <param name="connected">Whether the machine is connected now; a connected machine not read yet is <see cref="PluginGate.Checking"/>.</param>
public sealed class MachinePlugin(string id, string label, Func<IPluginMachine?> machine, string? bundled = null, IReadOnlyList<PluginFile>? files = null, Func<bool>? connected = null)
{
    /// <summary>This device: its gateway restart cuts Mercury's own connections, so Update all restarts it after the other machines.</summary>
    public bool IsLocal { get; init; }

    /// <summary>The machine is connected now (its plugin may still be unread).</summary>
    public bool IsConnected => connected?.Invoke() ?? machine() is not null;

    /// <summary>Awaited once the install is written and the gateway restart is next, before the wait for idle agents (Update all holds
    /// This device's restart here until every other machine's install finished).</summary>
    public Func<CancellationToken, Task>? BeforeRestart { get; set; }

    /// <summary>The restart is held back by <see cref="BeforeRestart"/>.</summary>
    public bool Holding { get; private set; }

    /// <summary>Holds this machine's socket out of the gateway restart (<c>GatewayService.HoldReconnect</c>): opened when the restart is
    /// asked for, disposed when the check after it ends. Unset where nothing reconnects (a fake machine).</summary>
    public Func<IDisposable>? HoldReconnect { get; set; }

    /// <summary>The restart ended with only Hermes's sessions-only stand-in answering (no messaging, no api_server), after its one retry.</summary>
    public bool SessionsOnly { get; private set; }

    /// <summary>The restart part of the flow runs: waiting for idle agents, restarting, or checking the gateway came back.</summary>
    public bool RestartFlowActive => Phase is PluginPhase.WaitingForIdle or PluginPhase.Restarting or PluginPhase.CheckingGateway;

    private int _recheckOwed;

    /// <summary>
    /// The machine's connection came, went or was replaced. While the restart flow runs nothing is read or forgotten (the restart drops the
    /// connection itself, and a check made on the way back reads a gateway that is not up yet); the re-check is owed and runs when the flow
    /// ends. Otherwise a replaced connection forgets what was read on the old one (<paramref name="fresh"/>) and a connected machine is read.
    /// </summary>
    public Task ConnectionChanged(bool connected, bool fresh = true)
    {
        if (RestartFlowActive)
        {
            if (connected) Interlocked.Exchange(ref _recheckOwed, 1);
            return Task.CompletedTask;
        }
        if (fresh) Forget();
        return connected ? CheckAsync() : Task.CompletedTask;
    }

    private async Task RecheckOwedAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _recheckOwed, 0) == 0 || !IsConnected) return;
        Note?.Invoke("re-check after the restart");
        try { await CheckAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    /// <summary>The platforms still down after the restart and its one retry (phase <see cref="PluginPhase.PlatformDown"/>).</summary>
    public IReadOnlyList<PlatformBreak> Broken { get; private set; } = [];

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

    /// <summary>How many times one file is written before the install gives up on that agent.</summary>
    public int WriteTries { get; set; } = 3;

    /// <summary>The pause after a failed write, doubled each time (tests set it to zero).</summary>
    public TimeSpan WriteRetryDelay { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>A line for the peer log about how a check try went (which try, how many agents it read, how long it took).</summary>
    public event Action<string>? Note;

    public PluginPhase Phase { get; private set; }

    /// <summary>Why the check or the install failed, in plain words.</summary>
    public string? Error { get; private set; }

    /// <summary>What the install is doing now.</summary>
    public string? Progress { get; private set; }

    /// <summary>The gateway must restart before new sessions get the installed version.</summary>
    public bool RestartNeeded { get; private set; }

    /// <summary>The gateway was restarted by something other than this flow (the machine warning's button, another Mercury): no restart is owed any more.</summary>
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

    /// <summary>How long after a restart that left a platform parked to wait before the one retry.</summary>
    public TimeSpan RestartRetryDelay { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How many looks for a new gateway after the restart was asked for.</summary>
    public int RestartMaxBackPolls { get; set; } = 36;

    /// <summary>Profiles written or turned on by the last install.</summary>
    public IReadOnlyList<string> Written { get; private set; } = [];

    public IReadOnlyList<PluginCopy> Copies { get { lock (_lock) return _copies; } }

    /// <summary>The lowest version installed on any profile, or null when none has it.</summary>
    public string? Installed => Copies.Where(c => c.Version is not null)
        .OrderBy(c => c.Version!, Comparer<string>.Create(PluginManifest.Compare)).ThenBy(c => c.Intact).FirstOrDefault()?.Shown;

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
        // A check still running on the old connection must not write its answer over the new one's.
        Interlocked.Increment(ref _ticket);
        if (_settled == PluginState.Current)
        {
            Set(() => (State, Error) = (PluginState.Current, null));
            return;
        }
        lock (_lock) _copies = [];
        Set(() => (State, _settled, Error) = (PluginState.Unknown, PluginState.Unknown, null));
    }

    // Each check (and each Forget) takes the next number; a check whose number is no longer the latest ends without writing anything.
    private int _ticket;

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
        var ticket = Interlocked.Increment(ref _ticket);
        bool Stale() => ticket != Volatile.Read(ref _ticket);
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
                var copies = await ReadCopiesAsync(m, known, _bundled, _files, line => Note?.Invoke(line), deadline.Token).ConfigureAwait(false);
                if (Stale()) return;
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
                if (Stale()) return;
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
            catch (Exception e) when (!ct.IsCancellationRequested && IsDropped(e))
            {
                // The connection closed under the read (the gateway restarts, the machine sleeps): that says nothing about the plugin.
                // Keep the last answer and try again; a later reconnect reads the machine anew.
                if (Stale()) return;
                Note?.Invoke($"check try {attempt} dropped: {Shorten(e.Message)}; keeping the last answer");
                var last = attempt >= SlowTries;
                var next = attempt + 1;
                Set(() => (State, Error, Slow, Try) = (_settled is PluginState.Unknown or PluginState.Checking && !last ? PluginState.Checking : _settled, null, false, next));
                if (last) return;
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                if (Stale()) return;
                Set(() => (State, _settled, Error, Slow) = (PluginState.Failed, PluginState.Failed, $"Couldn't read the plugin on {label}: {e.Message}", false));
                return;
            }
            await Task.Delay(SlowRetryDelay, ct).ConfigureAwait(false);
        }
    }

    private static string Shorten(string text) => text.Length <= 100 ? text : text[..100] + "…";

    /// <summary>A read that failed because the connection closed or dropped: the gateway's socket ("Gateway closed the connection",
    /// "closed before gateway.ready"), or the HTTP/IO layer under a REST or file read (which wraps it). Not a refusal of the credentials.</summary>
    internal static bool IsDropped(Exception e)
    {
        for (var inner = e; inner is not null; inner = inner.InnerException)
        {
            // An HTTP answer (a refusal, a 500) came back over a live connection: not a drop.
            if (inner is Gateway.GatewayAuthException or HttpRequestException { StatusCode: not null }) return false;
            if (inner is Gateway.GatewayDisconnectedException or Gateway.GatewayConnectException or HttpRequestException or IOException
                or System.Net.Sockets.SocketException or System.Net.WebSockets.WebSocketException) return true;
        }
        return false;
    }

    // Our own deadline, a transport timeout surfacing as a cancel, or the gateway's own request timeout.
    private static bool IsSlow(Exception e, CancellationTokenSource deadline) =>
        e is OperationCanceledException or TimeoutException || deadline.IsCancellationRequested
        || e is Gateway.GatewayRpcException { Reason: "request_timeout" };

    // Versions are cheap file reads, read a few side by side. A copy naming the bundled version has the rest of its files read too
    // and compared with the bundled ones by hash, since plugin.yaml alone can't tell a whole install from one cut off part way (an
    // older Mercury wrote plugin.yaml first) or edited by hand; an older copy is outdated anyway, so only its plugin.yaml is read.
    // Whether the plugin is on comes from Hermes's plugin list, which scans the whole plugin catalogue per call: asked one agent at
    // a time, since parallel scans slow a slow machine past every deadline.
    private static async Task<List<PluginCopy>> ReadCopiesAsync(IPluginMachine m, Dictionary<string, PluginCopy> known, string bundled,
        IReadOnlyList<PluginFile> files, Action<string> note, CancellationToken ct)
    {
        var profiles = await m.ProfilesAsync(ct).ConfigureAwait(false);
        using var gate = new SemaphoreSlim(ParallelFileReads);
        async Task<string?> Read(PluginProfile p, string name)
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try { return await m.Files.ReadTextAsync(PluginPaths.File(p.Home, name), ct).ConfigureAwait(false); }
            finally { gate.Release(); }
        }
        var read = await Task.WhenAll(profiles.Select(async p =>
        {
            if (known.TryGetValue(KnownKey(p), out var done)) return (done.Version, done.Intact);
            var manifest = await Read(p, "plugin.yaml").ConfigureAwait(false);
            var version = PluginManifest.Version(manifest);
            if (version is null || PluginManifest.Compare(version, bundled) != 0) return (version, true);
            var installed = new Dictionary<string, string?>(StringComparer.Ordinal) { ["plugin.yaml"] = manifest };
            foreach (var file in files.Where(f => f.Name != "plugin.yaml")) installed[file.Name] = await Read(p, file.Name).ConfigureAwait(false);
            var differs = PluginFiles.Differing(files, installed);
            if (differs.Count > 0) note($"{p.Name}: v{version} on the machine, but {string.Join(", ", differs)} isn't the bundled copy: outdated");
            return (version, differs.Count == 0);
        })).ConfigureAwait(false);
        var copies = new List<PluginCopy>(profiles.Count);
        for (var i = 0; i < profiles.Count; i++)
        {
            var p = profiles[i];
            if (!known.TryGetValue(KnownKey(p), out var copy))
            {
                var (version, intact) = read[i];
                copy = new PluginCopy(p.Name, p.Home, version, version is not null && await m.IsOnAsync(p.Name, ct).ConfigureAwait(false), intact);
                known[KnownKey(p)] = copy;
            }
            copies.Add(copy);
        }
        return copies;
    }

    // Writes one file and reads it back until the machine holds the bundled text: a dropped request or a short write is tried
    // again after a pause, up to WriteTries times. What failed (agent, file, the underlying error) goes to the peer log.
    private async Task WriteVerifiedAsync(IPluginMachine m, PluginCopy copy, PluginFile file, CancellationToken ct)
    {
        var path = PluginPaths.File(copy.Home, file.Name);
        var tries = Math.Max(1, WriteTries);
        for (var attempt = 1; ; attempt++)
        {
            string why;
            try
            {
                await m.Files.WriteTextAsync(path, file.Text, ct).ConfigureAwait(false);
                var back = await m.Files.ReadTextAsync(path, ct).ConfigureAwait(false);
                if (PluginFiles.Same(file.Text, back)) return;
                why = back is null ? "the file wasn't there when read back" : "the file read back differs from the bundled copy";
            }
            catch (Exception e) when (!ct.IsCancellationRequested && PluginFiles.Transient(e))
            {
                why = PluginFiles.Describe(e);
            }
            Note?.Invoke($"install {copy.Profile}: writing {file.Name} failed (try {attempt} of {tries}): {why}");
            if (attempt >= tries) throw new PluginWriteException(file.Name, why);
            var pause = WriteRetryDelay * Math.Pow(2, attempt - 1);
            if (pause > TimeSpan.Zero) await Task.Delay(pause, ct).ConfigureAwait(false);
        }
    }

    private static string KnownKey(PluginProfile p) => p.Name + "\n" + p.Home;

    /// <summary>The install flow runs: writing, waiting for idle agents, restarting or checking the gateway.</summary>
    public bool InFlow => Busy;

    private bool Busy => Phase is PluginPhase.Installing or PluginPhase.WaitingForIdle or PluginPhase.Restarting or PluginPhase.CheckingGateway;

    /// <summary>Asks first: shows the confirm (nothing is written until <see cref="ConfirmAsync"/>). An update also reads whether a
    /// service brings the gateway back, so the confirm can say up front what happens to the restart.</summary>
    public void RequestInstall()
    {
        if (Busy || State is not (PluginState.NotInstalled or PluginState.Outdated or PluginState.TurnedOff)) return;
        Set(() => (Phase, Error, RestartNote, Restarted) = (PluginPhase.Confirm, null, null, false));
        if (Pending.Any(c => c.GapFor(_bundled) == PluginGap.Outdated)) _ = ReadPlanAsync();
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
                    // plugin.yaml last: until every other file is in place the copy still names its old version, so an install cut
                    // off part way reads as outdated, to this Mercury (which also compares the files) and to older ones (which don't).
                    foreach (var file in PluginFiles.InWriteOrder(_files)) await WriteVerifiedAsync(m, copy, file, ct).ConfigureAwait(false);
                }
                Set(() => Progress = $"Turning it on for {copy.Profile}…");
                if (await m.EnableAsync(copy.Profile, ct).ConfigureAwait(false)) restart = true;
                written.Add(copy.Profile);
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                Note?.Invoke($"install {copy.Profile} failed: {PluginFiles.Describe(e)}");
                failures.Add($"{copy.Profile}: {e.Message}");
            }
        }
        await CheckAsync(ct).ConfigureAwait(false);
        var plan = restart && written.Count > 0 ? await PlanAsync(m, ct).ConfigureAwait(false) : RestartPlan.Unread;
        // The confirm already said the gateway restarts once idle: no second question. Without a service it is held for the person.
        var restartNext = failures.Count == 0 && restart && written.Count > 0 && plan == RestartPlan.Ready;
        Set(() =>
        {
            (Written, RestartNeeded, Progress, RestartPlan, RestartNote) = (written, restart && written.Count > 0, null, plan, null);
            (Phase, Error) = failures.Count > 0 ? (PluginPhase.Failed, $"Not installed for {string.Join("; ", failures)}")
                : restartNext ? (PluginPhase.WaitingForIdle, (string?)null) : (PluginPhase.Done, null);
        });
        if (restartNext)
        {
            await HoldAsync(ct).ConfigureAwait(false);
            await RunRestartAsync(m, now: false, ct).ConfigureAwait(false);
        }
        else ClearLater();
    }

    private async Task HoldAsync(CancellationToken ct)
    {
        if (BeforeRestart is not { } hold) return;
        Set(() => Holding = true);
        try { await hold(ct).ConfigureAwait(false); }
        finally { Set(() => Holding = false); }
    }

    /// <summary>Whether the gateway may be restarted for an install: only when a service brings it back. A gateway that can't be read
    /// is held back like one without a service, so the person is asked instead.</summary>
    private async Task<RestartPlan> PlanAsync(IPluginMachine m, CancellationToken ct)
    {
        try { return ToPlan((await m.GatewayAsync(ct).ConfigureAwait(false)).Supervision); }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { return RestartPlan.Unknown; }
    }

    internal static RestartPlan ToPlan(GatewaySupervision supervision) => supervision switch
    {
        GatewaySupervision.Installed => RestartPlan.Ready,
        GatewaySupervision.None => RestartPlan.NeedsService,
        _ => RestartPlan.Unknown,
    };

    /// <summary>What was running on the machine at the last look while the restart waits (null before the first look).</summary>
    public MachineWork? Work { get; private set; }

    /// <summary>How long the restart waits for busy agents before it stops and asks the person.</summary>
    public TimeSpan WaitCap { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>The wait between looks (tests replace it).</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; set; } = Task.Delay;

    public Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;

    /// <summary>How many of Mercury's open chats on this machine are working (turn, subagents, background processes).</summary>
    public Func<int>? MercuryWork { get; set; }

    /// <summary>A finished update with nothing left to do clears itself after this long; null keeps it until dismissed.</summary>
    public TimeSpan? DoneClearAfter { get; set; } = TimeSpan.FromSeconds(6);

    /// <summary>The last install ended with its gateway restarted.</summary>
    public bool Restarted { get; private set; }

    private IdleRestart? _restart;
    private int _doneTicket;

    /// <summary>Reads whether Mercury may restart this machine's gateway (reads only) and keeps the answer in <see cref="RestartPlan"/>.</summary>
    public async Task<RestartPlan> ReadPlanAsync(CancellationToken ct = default)
    {
        if (machine() is not { } m) return RestartPlan;
        var plan = await PlanAsync(m, ct).ConfigureAwait(false);
        Set(() => RestartPlan = plan);
        return plan;
    }

    private int _planAsked;

    /// <summary>For a card that is itself the confirm (the gate card): reads the restart plan once while an update is pending, so the
    /// card can say whether the gateway restarts by itself.</summary>
    public void EnsurePlanRead()
    {
        if (RestartPlan != RestartPlan.Unread || !Pending.Any(c => c.GapFor(_bundled) == PluginGap.Outdated)) return;
        if (Interlocked.Exchange(ref _planAsked, 1) == 0) _ = ReadPlanAsync();
    }

    // A restart is owed and the person may ask for it: after a cancelled wait, or when the wait hit its cap.
    // A platform left down by the last restart can always be asked for again.
    private bool CanAskRestart => Phase == PluginPhase.PlatformDown
        || RestartNeeded && RestartPlan is not (RestartPlan.NeedsService or RestartPlan.Unknown) && Phase is PluginPhase.Done or PluginPhase.StillBusy;

    /// <summary>Restarts the gateway once the machine's agents are idle (after a cancelled wait, or "Keep waiting" at the cap).</summary>
    public Task RestartWhenIdleAsync(CancellationToken ct = default) =>
        CanAskRestart && machine() is { } m ? RunRestartAsync(m, now: false, ct) : Task.CompletedTask;

    /// <summary>Stops waiting and restarts now, interrupting whatever runs there. A gateway no service brings back is still never restarted.</summary>
    public Task RestartNow()
    {
        if (Phase == PluginPhase.WaitingForIdle && _restart is { } running)
        {
            running.RestartNow();
            return Task.CompletedTask;
        }
        return CanAskRestart && machine() is { } m ? RunRestartAsync(m, now: true) : Task.CompletedTask;
    }

    /// <summary>Stops waiting; the restart stays owed and the card says so, with a way to ask again.</summary>
    public void CancelWait()
    {
        if (Phase == PluginPhase.WaitingForIdle && _restart is { } running) running.Cancel();
        else if (Phase == PluginPhase.StillBusy) Set(() => (Phase, Work, RestartNote) = (PluginPhase.Done, null, PluginWording.RestartSkipped(label)));
    }

    private async Task RunRestartAsync(IPluginMachine m, bool now, CancellationToken ct = default)
    {
        // A second try after a platform stayed down must bring that platform up, though it wasn't serving at the look.
        var expectedUp = Phase == PluginPhase.PlatformDown ? Broken.Select(b => b.Name).ToHashSet(StringComparer.Ordinal) : null;
        var restart = new IdleRestart(m.GatewayAsync, m.ActiveWorkAsync, () => MercuryWork?.Invoke() ?? 0, m.RestartAsync, Delay, Clock)
        {
            Poll = RestartPoll, WaitCap = WaitCap, MaxBackPolls = RestartMaxBackPolls, RetryDelay = RestartRetryDelay, HoldReconnect = HoldReconnect, StartGateway = m.StartGatewayAsync,
            Verifying = () => Set(() => (Phase, Work, Progress) = (PluginPhase.CheckingGateway, null, "Checking the gateway…")),
            Retrying = _ => Set(() => (Phase, Work, Progress) = (PluginPhase.Restarting, null, "Restarting the gateway again…")),
            Log = line => Note?.Invoke("restart verify: " + line),
            Waiting = work => Set(() => (Phase, Work, Progress) = (PluginPhase.WaitingForIdle, work, null)),
            Restarting = () => Set(() => (Phase, Work, Progress) = (PluginPhase.Restarting, null, null)),
            Progress = text => Set(() => Progress = text),
        };
        _restart = restart;
        Set(() => (Phase, Work, Progress, RestartNote, Error, Restarted, SessionsOnly) = (now ? PluginPhase.Restarting : PluginPhase.WaitingForIdle, null, null, null, null, false, false));
        try
        {
            var outcome = await restart.RunAsync(now, ct, expectedUp).ConfigureAwait(false);
            Set(() =>
            {
                (Progress, RestartPlan) = (null, restart.Plan);
                switch (outcome)
                {
                    case IdleRestartOutcome.Restarted:
                        (Phase, Work, RestartNeeded, Restarted) = (PluginPhase.Done, null, false, true);
                        break;
                    case IdleRestartOutcome.StillBusy:
                        (Phase, Work) = (PluginPhase.StillBusy, restart.LastWork);
                        break;
                    case IdleRestartOutcome.Cancelled:
                        (Phase, Work, RestartNote) = (PluginPhase.Done, null, PluginWording.RestartSkipped(label));
                        break;
                    case IdleRestartOutcome.PlatformDown:
                        (Phase, Work, Broken, SessionsOnly, RestartNeeded, Restarted) = (PluginPhase.PlatformDown, null, restart.Broken, restart.SessionsOnly, false, true);
                        break;
                    case IdleRestartOutcome.NotBack:
                        (Phase, Work, Error) = (PluginPhase.Failed, null, PluginWording.NotBack(label, restart.ServiceKind));
                        break;
                    default: // no service, or one that can't be read: held with the commands, never restarted
                        (Phase, Work) = (PluginPhase.Done, null);
                        break;
                }
            });
            ClearLater();
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Set(() => (Phase, Work, Progress, Error) = (PluginPhase.Failed, null, null, $"Couldn't restart the gateway on {label}: {e.Message}"));
        }
        finally
        {
            _restart = null;
        }
        // The flow is over: a reconnect that came during it is read now, once.
        await RecheckOwedAsync(ct).ConfigureAwait(false);
    }

    // A result with nothing left to do goes away by itself; anything that needs the person (a held restart, a failure) stays.
    private void ClearLater()
    {
        if (DoneClearAfter is not { } after) return;
        var ticket = Interlocked.Increment(ref _doneTicket);
        _ = Task.Delay(after).ContinueWith(_ =>
        {
            if (ticket == Volatile.Read(ref _doneTicket) && Phase == PluginPhase.Done && !RestartNeeded && RestartNote is null) Set(() => Phase = PluginPhase.None);
        }, TaskScheduler.Default);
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
        PluginGap.Outdated => $"v{copy.Shown} → v{bundled}",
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
            PluginGap.Outdated => $"{c.Profile}: update v{c.Shown} → v{plugin.Bundled}",
            PluginGap.TurnedOff => $"{c.Profile}: turn on",
            _ => $"{c.Profile}: install v{plugin.Bundled}",
        }),
    ];

    public const string ConfirmBody = "Adds the plugin to each agent below and turns it on.";

    public const string GateBody = "Group rules and board tools come through this plugin. This machine's chats stay closed until it's installed.";

    public static string RestartNote(string machineLabel) => $"Restart the gateway on {machineLabel} to load it.";

    public static string StillBusy(string machineLabel) => $"Chats are still running on {machineLabel}, so its gateway wasn't restarted. Try again when they finish.";

    /// <summary>What to tell the person after a safe restart ended as <paramref name="outcome"/>; null when it worked.</summary>
    public static string? OutcomeNote(RestartOutcome outcome, string machineLabel, string? serviceKind) => outcome switch
    {
        RestartOutcome.Restarted => null,
        RestartOutcome.NoService => NeedsService(machineLabel),
        RestartOutcome.ServiceUnknown => UnknownService(machineLabel),
        RestartOutcome.NotBack => NotBack(machineLabel, serviceKind),
        RestartOutcome.SessionsOnly => SessionsOnly(machineLabel) + ". Restart it again, or on " + machineLabel + " run: " + StartCommand(serviceKind),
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

    /// <summary>The confirm's question: install, update (to which version) or turn on, on which machine.</summary>
    public static string ConfirmTitle(MachinePlugin plugin) => Action(plugin) switch
    {
        "Install" => $"Install the Mercury plugin on {plugin.Label}?",
        "Update" => $"Update the Mercury plugin on {plugin.Label} to v{plugin.Bundled}?",
        _ => $"Turn the Mercury plugin on for these agents on {plugin.Label}?",
    };

    /// <summary>What the confirm says about the gateway restart an update brings (the running gateway keeps the old code until it
    /// restarts); null when none is expected.</summary>
    public static string? ConfirmRestart(MachinePlugin plugin) => !Any(plugin, PluginGap.Outdated) ? null : plugin.RestartPlan switch
    {
        RestartPlan.NeedsService => $"Its gateway can't restart by itself, so you restart it on {plugin.Label} afterwards.",
        RestartPlan.Unknown => $"Mercury can't tell how its gateway runs, so you restart it on {plugin.Label} afterwards.",
        _ => "Its gateway restarts once no agent there is working.",
    };

    /// <summary>The line while the restart waits for the machine's agents.</summary>
    public static string WaitingText(MachinePlugin plugin) => plugin.Work is null
        ? $"Checking whether agents on {plugin.Label} are working…"
        : $"Waiting for agents on {plugin.Label} to finish…";

    private const int NamedUnits = 3;

    /// <summary>What still runs, named when Hermes names it: "Still running: Fix login, Nightly digest and 2 more".</summary>
    public static string WorkDetail(MachineWork work)
    {
        if (work.Labels.Count == 0) return $"{work.Count} running";
        var named = string.Join(", ", work.Labels.Take(NamedUnits));
        var more = Math.Max(work.Count, work.Labels.Count) - Math.Min(work.Labels.Count, NamedUnits);
        return $"Still running: {named}" + (more > 0 ? $" and {more} more" : "");
    }

    public static string StillBusyAfter(string machineLabel, TimeSpan cap) => $"Agents on {machineLabel} are still working after {Duration(cap)}.";

    private static string Duration(TimeSpan span) => span.TotalMinutes >= 1
        ? (Math.Round(span.TotalMinutes) == 1 ? "1 minute" : $"{Math.Round(span.TotalMinutes):0} minutes")
        : $"{Math.Round(span.TotalSeconds):0} seconds";

    public static string RestartSkipped(string machineLabel) => $"Restart skipped: {machineLabel} keeps the old plugin until its gateway restarts.";

    public const string RestartNowHint = "Restarts now and stops what its agents are doing.";

    /// <summary>The done line: a few words, and whether the gateway was restarted.</summary>
    public static string DoneText(MachinePlugin plugin) =>
        plugin.Written.Count == 0 && !plugin.Restarted ? "Nothing to install"
        : plugin.Restarted ? $"Plugin v{plugin.Bundled} installed · gateway restarted"
        : $"Plugin v{plugin.Bundled} installed";

    public static string UpdateAllButton(int machines) => $"Update all ({machines} machines)";

    public static string UpdateAllTitle(int machines, string bundled) => $"Update the Mercury plugin on {machines} machines to v{bundled}?";

    public const string UpdateAllBody = "Each gateway restarts once no agent on that machine is working.";

    /// <summary>One machine in the Update all confirm: "Studio: v0.1.0 → v0.2.0".</summary>
    public static string UpdateAllLine(MachinePlugin plugin) =>
        PluginUpdateAll.StillChecking(plugin) ? $"{plugin.Label} (still checking)" : $"{plugin.Label}: v{plugin.Installed} → v{plugin.Bundled}";

    /// <summary>"api_server didn't start after the restart (address already in use)", or when only Hermes's sessions-only stand-in answered
    /// (it starts no platform at all): "Studio's gateway came back in sessions-only mode (no messaging, no api_server)".</summary>
    public static string PlatformDown(MachinePlugin plugin) => plugin.SessionsOnly ? SessionsOnly(plugin.Label) : RestartVerify.Summary(plugin.Broken);

    public static string SessionsOnly(string machineLabel) => $"{machineLabel}'s gateway came back in sessions-only mode (no messaging, no api_server)";

    /// <summary>
    /// Whether the Restart gateway button is the answer now: a restart is owed or a platform is still down, and nothing is in progress. Never
    /// while the install or its restart runs (writing, waiting, restarting, checking), and never beside a failed plugin check, whose own
    /// answer is Check again: a check that failed while a phase changed must not make the button flash up.
    /// </summary>
    public static bool RestartOffered(MachinePlugin plugin)
    {
        if (plugin.InFlow) return false;
        if (plugin.RestartPlan is RestartPlan.NeedsService or RestartPlan.Unknown) return false;
        if (plugin.Phase == PluginPhase.PlatformDown) return true;
        if (plugin.Settled == PluginState.Failed) return false;
        return plugin.RestartNeeded && plugin.Phase is PluginPhase.Done or PluginPhase.StillBusy or PluginPhase.None && plugin.RestartNote is not null;
    }

    /// <summary>Why a machine needs the person after its update, in a few words; null when it needs nothing.</summary>
    public static string? NeedsYou(MachinePlugin plugin) => plugin.Phase switch
    {
        PluginPhase.PlatformDown => PlatformDown(plugin),
        PluginPhase.Failed => plugin.Error ?? "the update failed",
        PluginPhase.StillBusy => $"agents still working after {Duration(plugin.WaitCap)}",
        _ when !plugin.RestartNeeded => null,
        _ when plugin.RestartPlan == RestartPlan.NeedsService => "no service brings its gateway back (run hermes gateway install, then hermes gateway start there)",
        _ when plugin.RestartPlan == RestartPlan.Unknown => "restart its gateway yourself (hermes gateway restart)",
        _ when plugin.RestartNote is not null => "restart skipped",
        _ => null,
    };
}
