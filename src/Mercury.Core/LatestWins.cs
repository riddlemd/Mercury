using System.Runtime.ExceptionServices;

namespace Mercury.Core;

/// <summary>
/// Runs <c>work</c> one request at a time. A request that arrives while a run is going doesn't start a second one and isn't dropped:
/// the newest value runs once more when the current run ends, so a change made mid-run is always acted on. Callers who joined a run
/// wait for it to settle; only the caller whose request started the run sees an exception from it (and a failed run never blocks the
/// next one).
/// </summary>
public sealed class LatestWins<T>(Func<T, CancellationToken, Task> work)
{
    private readonly Lock _lock = new();
    private bool _running;
    private bool _pending;
    private T? _latest;
    private TaskCompletionSource? _idle;

    public async Task RequestAsync(T value, CancellationToken ct = default)
    {
        TaskCompletionSource idle;
        Task? running = null;
        lock (_lock)
        {
            _latest = value;
            _pending = true;
            idle = _idle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (_running) running = idle.Task;
            else _running = true;
        }
        if (running is not null) { await running.ConfigureAwait(false); return; }
        Exception? error = null;
        try
        {
            while (true)
            {
                T next;
                lock (_lock)
                {
                    if (!_pending) { _running = false; _idle = null; break; }
                    next = _latest!;
                    _pending = false;
                }
                try { await work(next, ct).ConfigureAwait(false); }
                catch (Exception e) when (e is not OperationCanceledException) { error ??= e; }
            }
        }
        finally
        {
            // A cancelled run leaves nothing pending and lets the next request start afresh.
            lock (_lock) { if (_running) { _running = false; _pending = false; _idle = null; } }
            idle.SetResult();
        }
        if (error is not null) ExceptionDispatchInfo.Capture(error).Throw();
    }
}
