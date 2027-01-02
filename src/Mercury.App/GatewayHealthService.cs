using Mercury.Core;
using Mercury.Core.Gateway;
using Mercury.Core.Gateway.Health;
using Mercury.Core.Groups;
using Mercury.Core.Groups.Store;
using Mercury.Core.Peers;
using Mercury.Core.Plugin;
using Mercury.Core.Shell;

namespace Mercury.App;

/// <summary>What the machine warning's Restart button is doing: nothing, waiting for running chats, or finished with a note.</summary>
public sealed record GatewayRestartState(bool Running = false, string? Progress = null, string? Note = null);

/// <summary>
/// What is wrong with each connected machine's gateway, for the mark on its header in the chats panel: <see cref="GatewayFactsReader"/>
/// reads each connected machine when it connects and then every <see cref="Interval"/> (GETs only), <see cref="GatewayHealthRules"/> judge
/// it, and the warning clears itself when the condition does. The no-service warning can be hidden for a day (kept in the layout). The
/// Restart button runs the same <see cref="SafeGatewayRestart"/> the plugin update uses: it waits for running chats and never restarts a
/// gateway that has no service. A machine whose pass fails is left as it was and logged once per outage.
/// </summary>
public sealed class GatewayHealthService : IDisposable
{
    private readonly GatewayPool _pool;
    private readonly ShellLayoutStore _layout;
    private readonly MercuryPluginService _plugins;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, (IRestClient Client, GatewayFactsReader Reader, DashboardPeerApi Api)> _readers = [];
    private readonly Dictionary<string, GatewayFacts> _facts = [];
    private readonly Dictionary<string, string> _shown = [];
    private readonly Dictionary<string, GatewayRestartState> _restarts = [];
    private readonly HashSet<string> _failing = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _nudge = new(0, 1);
    private readonly StoreConnectWatch _ready = new();
    private readonly SupervisedLoop _loop;
    private Timer? _watchdog;
    private bool _off;

    /// <summary>A self-check turns it off: its steps measure the headers as they are, and it reaches real machines.</summary>
    internal static bool Off { get; set; }

    /// <summary>The machine names collab group files give the members hosted on a machine (wired from the groups); the name warning needs them.</summary>
    public Func<string, IReadOnlyList<string>> MemberMachines { get; set; } = _ => [];

