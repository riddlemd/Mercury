namespace Mercury.Core.Agents.Folders;

/// <summary>
/// When the folders are read: requests are coalesced (while a run is going, requests merge into ONE follow-up run, never one each),
/// and a machine that just connected or reconnected is refreshed alone after a short quiet time. A null set means every machine.
/// </summary>
public sealed class AgentFolderRefresher(Func<IReadOnlySet<string>?, CancellationToken, Task> run, TimeSpan debounce, CancellationToken stop = default)
{
    /// <summary>How long a connection change waits for more before its machines are read.</summary>
    public static readonly TimeSpan ConnectDebounce = TimeSpan.FromMilliseconds(300);

    private readonly Lock _lock = new();
    private bool _running, _pendingAll, _hasPending;
    private readonly HashSet<string> _pending = [];
    private Task _loop = Task.CompletedTask;
    private HashSet<string> _connected = [];
    private readonly HashSet<string> _settling = [];
    private CancellationTokenSource? _wait;

    /// <summary>Asks for a read of <paramref name="machines"/> (null: all). Completes when the run that covers it has finished.</summary>
    public Task Request(IEnumerable<string>? machines = null)
    {
        lock (_lock)
        {
            _hasPending = true;
            if (machines is null) _pendingAll = true;
            else _pending.UnionWith(machines);
            if (!_running) { _running = true; _loop = Task.Run(Drain); }
            return _loop;
        }
    }

    private async Task Drain()
    {
        while (true)
        {
            IReadOnlySet<string>? only;
            lock (_lock)
            {
                if (!_hasPending || stop.IsCancellationRequested) { _running = false; return; }
                only = _pendingAll ? null : new HashSet<string>(_pending);
                (_hasPending, _pendingAll) = (false, false);
                _pending.Clear();
            }
            try { await run(only, stop).ConfigureAwait(false); }
            catch (Exception) { } // The run reports its own failures; the loop must go on.
        }
    }

    /// <summary>The machines that are connected now: those not connected at the last call are read after the debounce.</summary>
    public void Connections(IEnumerable<string> connected)
    {
        CancellationToken token;
        lock (_lock)
        {
            var now = connected.ToHashSet();
            var arrived = now.Where(id => !_connected.Contains(id)).ToList();
            _connected = now;
            if (arrived.Count == 0) return;
            _settling.UnionWith(arrived);
            _wait?.Cancel();
            _wait = CancellationTokenSource.CreateLinkedTokenSource(stop);
            token = _wait.Token;
        }
        _ = SettleAsync(token);
    }

    private async Task SettleAsync(CancellationToken token)
    {
        try { await Task.Delay(debounce, token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        string[] ids;
        lock (_lock)
        {
            ids = [.. _settling];
            _settling.Clear();
        }
        if (ids.Length > 0) _ = Request(ids);
    }
}
