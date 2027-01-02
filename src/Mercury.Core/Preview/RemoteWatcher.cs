namespace Mercury.Core.Preview;

/// <summary>What one look at a file on another machine said: its change stamp, that it is gone, or that the machine has no way to
/// say (a Hermes without <c>/api/fs/stat</c>). Anything else (offline, refused, slow) is a failure: the stamp stays as it was.</summary>
public sealed record RemoteStat(string? Stamp, bool Missing = false, bool Unsupported = false)
{
    public static RemoteStat Gone { get; } = new(Stamp: null, Missing: true);
    public static RemoteStat NoRoute { get; } = new(Stamp: null, Unsupported: true);
    public static RemoteStat Failed { get; } = new(Stamp: null);
}

/// <summary>
/// Keeps the file tab in front current when the file is on another machine, where nothing here can watch it: the machine's
/// <c>/api/fs/stat</c> is asked about every 1.5 s and the tab reloads when the file's change stamp moves (the reference client's
/// browser preview does the same). Only the tab on screen is asked about: the front tab of the chat in front, with the pane
/// open. A file that goes says so and loads again when it comes back. A look that fails waits longer each time (up to 15 s),
/// and a machine without the route is not asked again.
/// </summary>
public sealed class RemoteWatcher : IDisposable
{
    public static readonly TimeSpan DefaultEvery = TimeSpan.FromMilliseconds(1500);
    public static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(15);

    private readonly PreviewPaneState _pane;
    private readonly Func<Guid?> _activeOwner;
    private readonly Func<PreviewOrigin, string, CancellationToken, Task<RemoteStat>> _stat;
    private readonly Func<DateTimeOffset> _now;
    private readonly Timer? _timer;
    private readonly CancellationTokenSource _stop = new();
    private readonly HashSet<string> _noRoute = [];
    private (Guid Tab, string Path)? _watched;
    private string? _stamp;
    private int _failures;
    private DateTimeOffset _nextAt;
    private int _busy;

    public RemoteWatcher(PreviewPaneState pane, Func<Guid?> activeOwner, Func<PreviewOrigin, string, CancellationToken, Task<RemoteStat>> stat,
        TimeSpan? every = null, Func<DateTimeOffset>? now = null, bool start = true)
    {
        (_pane, _activeOwner, _stat, _now) = (pane, activeOwner, stat, now ?? (() => DateTimeOffset.UtcNow));
        var period = every ?? DefaultEvery;
        if (start) _timer = new Timer(_ => _ = TickAsync(), null, period, period);
    }

    /// <summary>One look (the timer's; tests call it). Skipped while the previous one is still out.</summary>
    public async Task TickAsync()
    {
        if (_stop.IsCancellationRequested || Interlocked.Exchange(ref _busy, 1) == 1) return;
        try
        {
            var tab = _pane.Collapsed ? null : _pane.SelectedFor(_activeOwner());
            if (tab is null || !tab.Target.IsFile || tab.Origin.IsLocal || _noRoute.Contains(tab.Origin.Gateway))
            {
                _watched = null;
                return;
            }
            var key = (tab.Id, tab.Target.Location);
            if (_watched != key) (_watched, _stamp, _failures, _nextAt) = (key, null, 0, default);
            if (_now() < _nextAt) return;

            RemoteStat seen;
            try { seen = await _stat(tab.Origin, tab.Target.Location, _stop.Token).ConfigureAwait(false); }
            catch (Exception e) when (e is not OperationCanceledException) { seen = RemoteStat.Failed; }
            if (_watched != key || _pane.Find(tab.Id) is not { } current) return;

            if (seen.Unsupported) { _noRoute.Add(tab.Origin.Gateway); return; }
            if (seen.Stamp is null && !seen.Missing)
            {
                _failures++;
                var wait = TimeSpan.FromMilliseconds(Math.Min(MaxBackoff.TotalMilliseconds, DefaultEvery.TotalMilliseconds * Math.Pow(2, _failures)));
                _nextAt = _now() + wait;
                return;
            }
            _failures = 0;
            if (seen.Missing)
            {
                if (!current.Missing) _pane.SetMissing(tab.Id, true);
                _stamp = null;
                return;
            }
            // The first look is the baseline; a moved stamp, or a file back after going, loads the tab again.
            if (current.Missing || (_stamp is not null && _stamp != seen.Stamp)) _pane.Reload(tab.Id);
            _stamp = seen.Stamp;
        }
        finally { Interlocked.Exchange(ref _busy, 0); }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _timer?.Dispose();
    }
}
