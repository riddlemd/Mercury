namespace Mercury.Core.Schedules;

/// <summary>
/// Every agent's scheduled-run results on every machine, as last listed, for the Scheduled jobs page and the notices
/// (<c>docs/schedule-results.md</c>). A machine whose Hermes has no Inbox (-32601) is marked unsupported and its results
/// are hidden, quietly; a failed listing keeps the last good page. Marking read or unread shows at once and is rolled
/// back if the gateway refuses; a listing that lands while the write runs does not repaint the old state over it.
/// Thread-safe; <see cref="Changed"/> may be raised on any thread.
/// </summary>
public sealed class ScheduleResultsBook(ScheduleResultsWatch? watch = null)
{
    private readonly Lock _lock = new();
    private readonly ScheduleResultsWatch _watch = watch ?? new ScheduleResultsWatch();
    private readonly Dictionary<(string Host, string Agent), ScheduleResultsPage> _pages = [];
    private readonly Dictionary<(string Host, string Agent, string Session), bool> _writes = [];
    private readonly HashSet<string> _unsupported = [];

    /// <summary>A page was listed, changed or dropped.</summary>
    public event Action? Changed;

    private static string WatchKey(string host, string agent) => $"{host}/{agent}";

    /// <summary>Lists one agent's results and returns the unread runs that finished since its last listing (none on its first).</summary>
    public async Task<IReadOnlyList<ScheduleResult>> RefreshAsync(string host, string agent, ScheduleResultsClient client, CancellationToken ct = default)
    {
        var page = await client.ListAsync(agent, ct).ConfigureAwait(false);
        IReadOnlyList<ScheduleResult> fresh;
        bool changed;
        lock (_lock)
        {
            if (page is null)
            {
                changed = _unsupported.Add(host) | DropLocked(host);
                fresh = [];
            }
            else
            {
                _unsupported.Remove(host);
                foreach (var ((h, a, session), unread) in _writes)
                    if (h == host && a == agent) page = page.WithUnread(session, unread);
                changed = !_pages.TryGetValue((host, agent), out var before) || !Same(before, page);
                _pages[(host, agent)] = page;
                fresh = _watch.Update(WatchKey(host, agent), page.Items);
            }
        }
        if (changed) Changed?.Invoke();
        return fresh;
    }

    /// <summary>The agent's results as last listed; null before the first listing or when its machine has no Inbox.</summary>
    public ScheduleResultsPage? Page(string host, string agent)
    {
        lock (_lock) return _pages.GetValueOrDefault((host, agent));
    }

    /// <summary>Whether any agent of the machine has been listed: <c>listed</c>, <c>none</c> (its Hermes has no Inbox) or
    /// <c>unknown</c> (not yet, or every read failed). The page wears it, so a check can tell an empty Inbox from a missing one.</summary>
    public string StateOf(string host)
    {
        lock (_lock) return _unsupported.Contains(host) ? "none" : _pages.Keys.Any(k => k.Host == host) ? "listed" : "unknown";
    }

    /// <summary>The machine's Hermes answered that it has no Inbox.</summary>
    public bool IsUnsupported(string host)
    {
        lock (_lock) return _unsupported.Contains(host);
    }

    /// <summary>The machine reconnected (it may have been updated): ask it again.</summary>
    public void Reconsider(string host)
    {
        lock (_lock) _unsupported.Remove(host);
    }

    /// <summary>Unread results of every agent on <paramref name="host"/>, or on every machine.</summary>
    public int UnreadCount(string? host = null)
    {
        lock (_lock) return _pages.Where(p => host is null || p.Key.Host == host).Sum(p => p.Value.UnreadCount);
    }

    /// <summary>Forgets a machine's results (it was removed, or has no Inbox).</summary>
    public void Drop(string host)
    {
        bool changed;
        lock (_lock) changed = DropLocked(host);
        if (changed) Changed?.Invoke();
    }

    /// <summary>Forgets the results of agents the machine no longer lists (deleted or renamed).</summary>
    public void Keep(string host, IReadOnlyCollection<string> agents)
    {
        bool changed;
        lock (_lock) changed = DropLocked(host, agent => !agents.Contains(agent));
        if (changed) Changed?.Invoke();
    }

    // Caller holds the lock.
    private bool DropLocked(string host, Func<string, bool>? which = null)
    {
        var gone = _pages.Keys.Where(k => k.Host == host && (which is null || which(k.Agent))).ToList();
        foreach (var key in gone)
        {
            _pages.Remove(key);
            _watch.Forget(WatchKey(key.Host, key.Agent));
        }
        return gone.Count > 0;
    }

    /// <summary>Marks one result read or unread: shown at once, written to the gateway, rolled back (and rethrown) if it fails.</summary>
    public async Task MarkAsync(string host, string agent, string sessionId, bool read, ScheduleResultsClient client, CancellationToken ct = default)
    {
        var key = (host, agent, sessionId);
        bool? before;
        lock (_lock)
        {
            before = _pages.TryGetValue((host, agent), out var page) ? page.Items.FirstOrDefault(i => i.SessionId == sessionId)?.Unread : null;
            _writes[key] = !read;
            if (page is not null) _pages[(host, agent)] = page.WithUnread(sessionId, !read);
        }
        Changed?.Invoke();
        try
        {
            var unread = await client.MarkAsync(agent, sessionId, read, ct).ConfigureAwait(false);
            lock (_lock)
            {
                _writes.Remove(key);
                if (_pages.TryGetValue((host, agent), out var page)) _pages[(host, agent)] = page.WithUnread(sessionId, unread);
            }
            Changed?.Invoke();
        }
        catch
        {
            lock (_lock)
            {
                _writes.Remove(key);
                if (before is { } was && _pages.TryGetValue((host, agent), out var page)) _pages[(host, agent)] = page.WithUnread(sessionId, was);
            }
            Changed?.Invoke();
            throw;
        }
    }

    private static bool Same(ScheduleResultsPage a, ScheduleResultsPage b) => a.UnreadCount == b.UnreadCount && a.Items.SequenceEqual(b.Items);
}
