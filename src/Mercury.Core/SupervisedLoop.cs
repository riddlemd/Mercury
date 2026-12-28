namespace Mercury.Core;

/// <summary>
/// A <see cref="BackgroundLoop"/> with a watchdog's restart: each loop runs on its own token linked to the app's stop, and a
/// replacement cancels the one before it, so a loop that was only stuck (not dead) ends when it wakes instead of ticking beside the
/// new one. The restart state is guarded, since the watchdog timer and the loops run on different threads.
/// </summary>
public sealed class SupervisedLoop(Func<BackgroundLoop> make, CancellationToken stop)
{
    private readonly Lock _lock = new();
    private BackgroundLoop? _loop;
    private CancellationTokenSource? _own;
    private bool _restarted;

    /// <summary>Starts the first loop.</summary>
    public void Start() { lock (_lock) StartLocked(); }

    private void StartLocked()
    {
        _own?.Cancel();
        _own = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var loop = _loop = make();
        var token = _own.Token;
        _ = Task.Run(() => loop.RunAsync(token));
    }

    /// <summary>One watchdog tick: restarts the loop the first time it stalls (<see cref="BackgroundLoop.Decide"/>); the old loop's
    /// last beat comes back for the log.</summary>
    public (WatchAction Action, DateTimeOffset LastBeat) Watch(DateTimeOffset now, TimeSpan limit, bool told)
    {
        lock (_lock)
        {
            if (_loop is not { } loop || stop.IsCancellationRequested) return (WatchAction.None, default);
            var action = BackgroundLoop.Decide(loop.Stalled(now, limit), _restarted, told);
            var last = loop.LastBeat;
            if (action == WatchAction.Restart) { _restarted = true; StartLocked(); }
            return (action, last);
        }
    }

    /// <summary>The loop is healthy again: a later stall may restart it once more.</summary>
    public void ClearRestarted() { lock (_lock) _restarted = false; }
}