    /// <summary>How often a connected machine is read again.</summary>
    public static TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>How long one machine's read may take.</summary>
    public static TimeSpan MachineDeadline { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>How long the no-service warning stays hidden after "Remind me later".</summary>
    public static readonly TimeSpan SnoozeFor = TimeSpan.FromHours(24);

    public GatewayHealthService(GatewayPool pool, ShellLayoutStore layout, MercuryPluginService plugins)
    {
        (_pool, _layout, _plugins) = (pool, layout, plugins);
        _loop = new SupervisedLoop(NewLoop, _stop.Token);
        if (Off) { _off = true; return; }
        pool.Changed += OnMachines;
        plugins.Changed += OnPlugins;
        foreach (var host in pool.Hosts)
        {
            // A remote's chat changes already reach pool.Changed; only this device's don't.
            if (host.IsLocal && host.Service is { } service) service.Changed += OnMachines;
        }
        _loop.Start();
        _watchdog = new Timer(_ => Watch(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    /// <summary>Raised on any thread when a machine's warning appeared, changed, went away or was hidden.</summary>
    public event Action? Changed;

    /// <summary>The machine's problems, worst first; the no-service one leaves while it is hidden. Empty when all is well or not read yet.</summary>
    public IReadOnlyList<GatewayIssue> Issues(string hostId)
    {
        GatewayFacts? facts;
        lock (_lock) facts = _facts.GetValueOrDefault(hostId);
        if (facts is null) return [];
        // A machine in the middle of a restart is not broken: the sessions-only and platform-down states it passes through would flash a
        // warning (and its Restart gateway button) between the phases. The mark returns, if it is still true, from the read after the restart.
        if (_plugins.Find(hostId) is { RestartFlowActive: true } || _restarts.GetValueOrDefault(hostId)?.Running == true) return [];
        var pending = _plugins.Find(hostId) is { RestartNeeded: true };
        var snoozed = _layout.Layout.IsGatewayWarningSnoozed(SnoozeKey(hostId), DateTimeOffset.UtcNow);
        var mismatch = CollabMachineName.Check(MemberMachines(hostId), facts.ConfiguredName, facts.Hostname);
        var notNeeded = ServeNotNeeded(hostId) is not null;
        return [.. GatewayHealthRules.Evaluate(facts with { PluginRestartPending = pending, NameMismatch = mismatch, ServeNotNeeded = notNeeded }).Where(i => !(snoozed && i.Kind == GatewayIssueKind.NoService))];
    }

    /// <summary>The warning as the mark and its popover show it; null when there is none.</summary>
    public MachineNotice? Notice(string hostId, string label)
    {
        GatewayFacts? facts;
        lock (_lock) facts = _facts.GetValueOrDefault(hostId);
        return facts is null ? null : GatewayHealthWording.Notice(label, Issues(hostId), facts.Supervision == GatewaySupervision.Installed);
    }

    /// <summary>What the Connections cards need of a machine's gateway health: its problems and whether a service can bring it back.</summary>
    public MachineHealth HealthOf(string hostId)
    {
        GatewayFacts? facts;
        lock (_lock) facts = _facts.GetValueOrDefault(hostId);
        return new(Issues(hostId), facts?.Supervision == GatewaySupervision.Installed);
    }

    /// <summary>What the machine calls itself for collab groups: the setting (null when blank) and its own hostname (null until read).</summary>
    public (string? Configured, string? Hostname) CollabNameOf(string hostId)
    {
        lock (_lock) return _facts.TryGetValue(hostId, out var f) ? (f.ConfiguredName, f.Hostname) : (null, null);
    }

    /// <summary>Settings › Machines › Name in collab groups: writes <c>mercury.machine_name</c> to the machine's root config (a blank name clears it),
    /// then reads the machine again so the warning follows. Null when saved, else why not.</summary>
    public async Task<string?> SetCollabNameAsync(string hostId, string? name)
    {
        var patch = CollabMachineName.Patch(name);
        if (CheckWrite is { } record)
        {
            // A self-check records the write instead of sending it, and takes the new setting as the machine's answer.
            await record(hostId, patch).ConfigureAwait(false);
            lock (_lock) _facts[hostId] = (_facts.GetValueOrDefault(hostId) ?? new GatewayFacts()) with { ConfiguredName = CollabMachineName.Configured(patch) };
            Changed?.Invoke();
            return null;
        }
        if (_pool.Find(hostId) is not { } host || Reader(host) is not { } machine) return "The machine isn't connected.";
        try
        {
            await machine.Api.MergeConfigAsync(patch, _stop.Token).ConfigureAwait(false);
            PeerLog.Write(host.Label, string.IsNullOrWhiteSpace(name) ? "collab-name cleared" : "collab-name set");
        }
        catch (Exception e) when (e is not OperationCanceledException || !_stop.IsCancellationRequested)
        {
            PeerLog.Write(host.Label, $"collab-name save failed: {e.Message}");
            return $"Couldn't save the name on {host.Label}: {e.Message}";
        }
        await ReadHostAsync(host, _stop.Token).ConfigureAwait(false);
        Changed?.Invoke();
        return null;
    }

    /// <summary>Self-check only: takes the place of the config write (host id, sparse patch).</summary>
    internal static Func<string, System.Text.Json.Nodes.JsonObject, Task>? CheckWrite { get; set; }

    /// <summary>Self-check only: what the switch offers for a machine, in place of its connection or This device's host record.</summary>
    internal static Func<string, ServeOffer?>? CheckServeOffer { get; set; }

    /// <summary>Self-check only: the machine's files (in memory) and the token the switch writes, in place of the real ones.</summary>
    internal static Func<string, (IMachineFiles Files, string? Token)?>? CheckServeMachine { get; set; }

    /// <summary>The Mercury plugin's serve keeper on a machine, as last read; null until read.</summary>
    public ServeKeeperFacts? ServeKeeperOf(string hostId)
    {
        lock (_lock) return _facts.GetValueOrDefault(hostId)?.ServeKeeper;
    }

    /// <summary>What Settings › Machines › Keep Mercury's connection running offers for a machine, or null to hide the row. A remote gets
    /// the address Mercury dials it at. This device gets its serve's own address, and only when that is a network address (other
    /// computers reach it there) or the keeper is already set up on it (so it can be turned off).</summary>
    public ServeOffer? ServeOffer(string hostId)
    {
        if (CheckServeOffer is { } check) return check(hostId);
        if (_pool.Find(hostId) is not { } host) return null;
        if (host.Service?.Target is GatewayTarget.Remote remote) return ServeSettings.ForConnection(remote.BaseUrl, remote.Headers is { Count: > 0 });
        if (!host.IsLocal) return null;
        if (LocalServeRecord() is { IsNetworkBind: true } record) return new(record.Settings, null);
        return ServeKeeperOf(hostId)?.Settings is { } kept ? new(kept with { Enabled = true }, null) : null;
    }

    /// <summary>Why Keep Mercury's connection running isn't needed on a machine, or null: the gateway itself now serves the keeper's address
    /// (a finished <c>hermes gateway migrate --backends</c>, the gateway's listener answering the address Mercury dials, or the keeper saying
    /// so). The row then offers no switch, only Turn off while the keeper is still on.</summary>
    public string? ServeNotNeeded(string hostId)
    {
        GatewayFacts? facts;
        lock (_lock) facts = _facts.GetValueOrDefault(hostId);
        if (facts is null) return null;
        var host = _pool.Find(hostId);
        // A remote's offer is the address Mercury dials, so whoever answered Mercury answered on the keeper's address. This device's offer
        // comes from a file and Mercury reaches it through its local gateway, so only the keeper's own settings speak for it.
        var offer = host?.Service?.Target is GatewayTarget.Remote ? ServeOffer(hostId)?.Settings : null;
        var keeper = facts.ServeKeeper;
        var dialed = offer is not null;
        return BackendMove.KeeperNotNeeded(facts.BackendMove, keeper, keeper?.Settings ?? offer, dialed, host?.Label ?? hostId);
    }

    private static string LocalLockDir() =>
        HostServeRecord.LockDir(Environment.GetEnvironmentVariable, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    // This device only: Hermes's own record of its serve, a small JSON file with no secret in it.
    private static HostServeRecord? LocalServeRecord()
    {
        try { return HostServeRecord.Parse(File.ReadAllText(Path.Combine(LocalLockDir(), HostServeRecord.FileName))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    // This device's serve token, for the keeper's token file: Hermes keeps the live one owner-only beside its record for clients of the
    // same user, and the record's fingerprint proves it is the running serve's. Read only when the switch is turned on.
    private static string? LocalServeToken()
    {
        if (LocalServeRecord() is not { } record) return null;
        try
        {
            var token = File.ReadAllText(Path.Combine(LocalLockDir(), HostServeRecord.TokenFileName)).Trim();
            return HostServeRecord.TokenMatches(token, record.TokenFingerprint) ? token : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    private (IMachineFiles Files, Func<string?> Token)? ServeMachine(GatewayHost host)
    {
        if (CheckServeMachine is { } check) return check(host.Id) is { } fake ? (fake.Files, () => fake.Token) : null;
        if (Reader(host) is not { } machine) return null;
        var files = new RestMachineFiles(machine.Client);
        return host.Service?.Target is GatewayTarget.Remote remote ? (files, () => remote.SessionToken) : (files, LocalServeToken);
    }

    /// <summary>Reads the machine's keeper files again (Settings › Machines opening, after a switch).</summary>
    public async Task RefreshServeAsync(string hostId)
    {
        if (_pool.Find(hostId) is not { } host || ServeMachine(host) is not { } machine) return;
        try
        {
            var keeper = await ServeKeeperFiles.ReadAsync(machine.Files, _stop.Token).ConfigureAwait(false);
            lock (_lock) _facts[hostId] = (_facts.GetValueOrDefault(hostId) ?? new GatewayFacts()) with { ServeKeeper = keeper };
            Changed?.Invoke();
        }
        catch (Exception e) when (e is not OperationCanceledException || !_stop.IsCancellationRequested)
        {
            PeerLog.Write(host.Label, $"serve-keeper read failed: {e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>Settings › Machines › Keep Mercury's connection running: on writes <c>mercury/serve.json</c> with the offered address and the
    /// token Mercury dials with in <c>mercury/serve.token</c>; off sets <c>enabled</c> false and leaves serve running. Null when saved, else why not.</summary>
    public async Task<string?> SetServeKeeperAsync(string hostId, bool on)
    {
        if (_pool.Find(hostId) is not { } host || ServeMachine(host) is not { } machine) return "The machine isn't connected.";
        ServeSettings? settings = null;
        if (on)
        {
            if (ServeNotNeeded(hostId) is { } why) return why;
            if (ServeOffer(hostId) is not { Settings: { } offered }) return "Mercury can't tell which address serve listens on for this machine.";
            settings = offered;
        }
        try
        {
            if (settings is not null)
            {
                await ServeKeeperFiles.TurnOnAsync(machine.Files, settings, machine.Token(), _stop.Token).ConfigureAwait(false);
                PeerLog.Write(host.Label, $"serve-keeper on {settings.Host}:{settings.Port}");
            }
            else
            {
                await ServeKeeperFiles.TurnOffAsync(machine.Files, _stop.Token).ConfigureAwait(false);
                PeerLog.Write(host.Label, "serve-keeper off");
            }
        }
        catch (Exception e) when (e is not OperationCanceledException || !_stop.IsCancellationRequested)
        {
            PeerLog.Write(host.Label, $"serve-keeper save failed: {e.GetType().Name}: {e.Message}");
            return $"Couldn't save the setting on {host.Label}: {e.Message}";
        }
        await RefreshServeAsync(hostId).ConfigureAwait(false);
        return null;
    }

    /// <summary>Self-check only: a machine's facts as if read.</summary>
    internal void SetFacts(string hostId, GatewayFacts facts)
    {
        lock (_lock) _facts[hostId] = facts;
        Changed?.Invoke();
    }

    public GatewayRestartState RestartOf(string hostId)
    {
        lock (_lock) return _restarts.GetValueOrDefault(hostId) ?? new();
    }

    /// <summary>"Remind me later" on the no-service warning: hidden for a day.</summary>
    public void Snooze(string hostId)
    {
        _layout.Update(l => l.SnoozeGatewayWarning(SnoozeKey(hostId), DateTimeOffset.UtcNow, SnoozeFor));
        PeerLog.Write(_pool.Find(hostId)?.Label ?? hostId, "gateway-health no-service warning hidden for 24 h");
        Changed?.Invoke();
    }

    private static string SnoozeKey(string hostId) => $"no-service:{hostId}";

    /// <summary>The popover's Restart gateway: waits for running chats, then restarts through the machine's service. A gateway with no service
    /// or an unreadable supervisor is left running (the button isn't offered there; this guards a stale popover).</summary>
    public async Task RestartAsync(string hostId)
    {
        if (_pool.Find(hostId) is not { } host || Reader(host) is not { } machine) return;
        lock (_lock)
        {
            if (_restarts.GetValueOrDefault(hostId)?.Running == true) return;
            _restarts[hostId] = new(true);
        }
        Changed?.Invoke();
        PeerLog.Write(host.Label, "gateway-health restart requested");
        string? note = null;
        string? kind = null;
        try
        {
            var restart = new SafeGatewayRestart(async token =>
            {
                var facts = await machine.Reader.ReadAsync(token).ConfigureAwait(false);
                kind = facts.ServiceKind ?? kind;
                return facts;
            }, machine.Api.RestartGatewayAsync)
            {
                // Mercury's own socket stays out of the restart gap: a connect there makes Hermes's session relay start a sessions-only gateway.
                HoldReconnect = host.Service is { } service ? () => service.HoldReconnect("restart") : null,
                StartGateway = machine.Api.StartGatewayAsync,
                Progress = text => { lock (_lock) _restarts[hostId] = new(true, text); Changed?.Invoke(); },
            };
            var outcome = await restart.RunAsync(_stop.Token).ConfigureAwait(false);
            note = PluginWording.OutcomeNote(outcome, host.Label, kind);
            PeerLog.Write(host.Label, outcome == RestartOutcome.SessionsOnly ? "gateway-health restart sessions-only after restart"
                : $"gateway-health restart {outcome.ToString().ToLowerInvariant()}");
            if (outcome == RestartOutcome.Restarted) _plugins.Find(hostId)?.MarkRestarted();
        }
        catch (Exception e) when (e is not OperationCanceledException || !_stop.IsCancellationRequested)
        {
            note = $"Couldn't restart the gateway on {host.Label}: {e.Message}";
            PeerLog.Write(host.Label, $"gateway-health restart failed: {e.Message}");
        }
        lock (_lock) _restarts[hostId] = new(false, null, note);
        Changed?.Invoke();
        // The gateway needs a moment to come back; read it again soon, not at the next two-minute pass.
        _ = Task.Delay(TimeSpan.FromSeconds(15), _stop.Token).ContinueWith(_ => Nudge(), TaskScheduler.Default);
    }

    private readonly HashSet<string> _flowSeen = [];

    // A restart flow's end: what was read during it (sessions-only, a platform still binding) describes the gap, not the result, so it is
    // dropped and the machine is read again now instead of showing that warning until the next pass.
    private void OnPlugins()
    {
        var ended = false;
        foreach (var plugin in _plugins.All)
        {
            lock (_lock)
            {
                if (plugin.RestartFlowActive) _flowSeen.Add(plugin.Id);
                else if (_flowSeen.Remove(plugin.Id)) { _facts.Remove(plugin.Id); ended = true; }
            }
        }
        Changed?.Invoke();
        if (ended) Nudge();
    }

    // Only a machine arriving (connected with its agents listed) reads early; the loop's own interval does the rest.
    private void OnMachines()
    {
        var ready = _pool.Hosts.Where(h => h.Service?.State == GatewayState.Connected && h.Chats?.Catalog?.Profiles.Length > 0).Select(h => h.Id);
        if (_ready.Update(ready)) Nudge();
    }

    private void Nudge()
    {
        try { _nudge.Release(); } catch (SemaphoreFullException) { } catch (ObjectDisposedException) { }
    }

    private BackgroundLoop NewLoop()
    {
        var loop = new BackgroundLoop(PassAsync, WaitAsync);
        loop.Failed += e => PeerLog.Write("gateway-health", $"loop step failed: {e.GetType().Name}: {e.Message}");
        return loop;
    }

    private async Task WaitAsync(CancellationToken ct)
    {
        // A machine's agents arrive a moment after it connects; the pass waits for them to settle.
        if (await _nudge.WaitAsync(Interval, ct).ConfigureAwait(false)) await Task.Delay(2000, ct).ConfigureAwait(false);
    }

    private async Task PassAsync(CancellationToken ct) =>
        await Task.WhenAll(_pool.Hosts.Select(h => ReadHostAsync(h, ct))).ConfigureAwait(false);

    private (IRestClient Client, GatewayFactsReader Reader, DashboardPeerApi Api)? Reader(GatewayHost host)
    {
        if (host.Service?.State != GatewayState.Connected || host.Chats is not { Rest: { } rest, Catalog: { } catalog }) return null;
        lock (_lock)
        {
            if (!_readers.TryGetValue(host.Id, out var kept) || !ReferenceEquals(kept.Client, rest))
            {
                // This device's own gateway needs a profile home for its ticket; a remote takes none.
                Func<string, string?> homeOf = host.IsLocal ? _ => catalog.Profiles.FirstOrDefault(p => p.Profile.IsDefault)?.Profile.Home : _ => null;
                _readers[host.Id] = kept = (rest, new GatewayFactsReader(rest, () => homeOf(""), new RestMachineFiles(rest), () => host.Service?.Channel), new DashboardPeerApi(rest, homeOf));
            }
            return kept;
        }
    }

    private async Task ReadHostAsync(GatewayHost host, CancellationToken stop)
    {
        if (Reader(host) is not { } machine) return;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(MachineDeadline);
        try
        {
            var facts = await machine.Reader.ReadAsync(deadline.Token).ConfigureAwait(false);
            lock (_lock)
            {
                _failing.Remove(host.Id);
                _facts[host.Id] = facts;
            }
            Publish(host);
        }
        catch (Exception e) when (e is not OperationCanceledException || !stop.IsCancellationRequested)
        {
            // Said once per outage, so a machine that stays unreachable doesn't fill the log every pass.
            bool first;
            lock (_lock) first = _failing.Add(host.Id);
            if (first) PeerLog.Write(host.Label, $"gateway-health read failed: {(e is OperationCanceledException ? "the machine didn't answer in time" : e.Message)}");
        }
    }

    // The panel re-renders only when what a header shows changed, and the change goes to the log.
    private void Publish(GatewayHost host)
    {
        var issues = Issues(host.Id);
        var key = string.Join(",", issues.Select(i => $"{i.Kind}:{i.Subject}:{i.Severity}"));
        bool changed;
        lock (_lock)
        {
            changed = key != _shown.GetValueOrDefault(host.Id, "");
            _shown[host.Id] = key;
        }
        if (!changed) return;
        PeerLog.Write(host.Label, $"gateway-health {(key.Length == 0 ? "ok" : key)}");
        Changed?.Invoke();
    }

    // The loop beats every pass; one that hasn't come round in two intervals plus a read's deadline is stuck: start a fresh one once.
    private void Watch()
    {
        if (_stop.IsCancellationRequested) return;
        var (action, last) = _loop.Watch(DateTimeOffset.Now, Interval * 2 + MachineDeadline + TimeSpan.FromSeconds(30), told: true);
        if (action == WatchAction.Restart) PeerLog.Write("gateway-health", $"loop stalled since {last.ToLocalTime():HH:mm:ss}; starting a new one");
    }

    public void Dispose()
    {
        if (!_off)
        {
            _pool.Changed -= OnMachines;
            _plugins.Changed -= OnPlugins;
            foreach (var host in _pool.Hosts)
                if (host.IsLocal && host.Service is { } service) service.Changed -= OnMachines;
        }
        _watchdog?.Dispose();
        _stop.Cancel();
    }
}
