using Mercury.Core;
using Mercury.Core.Gateway;
using Mercury.Core.Groups.Store;
using Mercury.Core.Peers;
using Mercury.Core.Sessions;
using Mercury.Core.Shell;

namespace Mercury.App;

/// <summary>The end of a sign-in cleanup: how many rows went, and the reason in plain words when it failed.</summary>
public sealed record SignInCleanupOutcome(int Removed, string? Failure);

/// <summary>
/// What is wrong with each connected machine's agents, for the chats panel and group settings: a delivered Bot Chat message that
/// failed to run (read from the delivery receipts on the machine) and a current provider with no sign-in, and Honcho memory settings saved under an old profile name (offered a one-click move, the only write; also checked right after Mercury renames an agent). One pass when a
/// machine connects (and its agents arrive), then at most every <see cref="Interval"/>, only for connected machines; a machine
/// whose files API refuses (an older Hermes) is skipped quietly. Dismissals are remembered in the layout (a delivery id, or a sign-in key that changes when the problem does).
/// Rules: <c>docs/bot-chat-protocol.md</c> § Failed deliveries.
/// </summary>
public sealed class AgentProblemsService : IDisposable
{
    private readonly GatewayPool _pool;
    private readonly ShellLayoutStore _layout;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, (IRestClient Client, MachineProblemScan Scan, ModelOptionsCache Options)> _scans = [];
    private readonly Dictionary<string, IReadOnlyList<AgentProblem>> _found = [];
    private readonly HashSet<string> _failing = [];
    private readonly Dictionary<string, Dictionary<string, string>> _renamed = [];
    private readonly Dictionary<string, Dictionary<string, HonchoMismatch>> _moved = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _nudge = new(0, 1);
    private readonly StoreConnectWatch _ready = new();
    private readonly SupervisedLoop _loop;
    private Timer? _watchdog;
    private bool _off;

    /// <summary>A self-check turns it off: its steps measure the cards as they are, and it reaches real machines.</summary>
    internal static bool Off { get; set; }

    /// <summary>How often a connected machine is read again.</summary>
    public static TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>How long one machine's pass may take.</summary>
    public static TimeSpan MachineDeadline { get; set; } = TimeSpan.FromSeconds(60);

