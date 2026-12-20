namespace Mercury.Core.Groups;

/// <summary>One file in the groups folder: its group, or why it can't be read. <see cref="Name"/> is the group's name, else the file's.</summary>
public sealed record GroupEntry(string Key, string Path, string Name, GroupFile? Group, string? Error);

/// <summary>
/// The groups folder: every <c>*.md</c> in it is one group. The folder is read when it is set and again when a file in
/// it changes (a file watcher, debounced so one save, which writes several times, reads once); nothing polls.
/// An empty folder setting means the feature is off.
/// </summary>
public sealed class GroupStore : IDisposable
{
    private readonly TimeSpan _debounce;
    private readonly Lock _lock = new();
    private readonly Timer _timer;
    private FileSystemWatcher? _watcher;
    private string? _folder;
    private IReadOnlyList<GroupEntry> _entries = [];

    public GroupStore(TimeSpan? debounce = null)
    {
        _debounce = debounce ?? TimeSpan.FromMilliseconds(400);
        _timer = new Timer(_ => Reload(), null, Timeout.Infinite, Timeout.Infinite);
    }

    /// <summary>Raised on any thread after the list was re-read.</summary>
    public event Action? Changed;

    /// <summary>The folder being read (<c>~</c> expanded); null while the feature is off.</summary>
    public string? Folder { get { lock (_lock) return _folder; } }

    public bool Enabled => Folder is not null;

    /// <summary>Why the folder can't be read (missing); null when it can.</summary>
    public string? Problem { get; private set; }

    public IReadOnlyList<GroupEntry> Entries { get { lock (_lock) return _entries; } }

    public GroupEntry? Find(string key) => Entries.FirstOrDefault(e => e.Key == key);

    /// <summary>A folder setting as a path: <c>~</c> is the home folder; blank means none.</summary>
    public static string? Expand(string? setting)
    {
        var text = setting?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (text == "~") return home;
        return text.StartsWith("~/", StringComparison.Ordinal) || text.StartsWith("~\\", StringComparison.Ordinal)
            ? Path.Combine(home, text[2..])
            : text;
    }

    /// <summary>Points the store at a folder (blank turns the feature off) and reads it now.</summary>
    public void SetFolder(string? setting)
    {
        var folder = Expand(setting);
        lock (_lock)
        {
            _watcher?.Dispose();
            _watcher = null;
            _folder = folder;
            if (folder is not null && Directory.Exists(folder)) _watcher = Watch(folder);
        }
        Reload();
    }

    private FileSystemWatcher? Watch(string folder)
    {
        try
        {
            var watcher = new FileSystemWatcher(folder)
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                IncludeSubdirectories = false,
            };
            FileSystemEventHandler onChange = (_, _) => _timer.Change(_debounce, Timeout.InfiniteTimeSpan);
            watcher.Changed += onChange;
            watcher.Created += onChange;
            watcher.Deleted += onChange;
            watcher.Renamed += (_, _) => _timer.Change(_debounce, Timeout.InfiniteTimeSpan);
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Reads the folder now.</summary>
    public void Reload()
    {
        string? folder;
        lock (_lock) folder = _folder;
        var (entries, problem) = Read(folder);
        lock (_lock)
        {
            if (_folder != folder) return;
            _entries = entries;
            Problem = problem;
        }
        Changed?.Invoke();
    }

    private static (IReadOnlyList<GroupEntry> Entries, string? Problem) Read(string? folder)
    {
        if (folder is null) return ([], null);
        if (!Directory.Exists(folder)) return ([], $"Folder not found: {folder}");
        var entries = new List<GroupEntry>();
        try
        {
            foreach (var path in Directory.EnumerateFiles(folder, "*.md"))
            {
                var file = Path.GetFileName(path);
                var key = Path.GetFileNameWithoutExtension(path);
                try
                {
                    var result = GroupFileParser.Parse(File.ReadAllText(path), file, path);
                    entries.Add(new GroupEntry(key, path, result.Group?.Name ?? key, result.Group, result.Error));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    entries.Add(new GroupEntry(key, path, key, null, $"Couldn't read the file: {e.Message}"));
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return ([], $"Couldn't read the folder: {e.Message}");
        }
        return ([.. entries.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.Key, StringComparer.Ordinal)], null);
    }

    public void Dispose()
    {
        lock (_lock) { _watcher?.Dispose(); _watcher = null; }
        _timer.Dispose();
    }
}
