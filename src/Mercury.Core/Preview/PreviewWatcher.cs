namespace Mercury.Core.Preview;

/// <summary>
/// Keeps a file tab current: when the file changes on this Mac the tab reloads, after a short pause so a save that
/// writes in several steps reloads once (the reference client waits 200 ms); when it is deleted the tab says so, and
/// when it comes back the tab loads it again. Only files on this Mac are watched.
/// </summary>
public sealed class PreviewWatcher : IDisposable
{
    public static readonly TimeSpan DefaultDebounce = TimeSpan.FromMilliseconds(200);

    private readonly PreviewPaneState _pane;
    private readonly TimeSpan _debounce;
    private readonly Lock _lock = new();
    private bool _disposed;
    private readonly Dictionary<(Guid Tab, string Path), Watch> _watches = [];

    public PreviewWatcher(PreviewPaneState pane, TimeSpan? debounce = null)
    {
        _pane = pane;
        _debounce = debounce ?? DefaultDebounce;
        pane.Changed += Sync;
        Sync();
    }

    /// <summary>Opens a watch for each local file tab not watched yet and drops the watches of tabs that went.</summary>
    private void Sync()
    {
        var wanted = _pane.Tabs.Where(t => t.Target.IsFile && t.Origin.IsLocal).Select(t => (t.Id, t.Target.Location)).ToHashSet();
        lock (_lock)
        {
            foreach (var key in _watches.Keys.Where(k => !wanted.Contains(k)).ToList())
            {
                _watches[key].Dispose();
                _watches.Remove(key);
            }
            foreach (var key in wanted)
                if (!_watches.ContainsKey(key) && Watch.Start(key.Location, _debounce, () => Fire(key.Id, key.Location)) is { } watch)
                    _watches[key] = watch;
        }
    }

    // A timer callback already queued when Dispose ran still lands here, so the flag is checked at the point of effect.
    internal void Fire(Guid tab, string path)
    {
        if (Volatile.Read(ref _disposed) || _pane.Find(tab) is null) return;
        if (File.Exists(path)) _pane.Reload(tab);
        else _pane.SetMissing(tab, true);
    }

    public void Dispose()
    {
        Volatile.Write(ref _disposed, true);
        _pane.Changed -= Sync;
        lock (_lock)
        {
            foreach (var watch in _watches.Values) watch.Dispose();
            _watches.Clear();
        }
    }

    private sealed class Watch : IDisposable
    {
        private readonly FileSystemWatcher _fs;
        private readonly Timer _timer;
        private bool _disposed;

        private Watch(FileSystemWatcher fs, Timer timer) => (_fs, _timer) = (fs, timer);

        public static Watch? Start(string path, TimeSpan debounce, Action fire)
        {
            var directory = Path.GetDirectoryName(path);
            if (directory is null || !Directory.Exists(directory)) return null;
            try
            {
                var name = Path.GetFileName(path);
                var timer = new Timer(_ => fire(), null, Timeout.Infinite, Timeout.Infinite);
                var fs = new FileSystemWatcher(directory, name)
                {
                    NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.FileName | NotifyFilters.CreationTime,
                };
                var watch = new Watch(fs, timer);
                void Touch(object? s, FileSystemEventArgs e) { if (!watch._disposed) timer.Change(debounce, Timeout.InfiniteTimeSpan); }
                fs.Changed += Touch;
                fs.Created += Touch;
                fs.Deleted += Touch;
                fs.Renamed += (s, e) => Touch(s, e);
                fs.EnableRaisingEvents = true;
                return watch;
            }
            catch (Exception e) when (e is ArgumentException or IOException or PlatformNotSupportedException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        public void Dispose()
        {
            _disposed = true;
            _fs.Dispose();
            _timer.Dispose();
        }
    }
}
