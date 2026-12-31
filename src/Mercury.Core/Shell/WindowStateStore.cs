namespace Mercury.Core.Shell;

/// <summary>
/// window-state.json beside layout.json: this computer's window position, never synced. It is a file of its own
/// because a layout.json write raises the shell's change event and redraws the page, which a window drag must not do,
/// and because layout.json's reader drops fields it doesn't know. A null path (headless and self-check runs) reads and writes nothing.
/// </summary>
public sealed class WindowStateStore(string? path, Action<string>? log = null)
{
    public const string FileName = "window-state.json";

    private readonly Lock _gate = new();
    private WindowState? _last;

    public static string FileIn(string folder) => Path.Combine(folder, FileName);

    public WindowState? Load()
    {
        if (path is null) return null;
        try
        {
            lock (_gate) return _last = File.Exists(path) ? WindowStateFile.Parse(File.ReadAllText(path)) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public void Save(WindowState state)
    {
        if (path is null) return;
        lock (_gate)
        {
            if (state == _last) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                string? existing = null;
                try { if (File.Exists(path)) existing = File.ReadAllText(path); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                File.WriteAllText(path + ".tmp", WindowStateFile.Serialize(state, existing));
                File.Move(path + ".tmp", path, overwrite: true);
                _last = state;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                var message = $"window state write failed: {e.GetType().Name}: {e.Message}";
                if (log is null) Mercury.Core.Peers.PeerLog.Write("window", message); else log(message);
            }
        }
    }
}
