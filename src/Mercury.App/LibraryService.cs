using Mercury.Core.Gateway;
using Mercury.Core.Library;
using Mercury.Core.Peers;

namespace Mercury.App;

/// <summary>What the Library knows of one machine while and after reading it.</summary>
public sealed record LibraryMachineState(string Id, string Name, bool Online, LibraryProgress? Reading, int Failed, string? Error);

/// <summary>
/// The Library's reader: keeps every connected machine's recent chats' items in memory (<see cref="LibraryIndex"/>) and brings
/// them up to date when the page opens (if older than <see cref="StaleAfter"/>), when a machine (re)connects, or on demand. No timer.
/// </summary>
public sealed class LibraryService(GatewayPool pool) : IDisposable
{
    /// <summary>An index older than this is checked again when the page opens (Hermes desktop's <c>STALE_AFTER_MS</c>).</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(30);

    private readonly object _lock = new();
    private readonly Dictionary<string, LibraryMachineState> _machines = [];
    private readonly ReadGate _gate = new();
    private readonly HashSet<string> _wasOnline = [];
    private readonly CancellationTokenSource _stop = new();
    private int _open;

    public LibraryIndex Index { get; } = new();

    public DateTimeOffset? CheckedAt { get; private set; }

    public event Action? Changed;

    /// <summary>Every machine, in the pool's order, with what was last read of it.</summary>
    public IReadOnlyList<LibraryMachineState> Machines()
    {
        lock (_lock)
            return [.. pool.Hosts.Select(h => (_machines.GetValueOrDefault(h.Id) ?? new LibraryMachineState(h.Id, "", false, null, 0, null)) with { Name = pool.MachineName(h), Online = IsOnline(h) })];
    }

    public bool Reading => _gate.Busy;

    private static bool IsOnline(GatewayHost host) => host.Service?.State == GatewayState.Connected && host.Chats?.Agents is not null;

    /// <summary>The Library page opened: check again if what was read is old.</summary>
    public void PageOpened()
    {
        if (Interlocked.Increment(ref _open) == 1) pool.Changed += OnPool;
        MarkOnline();
        if (CheckedAt is not { } at || DateTimeOffset.UtcNow - at > StaleAfter) _ = RefreshAsync();
    }

    public void PageClosed()
    {
        if (Interlocked.Decrement(ref _open) == 0) pool.Changed -= OnPool;
    }

    // A machine that connects (or reconnects) while the page is open is read then.
    private void OnPool()
    {
        foreach (var host in pool.Hosts)
        {
            var online = IsOnline(host);
            bool came = false;
            lock (_lock)
            {
                if (online) came = _wasOnline.Add(host.Id);
                else _wasOnline.Remove(host.Id);
            }
            if (came) _ = RefreshHostAsync(host);
        }
        Changed?.Invoke();
    }

    private void MarkOnline()
    {
        lock (_lock)
            foreach (var host in pool.Hosts) if (IsOnline(host)) _wasOnline.Add(host.Id);
    }

    /// <summary>Reads every connected machine (the page's Refresh button).</summary>
    public Task RefreshAsync()
    {
        MarkOnline();
        return Task.WhenAll(pool.Hosts.Select(RefreshHostAsync)).ContinueWith(_ =>
        {
            CheckedAt = DateTimeOffset.UtcNow;
            Changed?.Invoke();
        }, TaskScheduler.Default);
    }

    private async Task RefreshHostAsync(GatewayHost host)
    {
        if (!IsOnline(host) || host.Chats?.Agents is not { } agents) { Set(host, m => m with { Reading = null }); return; }
        // A reconnect during a read is remembered, and the read runs once more when this one ends.
        if (!_gate.TryStart(host.Id)) return;
        try
        {
            var profiles = (host.Chats.Catalog?.Profiles ?? []).Select(p => p.Profile.Name).ToList();
            Set(host, m => m with { Reading = new LibraryProgress(0, 0), Error = null });
            var result = await LibraryReader.RefreshAsync(host.Id, profiles, new AgentsLibrarySource(agents), Index,
                p => Set(host, m => m with { Reading = p }), () => Changed?.Invoke(), _stop.Token).ConfigureAwait(false);
            Set(host, m => m with { Reading = null, Failed = result.FailedChats.Count + result.FailedProfiles.Count, Error = result.ListingFailed ? $"Couldn't list chats on {pool.MachineName(host)}." : null });
        }
        catch (Exception e) when (!_stop.IsCancellationRequested)
        {
            PeerLog.Write("library", $"reading {host.Id} failed: {e.GetType().Name}: {e.Message}");
            Set(host, m => m with { Reading = null, Error = $"Couldn't read chats on {pool.MachineName(host)}." });
        }
        finally
        {
            var again = _gate.Finish(host.Id);
            Changed?.Invoke();
            if (again && !_stop.IsCancellationRequested) _ = RefreshHostAsync(host);
        }
    }

    private void Set(GatewayHost host, Func<LibraryMachineState, LibraryMachineState> change)
    {
        lock (_lock)
            _machines[host.Id] = change(_machines.GetValueOrDefault(host.Id) ?? new LibraryMachineState(host.Id, "", false, null, 0, null));
        Changed?.Invoke();
    }

    public void Dispose()
    {
        _stop.Cancel();
        pool.Changed -= OnPool;
    }
}
