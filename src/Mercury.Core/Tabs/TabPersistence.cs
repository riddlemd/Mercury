using Mercury.Core.Peers;
using System.Text.Json;

namespace Mercury.Core.Tabs;

/// <summary>
/// Saves <see cref="TabStore"/> to disk shortly after it changes (drafts change per keystroke, so writes
/// coalesce) and restores it at launch. Writes go to a temp file and are renamed in, so a crash mid-write
/// leaves the previous file whole.
/// </summary>
public sealed class TabPersistence : IAsyncDisposable
{
    private readonly TabStore _store;
    private readonly string _path;
    private readonly TimeSpan _delay;
    private readonly Lock _lock = new();
    private readonly Action<string> _log;
    private CancellationTokenSource? _pending;
    private Task _writing = Task.CompletedTask;

    public TabPersistence(TabStore store, string path, TimeSpan? delay = null, Action<string>? log = null)
    {
        _log = log ?? (m => PeerLog.Write("tabs", m));
        _store = store;
        _path = path;
        _delay = delay ?? TimeSpan.FromMilliseconds(500);
    }

    public static string DefaultPath => AppPaths.TabsPath(null);

    /// <summary>Loads the saved tabs (none, or unreadable: an empty store), then saves on every change.</summary>
    public void Attach()
    {
        if (Load() is { } snapshot) _store.Restore(snapshot);
        _store.Changed += Schedule;
    }

    public TabSnapshot? Load()
    {
        try { return File.Exists(_path) ? JsonSerializer.Deserialize<TabSnapshot>(File.ReadAllText(_path)) : null; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or NotSupportedException) { return null; }
    }

    private void Schedule()
    {
        CancellationTokenSource next;
        lock (_lock)
        {
            _pending?.Cancel();
            _pending = next = new CancellationTokenSource();
        }
        _ = Task.Delay(_delay, next.Token).ContinueWith(t =>
        {
            if (!t.IsCanceled) lock (_lock) _writing = _writing.ContinueWith(_ => Write(), TaskScheduler.Default);
        }, TaskScheduler.Default);
    }

    /// <summary>Writes now; called on quit so a draft typed in the last half second is kept.</summary>
    public void Flush()
    {
        lock (_lock) _pending?.Cancel();
        _writing.Wait();
        Write();
    }

    private void Write()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_store.Snapshot()));
            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _log($"tabs write failed: {e.GetType().Name}: {e.Message}");
        }
    }

    public ValueTask DisposeAsync()
    {
        _store.Changed -= Schedule;
        Flush();
        return ValueTask.CompletedTask;
    }
}
