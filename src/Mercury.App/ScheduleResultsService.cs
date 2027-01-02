using Mercury.Core.Gateway;
using Mercury.Core.Peers;
using Mercury.Core.Schedules;
using Mercury.Core.Sessions;

namespace Mercury.App;

/// <summary>
/// Keeps every agent's scheduled-run results (the Hermes Inbox, <c>inbox.list</c>) in <see cref="Book"/> for the Scheduled jobs
/// page and the notices (<c>docs/schedule-results.md</c>). A machine's agents are listed when it connects, when it says its chats
/// or jobs changed (<c>sessions.changed</c> naming the agent, <c>cron.changed</c>), a burst coalesced into one read after it
/// settles, and at most every <see cref="Backstop"/> otherwise, because not every gateway announces every change. A machine whose
/// Hermes has no Inbox answers -32601 once and is not asked again until it reconnects. Reads only; the one write is the
/// person's own mark read or unread.
/// </summary>
public sealed class ScheduleResultsService : IDisposable
{
    /// <summary>A self-check turns it off: its steps measure the pages as they are.</summary>
    internal static bool Off { get; set; }

    /// <summary>How often every agent is read again when no event said so.</summary>
    public static TimeSpan Backstop { get; set; } = TimeSpan.FromSeconds(60);

    // A run's finish moves its profile's chats several times in a row: one read once the burst settles, and no two
    // event-driven reads of a machine closer than MinGap.
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan MinGap = TimeSpan.FromSeconds(5);

    private sealed class HostQueue
    {
        public HashSet<string>? Agents = [];  // null: every agent
        public bool Scheduled;
        public DateTimeOffset LastRun = DateTimeOffset.MinValue;
    }

    private sealed record Watched(ChatsService Chats, Action Cron, Action<IReadOnlyCollection<string>> Sessions, Action Listing);

    private readonly GatewayPool _pool;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Watched> _watched = [];
    private readonly Dictionary<string, GatewayChannel> _ready = [];
    private readonly Dictionary<string, HostQueue> _queues = [];
    private readonly HashSet<string> _failing = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly Timer? _backstop;
    private readonly bool _off;

    public ScheduleResultsService(GatewayPool pool)
    {
        _pool = pool;
        if (Off) { _off = true; return; }
        pool.Changed += OnPool;
        OnPool();
        _backstop = new Timer(_ => RequestAll(), null, Backstop, Backstop);
    }

    public ScheduleResultsBook Book { get; } = new();

    /// <summary>Unread runs of one agent that finished since its last listing (never on its first): the notice's news. Any thread.</summary>
    public event Action<string, string, IReadOnlyList<ScheduleResult>>? Arrived;

    /// <summary>Reads every agent of every connected machine again now (the page's Refresh).</summary>
    public void RequestAll()
    {
        foreach (var host in _pool.Hosts) Request(host.Id, null);
    }

    /// <summary>Marks one result read or unread on its machine; rethrows the gateway's refusal (the book has rolled back).</summary>
    public async Task MarkAsync(string hostId, string agent, string sessionId, bool read)
    {
        if (_pool.Find(hostId)?.Service?.Channel is not { } channel) throw new GatewayDisconnectedException("Not connected to Hermes");
        await Book.MarkAsync(hostId, agent, sessionId, read, new ScheduleResultsClient(channel)).ConfigureAwait(false);
    }

