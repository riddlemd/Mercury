namespace Mercury.Core;

public enum WatchAction { None, Restart, Tell }

/// <summary>A background loop that only its own stop token can end: each tick, then a wait, again and again. A tick or wait that
/// throws (a network timeout arrives as a "cancelled" error too) is reported through <see cref="Failed"/> and the loop goes on.
/// <see cref="LastBeat"/> moves at every pass, so a watcher can tell a loop that stopped coming round (<see cref="Stalled"/>).</summary>
public sealed class BackgroundLoop(Func<CancellationToken, Task> tick, Func<CancellationToken, Task> wait, Func<DateTimeOffset>? clock = null, TimeSpan? failurePause = null)
{
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.Now);
    private readonly TimeSpan _failurePause = failurePause ?? TimeSpan.FromSeconds(1);
    private long _lastBeatTicks;

    /// <summary>A tick or wait failed (the loop carries on).</summary>
    public event Action<Exception>? Failed;

    public DateTimeOffset LastBeat => new(Interlocked.Read(ref _lastBeatTicks), TimeSpan.Zero);

    public void Beat() => Interlocked.Exchange(ref _lastBeatTicks, _clock().UtcTicks);

    public bool Stalled(DateTimeOffset now, TimeSpan limit) => now - LastBeat > limit;

    /// <summary>What a watchdog does with a loop: nothing while it beats, a fresh loop the first time it stalls, and once a
    /// restarted loop stalls too, tell the person (only once).</summary>
    public static WatchAction Decide(bool stalled, bool restarted, bool told) =>
        !stalled ? WatchAction.None : !restarted ? WatchAction.Restart : told ? WatchAction.None : WatchAction.Tell;

    /// <summary>Runs until <paramref name="stop"/> is cancelled; only that cancel ends it.</summary>
    public async Task RunAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            // Never run a pass inline on the caller's thread: a tick and wait that finish at once would otherwise never return.
            await Task.Yield();
            Beat();
            try { await tick(stop).ConfigureAwait(false); }
            catch (Exception e) when (!stop.IsCancellationRequested) { Failed?.Invoke(e); }
            catch (Exception) { return; } // stopping: whatever the last pass threw ends the loop quietly
            try { await wait(stop).ConfigureAwait(false); }
            catch (Exception e) when (!stop.IsCancellationRequested)
            {
                Failed?.Invoke(e);
                // A wait that fails at once would spin the loop flat out.
                try { await Task.Delay(_failurePause, stop).ConfigureAwait(false); }
                catch (Exception) { return; } // stopping: whatever the last pass threw ends the loop quietly
            }
            catch (Exception) { return; } // stopping: whatever the last pass threw ends the loop quietly
        }
    }
}