    public AgentProblemsService(GatewayPool pool, ShellLayoutStore layout)
    {
        (_pool, _layout) = (pool, layout);
        _loop = new SupervisedLoop(NewLoop, _stop.Token);
        if (Off) { _off = true; return; }
        pool.Changed += OnMachines;
        foreach (var host in pool.Hosts)
        {
            // A remote's chat changes already reach pool.Changed; only this device's don't.
            if (host.IsLocal && host.Chats is { } chats) chats.Changed += OnMachines;
            if (host.IsLocal && host.Service is { } service) service.Changed += OnMachines;
        }
        _loop.Start();
        _watchdog = new Timer(_ => Watch(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    /// <summary>Raised on any thread when a problem appeared, went away or was dismissed.</summary>
    public event Action? Changed;

    /// <summary>The agent's problem as the person should see it: dismissed deliveries left out; null when there is none.</summary>
    public AgentProblem? Problem(string? hostId, string? profile)
    {
        if (hostId is null || profile is null) return null;
        AgentProblem? found;
        lock (_lock) found = _found.TryGetValue(hostId, out var list) ? list.FirstOrDefault(p => p.Profile == profile) : null;
        return found?.Without(_layout.Layout.DismissedDeliveries, hostId);
    }

    /// <summary>Hides what the popover listed (a failed delivery by its id, a sign-in problem by its key) everywhere it shows.</summary>
    public void Dismiss(IEnumerable<string> keys)
    {
        var all = keys.ToList();
        _layout.Update(l => all.Aggregate(l, (layout, key) => layout.DismissDelivery(key)));
        Changed?.Invoke();
    }

    // Only a machine arriving (connected with its agents listed) reads early; the loop's own interval does the rest.
    private void OnMachines()
    {
        var ready = _pool.Hosts.Where(h => h.Service?.State == GatewayState.Connected && h.Chats?.Catalog?.Profiles.Length > 0).Select(h => h.Id);
        if (_ready.Update(ready))
            try { _nudge.Release(); } catch (SemaphoreFullException) { }
    }

    private BackgroundLoop NewLoop()
    {
        var loop = new BackgroundLoop(PassAsync, WaitAsync);
        loop.Failed += e => PeerLog.Write("agent-problems", $"loop step failed: {e.GetType().Name}: {e.Message}");
        return loop;
    }

    private async Task WaitAsync(CancellationToken ct)
    {
        // A machine's agents arrive a moment after it connects; the pass waits for them to settle.
        if (await _nudge.WaitAsync(Interval, ct).ConfigureAwait(false)) await Task.Delay(2000, ct).ConfigureAwait(false);
    }

    private async Task PassAsync(CancellationToken ct)
    {
        await Task.WhenAll(_pool.Hosts.Select(h => ScanHostAsync(h, ct))).ConfigureAwait(false);
    }

    private async Task ScanHostAsync(GatewayHost host, CancellationToken stop)
    {
        if (host.Service?.State != GatewayState.Connected || host.Chats is not { Rest: { } rest, Catalog: { } catalog }) return;
        var agents = catalog.Profiles.Where(p => !string.IsNullOrWhiteSpace(p.Profile.Home)).Select(p => new AgentHome(p.Profile.Name, p.Profile.Home)).ToList();
        if (agents.Count == 0) return;
        var scan = ScanFor(host, rest, catalog);
        IReadOnlyDictionary<string, string>? hints;
        lock (_lock) hints = _renamed.TryGetValue(host.Id, out var h) ? new Dictionary<string, string>(h) : null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(MachineDeadline);
        try
        {
            var found = Merge(host.Id, await scan.ScanAsync(agents, hints, deadline.Token).ConfigureAwait(false));
            bool changed;
            lock (_lock)
            {
                _failing.Remove(host.Id);
                changed = !_found.TryGetValue(host.Id, out var before) || !before.SequenceEqual(found);
                _found[host.Id] = found;
            }
            if (changed) Changed?.Invoke();
        }
        catch (Exception e) when (e is not OperationCanceledException || !stop.IsCancellationRequested)
        {
            // Said once per outage, so a machine that stays unreachable doesn't fill the log every pass.
            bool first;
            lock (_lock) first = _failing.Add(host.Id);
            if (first) PeerLog.Write(host.Label, $"agent-problems scan failed: {(e is OperationCanceledException ? "the machine didn't answer in time" : e.Message)}");
        }
    }

    private MachineProblemScan ScanFor(GatewayHost host, IRestClient rest, SessionCatalog catalog)
    {
        lock (_lock)
        {
            if (!_scans.TryGetValue(host.Id, out var kept) || !ReferenceEquals(kept.Client, rest))
            {
                Func<string, string?> homeOf = host.IsLocal ? profile => catalog.Find(profile)?.Profile.Home : _ => null;
                // Each options read makes Hermes poll the rate-limited usage endpoint: one per agent per ModelOptionsCache.MaxAge, not per pass.
                var options = new ModelOptionsCache();
                _scans[host.Id] = kept = (rest, new MachineProblemScan(new RestMachineFiles(rest), (profile, ct) => options.GetAsync(profile, c => OptionsAsync(rest, profile, homeOf(profile), c), ct), host.Chats?.Agents is { } agents ? (profile, ct) => agents.CredentialPoolAsync(profile, ct) : null), options);
            }
            return kept.Scan;
        }
    }

    // A rename hint lasts until the agent's memory settings check comes out clean; a moved block stays listed (restart needed) until dismissed.
    private IReadOnlyList<AgentProblem> Merge(string hostId, IReadOnlyList<AgentProblem> found)
    {
        lock (_lock)
        {
            if (_renamed.TryGetValue(hostId, out var hints))
            {
                foreach (var profile in hints.Keys.ToList())
                    if (!found.Any(p => p.Profile == profile && p.Memory is not null)) hints.Remove(profile);
                if (hints.Count == 0) _renamed.Remove(hostId);
            }
            if (!_moved.TryGetValue(hostId, out var moved) || moved.Count == 0) return found;
            var result = found.ToList();
            foreach (var (profile, memory) in moved)
            {
                var at = result.FindIndex(p => p.Profile == profile);
                if (at < 0) result.Add(new AgentProblem(profile, null, null, memory));
                else if (result[at].Memory is null) result[at] = result[at] with { Memory = memory };
            }
            return result;
        }
    }

    /// <summary>
    /// Mercury just renamed an agent: looks right away for the memory settings it left under <paramref name="from"/> and offers the fix
    /// (the same notice a scan would raise). Quiet when the machine can't be read.
    /// </summary>
    /// <remarks>Hermes since e090092285 tells the memory provider about a rename inside the rename itself, and the Honcho plugin
    /// (1.3.3) re-keys its host block then, which is what <see cref="HonchoSettings.FixAsync"/> does: on such a machine this check
    /// finds the block already under the new name and reports nothing. It stays for older Hermes and Honcho plugin versions.</remarks>
    public async Task AfterRenameAsync(string hostId, string from, string to, CancellationToken ct = default)
    {
        if (_off || _pool.Find(hostId) is not { Chats: { Rest: { } rest, Catalog: { } catalog } } host) return;
        try
        {
            var files = new RestMachineFiles(rest);
            var all = (await files.AgentsAsync(ct).ConfigureAwait(false))?.Select(a => new AgentHome(a.Profile, a.Home)).ToList() ?? [];
            if (all.FirstOrDefault(a => a.Profile == to) is not { } agent) return;
            var memory = await new HonchoSettings(files).CheckAsync(agent, all, from, ct).ConfigureAwait(false);
            if (memory is null) return;
            lock (_lock)
            {
                if (!_renamed.TryGetValue(hostId, out var hints)) _renamed[hostId] = hints = [];
                hints[to] = from;
                SetMemory(hostId, to, memory);
            }
            Changed?.Invoke();
        }
        catch (Exception e) when (e is MachineFilesException or HttpRequestException or TimeoutException) { }
    }

    /// <summary>Moves the agent's memory settings to its name (<see cref="HonchoSettings.FixAsync"/>). On success the notice turns into "restart its gateway".</summary>
    public async Task<HonchoFixOutcome> FixMemoryAsync(string hostId, string profile, CancellationToken ct = default)
    {
        AgentProblem? problem;
        lock (_lock) problem = _found.TryGetValue(hostId, out var list) ? list.FirstOrDefault(p => p.Profile == profile) : null;
        if (problem?.Memory is not { Fixed: false } memory || _pool.Find(hostId) is not { Chats: { Rest: { } rest } })
            return new(HonchoFixResult.Changed, "There is nothing to fix any more.");
        var outcome = await new HonchoSettings(new RestMachineFiles(rest)).FixAsync(memory, ct).ConfigureAwait(false);
        if (outcome.Result == HonchoFixResult.Fixed)
        {
            lock (_lock)
            {
                var done = memory with { Fixed = true };
                if (!_moved.TryGetValue(hostId, out var moved)) _moved[hostId] = moved = [];
                moved[profile] = done;
                if (_renamed.TryGetValue(hostId, out var hints)) hints.Remove(profile);
                SetMemory(hostId, profile, done);
            }
            Changed?.Invoke();
        }
        return outcome;
    }

    // Caller holds the lock.
    private void SetMemory(string hostId, string profile, HonchoMismatch memory)
    {
        var list = _found.TryGetValue(hostId, out var kept) ? kept.ToList() : [];
        var at = list.FindIndex(p => p.Profile == profile);
        if (at < 0) list.Add(new AgentProblem(profile, null, null, memory));
        else list[at] = list[at] with { Memory = memory };
        _found[hostId] = list;
    }

    /// <summary>
    /// "Remove old sign-in" / "Remove unused copies": removes the agent's rows the card listed, one at a time, each found again by its
    /// id in a fresh listing (<see cref="SignInPool.RemoveAsync"/>), then reads the machine again so the card goes away by itself.
    /// A failure is logged with the action's name and said to the person; the card stays.
    /// </summary>
    public async Task<SignInCleanupOutcome> CleanUpSignInsAsync(string hostId, string profile, CleanupKind kind, CancellationToken ct = default)
    {
        var action = kind == CleanupKind.Stale ? "remove-old-sign-in" : "remove-unused-sign-ins";
        AgentProblem? problem;
        lock (_lock) problem = _found.TryGetValue(hostId, out var list) ? list.FirstOrDefault(p => p.Profile == profile) : null;
        var rows = kind == CleanupKind.Stale ? problem?.Cleanup?.Stale : problem?.Cleanup?.Unused;
        if (rows is not { Count: > 0 } || _pool.Find(hostId) is not { Chats.Agents: { } agents } host)
            return new(0, "There is nothing to remove any more.");
        try
        {
            var removed = await SignInPool.RemoveAsync(kind, [.. rows.Select(r => r.Id)],
                c => agents.CredentialPoolAsync(profile, c), (index, c) => agents.RemoveCredentialAsync(profile, SignInPool.Anthropic, index, c), ct).ConfigureAwait(false);
            _ = RescanAsync(host);
            return new(removed, null);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            PeerLog.Write("agent-problems", $"{action} failed: {e.GetType().Name}: {e.Message}");
            _ = RescanAsync(host);
            return new(0, "Couldn't remove it. Is the machine online? What was removed before the error stays removed.");
        }
    }

    // Right after a removal: one machine's pass now, with fresh model options (a kept answer would still show the old sign-in), so the card is gone (or smaller) without waiting for the next interval.
    private async Task RescanAsync(GatewayHost host)
    {
        lock (_lock) { if (_scans.TryGetValue(host.Id, out var kept)) kept.Options.Forget(); }
        try { await ScanHostAsync(host, _stop.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }

    // Hermes's own model picker payload; its current provider row says whether it is signed in.
    private static async Task<System.Text.Json.Nodes.JsonNode?> OptionsAsync(IRestClient rest, string profile, string? home, CancellationToken ct) =>
        (await rest.GetAsync($"/api/model/options?profile={Uri.EscapeDataString(profile)}", home, ct: ct).ConfigureAwait(false)).Body;

    // The loop beats every pass; one that hasn't come round in two intervals plus a pass's deadline is stuck: start a fresh one once.
    private void Watch()
    {
        if (_stop.IsCancellationRequested) return;
        var (action, last) = _loop.Watch(DateTimeOffset.Now, Interval * 2 + MachineDeadline + TimeSpan.FromSeconds(30), told: true);
        if (action == WatchAction.Restart) PeerLog.Write("agent-problems", $"loop stalled since {last.ToLocalTime():HH:mm:ss}; starting a new one");
    }

    public void Dispose()
    {
        if (!_off)
        {
            _pool.Changed -= OnMachines;
            foreach (var host in _pool.Hosts)
            {
                if (host.IsLocal && host.Chats is { } chats) chats.Changed -= OnMachines;
                if (host.IsLocal && host.Service is { } service) service.Changed -= OnMachines;
            }
        }
        _watchdog?.Dispose();
        _stop.Cancel();
    }
}
