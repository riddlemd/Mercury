using Mercury.Core.Gateway;

namespace Mercury.Core.CommandCenter;

/// <summary>One machine the palette can search the contents of chats on.</summary>
public interface ISearchMachine
{
    string Id { get; }
    string Label { get; }

    /// <summary>False while the machine is offline or still connecting: it is skipped, not waited for.</summary>
    bool Online { get; }

    string? OfflineReason { get; }

    Task<IReadOnlyList<SearchHit>> SearchAsync(string query, CancellationToken ct);
}

public enum SearchStatus { Searching, Done, Offline, TimedOut, Failed }

/// <summary>How one machine's search stands, so the palette can say "Fiora didn't answer" instead of staying silent.</summary>
public sealed record MachineSearch(string Id, string Label, SearchStatus Status, string? Message, int Hits);

public sealed record ContentSearchState(string Query, bool Pending, IReadOnlyList<SearchHit> Hits, IReadOnlyList<MachineSearch> Machines)
{
    public static readonly ContentSearchState Idle = new("", false, [], []);
}

/// <summary>
/// Full-text search across every machine's chats. A query waits out a short typing pause, then asks each online machine at
/// once; hits merge (newest first, one per chat) as each machine answers, a machine that is offline is skipped and one that is
/// slow times out without holding the others, and a newer query cancels the older one and discards whatever it still returns.
/// </summary>
public sealed class ContentSearch(Func<IReadOnlyList<ISearchMachine>> machines, TimeSpan? debounce = null, TimeSpan? machineTimeout = null,
    Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    public const int MinQueryLength = 2, MaxHits = 30;
    public static readonly TimeSpan DefaultDebounce = TimeSpan.FromMilliseconds(200);
    public static readonly TimeSpan DefaultMachineTimeout = TimeSpan.FromSeconds(8);

    private readonly Lock _lock = new();
    private readonly TimeSpan _debounce = debounce ?? DefaultDebounce;
    private readonly TimeSpan _timeout = machineTimeout ?? DefaultMachineTimeout;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;
    private CancellationTokenSource? _current;
    private int _generation;
    private ContentSearchState _state = ContentSearchState.Idle;
    private readonly Dictionary<string, IReadOnlyList<SearchHit>> _hits = [];
    private readonly List<ISearchMachine> _asked = [];
    private bool _dispatched;
    private readonly Dictionary<string, MachineSearch> _status = [];

    public event Action? Changed;

    public ContentSearchState State { get { lock (_lock) return _state; } }

    /// <summary>A new query: cancels the one before it, and searches after the typing pause. Too short a query clears the results.</summary>
    public void Query(string text)
    {
        var query = text.Trim();
        CancellationTokenSource cts;
        int generation;
        lock (_lock)
        {
            _current?.Cancel();
            generation = ++_generation;
            _hits.Clear();
            _asked.Clear();
            _status.Clear();
            _dispatched = false;
            if (query.Length < MinQueryLength)
            {
                _current = null;
                _state = ContentSearchState.Idle;
                cts = null!;
            }
            else
            {
                cts = _current = new CancellationTokenSource();
                _state = new ContentSearchState(query, true, [], []);
            }
        }
        Changed?.Invoke();
        if (cts is not null) _ = RunAsync(query, generation, cts);
    }

    /// <summary>Drops the query and anything still running.</summary>
    public void Clear() => Query("");

    private async Task RunAsync(string query, int generation, CancellationTokenSource cts)
    {
        try
        {
            await _delay(_debounce, cts.Token).ConfigureAwait(false);
            IReadOnlyList<ISearchMachine> asked;
            lock (_lock)
            {
                if (generation != _generation) return;
                asked = machines();
                _dispatched = true;
                foreach (var m in asked)
                {
                    var status = m.Online
                        ? new MachineSearch(m.Id, m.Label, SearchStatus.Searching, null, 0)
                        : new MachineSearch(m.Id, m.Label, SearchStatus.Offline, m.OfflineReason ?? "offline", 0);
                    _asked.Add(m);
                    _status[m.Id] = status;
                }
                Publish(generation, query);
            }
            Changed?.Invoke();
            await Task.WhenAll(asked.Where(m => m.Online).Select(m => AskAsync(m, query, generation, cts.Token))).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            // Nobody awaits this run: a throwing machine list or label must end the search, not strand it as pending.
            lock (_lock)
            {
                if (generation != _generation) return;
                _dispatched = true;
                foreach (var (id, s) in _status.Where(p => p.Value.Status == SearchStatus.Searching).ToList())
                    _status[id] = s with { Status = SearchStatus.Failed, Message = e.Message };
                Publish(generation, query);
            }
            Changed?.Invoke();
        }
        finally
        {
            // The token source is disposed once its run ends, so no query leaves one behind.
            lock (_lock) { if (ReferenceEquals(_current, cts)) _current = null; }
            cts.Dispose();
        }
    }

    private async Task AskAsync(ISearchMachine machine, string query, int generation, CancellationToken ct)
    {
        MachineSearch outcome;
        IReadOnlyList<SearchHit> found = [];
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(_timeout);
        try
        {
            found = await machine.SearchAsync(query, limit.Token).ConfigureAwait(false);
            outcome = new MachineSearch(machine.Id, machine.Label, SearchStatus.Done, null, found.Count);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (OperationCanceledException)
        {
            outcome = new MachineSearch(machine.Id, machine.Label, SearchStatus.TimedOut, $"{machine.Label} didn't answer in time", 0);
        }
        catch (Exception e)
        {
            outcome = new MachineSearch(machine.Id, machine.Label, SearchStatus.Failed, e.Message, 0);
        }
        lock (_lock)
        {
            // A newer query began while this one was out: its answer is stale and must not reach the list.
            if (generation != _generation) return;
            _hits[machine.Id] = found;
            _status[machine.Id] = outcome;
            Publish(generation, query);
        }
        Changed?.Invoke();
    }

    // Callers hold the lock. Merges every answer so far, newest chat first, one row per chat.
    private void Publish(int generation, string query)
    {
        var merged = _hits.Values.SelectMany(h => h)
            .GroupBy(h => h.Ref)
            .Select(g => g.OrderByDescending(h => h.LastActive).First())
            .OrderByDescending(h => h.LastActive)
            .Take(MaxHits)
            .ToList();
        var machinesNow = _asked.Select(m => _status[m.Id]).ToList();
        var pending = !_dispatched || machinesNow.Any(m => m.Status == SearchStatus.Searching);
        _state = new ContentSearchState(query, pending, merged, machinesNow);
    }
}

/// <summary>A machine of the gateway pool searched through its REST API, one request per agent (the endpoint is profile-scoped).</summary>
public sealed class GatewaySearchMachine(GatewayHost host) : ISearchMachine
{
    public string Id => host.Id;
    public string Label => host.Label;

    public bool Online => host.Service is { State: GatewayState.Connected } && host.Chats is { Catalog: not null, Search: not null };

    public string? OfflineReason => host.Problem ?? host.Service?.Error ?? (host.Service is { State: GatewayState.Connecting } ? "connecting" : "not connected");

    public async Task<IReadOnlyList<SearchHit>> SearchAsync(string query, CancellationToken ct)
    {
        if (host.Chats is not { Catalog: { } catalog, Search: { } search }) return [];
        var calls = catalog.Profiles.Select(async p =>
        {
            try { return (Hits: await search.SearchAsync(p.Profile.Name, p.Profile.Home, query, SessionSearch.DefaultLimit, ct).ConfigureAwait(false), Error: (Exception?)null); }
            catch (Exception e) when (e is not OperationCanceledException) { return (Hits: (IReadOnlyList<SearchHit>)[], Error: e); }
        }).ToList();
        return Combine(await Task.WhenAll(calls).ConfigureAwait(false));
    }

    /// <summary>The machine's hits from each agent's answer. Some agents failing leaves the others' hits; only when every agent
    /// failed does the machine report it.</summary>
    internal static IReadOnlyList<SearchHit> Combine(IReadOnlyList<(IReadOnlyList<SearchHit> Hits, Exception? Error)> answers)
    {
        if (answers.Count > 0 && answers.All(a => a.Error is not null)) throw answers[0].Error!;
        return [.. answers.SelectMany(a => a.Hits)];
    }
}