    // A machine that is connected with its agents listed reads at once; a new connection may be a Hermes that was updated, so
    // one that had no Inbox is asked again.
    private void OnPool()
    {
        var arrived = new List<string>();
        var removed = new List<string>();
        lock (_lock)
        {
            foreach (var host in _pool.Hosts)
            {
                if (host.Chats is { } chats && (!_watched.TryGetValue(host.Id, out var known) || !ReferenceEquals(known.Chats, chats)))
                {
                    if (known is not null) Unwatch(known);
                    var id = host.Id;
                    var watched = new Watched(chats, () => Request(id, null), profiles => Request(id, profiles), OnPool);
                    chats.CronChanged += watched.Cron;
                    chats.SessionsChanged += watched.Sessions;
                    // A remote's listing changes reach pool.Changed already; this device's only reach its own list.
                    if (host.IsLocal) chats.Changed += watched.Listing;
                    _watched[host.Id] = watched;
                }
                var channel = host.Service is { State: GatewayState.Connected, Channel: { } c } && host.Chats?.Catalog?.Profiles.Length > 0 ? c : null;
                if (channel is null) { _ready.Remove(host.Id); continue; }
                if (_ready.TryGetValue(host.Id, out var before) && ReferenceEquals(before, channel)) continue;
                _ready[host.Id] = channel;
                arrived.Add(host.Id);
            }
            foreach (var gone in _watched.Keys.Where(id => _pool.Find(id) is null).ToList())
            {
                Unwatch(_watched[gone]);
                _watched.Remove(gone);
                _ready.Remove(gone);
                removed.Add(gone);
            }
        }
        foreach (var gone in removed) Book.Drop(gone);
        foreach (var id in arrived)
        {
            Book.Reconsider(id);
            Request(id, null);
        }
    }

    private static void Unwatch(Watched w)
    {
        w.Chats.CronChanged -= w.Cron;
        w.Chats.SessionsChanged -= w.Sessions;
        w.Chats.Changed -= w.Listing;
    }

    // Requests for a machine fold into its next read: the agents named, or all of them.
    private void Request(string hostId, IReadOnlyCollection<string>? agents)
    {
        if (_off || _stop.IsCancellationRequested) return;
        TimeSpan wait;
        lock (_lock)
        {
            if (!_queues.TryGetValue(hostId, out var queue)) _queues[hostId] = queue = new HostQueue();
            if (agents is null || agents.Count == 0) queue.Agents = null;
            else queue.Agents?.UnionWith(agents);
            if (queue.Scheduled) return;
            queue.Scheduled = true;
            var gap = queue.LastRun + MinGap - DateTimeOffset.UtcNow;
            wait = gap > Settle ? gap : Settle;
        }
        _ = Task.Run(() => RunAsync(hostId, wait));
    }

    private async Task RunAsync(string hostId, TimeSpan wait)
    {
        try
        {
            await Task.Delay(wait, _stop.Token).ConfigureAwait(false);
            HashSet<string>? agents;
            lock (_lock)
            {
                var queue = _queues[hostId];
                (agents, queue.Agents, queue.Scheduled, queue.LastRun) = (queue.Agents, [], false, DateTimeOffset.UtcNow);
            }
            await ReadHostAsync(hostId, agents, _stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception e)
        {
            PeerLog.Write("schedule-results", $"read failed: {e.GetType().Name}: {e.Message}");
        }
    }

    private async Task ReadHostAsync(string hostId, HashSet<string>? only, CancellationToken ct)
    {
        if (_pool.Find(hostId) is not { Service: { State: GatewayState.Connected, Channel: { } channel }, Chats.Catalog: { } catalog } host) return;
        if (Book.IsUnsupported(hostId)) return;
        var roster = catalog.Profiles.Select(p => p.Profile.Name).ToList();
        if (only is null) Book.Keep(hostId, roster);
        var client = new ScheduleResultsClient(channel);
        // One agent after another: a machine without the Inbox answers its first agent -32601, and the rest are not asked.
        foreach (var agent in roster.Where(a => only is null || only.Contains(a)))
        {
            if (Book.IsUnsupported(hostId)) return;
            try
            {
                var fresh = await Book.RefreshAsync(hostId, agent, client, ct).ConfigureAwait(false);
                lock (_lock) _failing.Remove($"{hostId}/{agent}");
                if (fresh.Count > 0) Arrived?.Invoke(hostId, agent, fresh);
            }
            catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException or TimeoutException)
            {
                // Said once per outage, so an agent whose list keeps failing doesn't fill the log every minute. Its last page stays.
                bool first;
                lock (_lock) first = _failing.Add($"{hostId}/{agent}");
                if (first) PeerLog.Write(host.Label, $"schedule results of {agent} failed: {e.Message}");
            }
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _backstop?.Dispose();
        if (_off) return;
        _pool.Changed -= OnPool;
        lock (_lock) foreach (var w in _watched.Values) Unwatch(w);
    }
}
