namespace Mercury.Core.Shell;

/// <summary>
/// Collapses a burst of move/resize events into one run <c>delay</c> after the last. <see cref="Flush"/> runs at
/// once and cancels the pending timer: a quit right after a drag must still save, so it runs even with nothing pending.
/// </summary>
public sealed class TrailingDebounce(TimeSpan delay, Action run, Func<TimeSpan, Action, IDisposable> schedule) : IDisposable
{
    private readonly Lock _gate = new();
    private readonly Lock _running = new();
    private IDisposable? _timer;
    private long _generation;
    private bool _disposed;

    public static IDisposable ThreadTimer(TimeSpan delay, Action fire)
    {
        var timer = new Timer(_ => fire(), null, delay, Timeout.InfiniteTimeSpan);
        return timer;
    }

    public void Poke()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _timer?.Dispose();
            var mine = ++_generation;
            _timer = schedule(delay, () => Fire(mine));
        }
    }

    public void Flush()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _timer?.Dispose();
            _timer = null;
            _generation++;
        }
        Run();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _timer?.Dispose();
            _timer = null;
            _generation++;
        }
    }

    private void Fire(long generation)
    {
        // A timer that was replaced or flushed may still have been queued; only the newest poke runs.
        lock (_gate)
        {
            if (generation != _generation) return;
            _timer = null;
        }
        Run();
    }

    // One run at a time: a timer firing while a close flushes must not write the file twice at once.
    private void Run() { lock (_running) run(); }
}
