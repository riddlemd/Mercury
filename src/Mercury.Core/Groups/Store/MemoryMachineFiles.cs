namespace Mercury.Core.Groups.Store;

/// <summary>
/// A machine's files held in memory, for tests and the self-check: behaves like the Hermes routes the store uses (write needs
/// an existing parent folder, mkdir makes parents, a missing file stats and reads as null, a missing folder lists as null),
/// with a fresh stamp on every write. <see cref="Offline"/>, <see cref="Fail"/>, <see cref="Delay"/> and the
/// <see cref="AfterRead"/>/<see cref="BeforeWrite"/> hooks let a test stage an unreachable machine, a refusal, a slow
/// answer or another writer slipping in.
/// </summary>
public sealed class MemoryMachineFiles(string home, Func<DateTimeOffset>? now = null) : IMachineFiles
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, (string Text, string Stamp, double Mtime)> _files = new(StringComparer.Ordinal);
    private readonly HashSet<string> _dirs = new(StringComparer.Ordinal);
    private int _version;

    public string Home { get; } = home.TrimEnd('/', '\\');

    public bool Offline { get; set; }

    /// <summary>A refusal for a call (<c>"write"</c>, <c>"read"</c>, <c>"stat"</c>, <c>"mkdir"</c>, <c>"list"</c>, <c>"delete"</c>) on a path, or null.</summary>
    public Func<string, string, string?>? Fail { get; set; }

    public TimeSpan Delay { get; set; }

    /// <summary>Runs after a read returned (a test's other writer can change the file here).</summary>
    public event Action<string>? AfterRead;

    /// <summary>Runs just before a write lands.</summary>
    public event Action<string>? BeforeWrite;

    /// <summary>Every write that landed, in order (path).</summary>
    public List<string> Writes { get; } = [];

    private char Sep => StorePaths.Separator(Home);

    private string? Parent(string path)
    {
        var at = path.LastIndexOf(Sep);
        return at > 0 ? path[..at] : null;
    }

    private async Task Enter(string op, string path, CancellationToken ct)
    {
        if (Delay > TimeSpan.Zero) await Task.Delay(Delay, ct).ConfigureAwait(false);
        if (Offline) throw new MachineFilesException("the machine is offline");
        if (Fail?.Invoke(op, path) is { } why) throw new MachineFilesException(why);
    }

    /// <summary>The agents the machine reports with their homes; null (the default) is a machine that can't say, so nothing is concluded.</summary>
    public IReadOnlyList<MachineAgent>? Agents { get; set; }

    public async Task<IReadOnlyList<MachineAgent>?> AgentsAsync(CancellationToken ct = default)
    {
        await Enter("agents", Home, ct).ConfigureAwait(false);
        return Agents;
    }

    public async Task<string> HomeAsync(CancellationToken ct = default)
    {
        await Enter("home", Home, ct).ConfigureAwait(false);
        return Home;
    }

    public async Task<FileStat?> StatAsync(string path, CancellationToken ct = default)
    {
        await Enter("stat", path, ct).ConfigureAwait(false);
        lock (_lock) return _files.TryGetValue(path, out var f) ? new FileStat(f.Stamp, f.Mtime, f.Text.Length) : null;
    }

    public async Task<string?> ReadTextAsync(string path, CancellationToken ct = default)
    {
        await Enter("read", path, ct).ConfigureAwait(false);
        string? text;
        lock (_lock) text = _files.TryGetValue(path, out var f) ? f.Text : null;
        AfterRead?.Invoke(path);
        return text;
    }

    public async Task WriteTextAsync(string path, string content, CancellationToken ct = default)
    {
        await Enter("write", path, ct).ConfigureAwait(false);
        BeforeWrite?.Invoke(path);
        lock (_lock)
        {
            if (Parent(path) is { } parent && !_dirs.Contains(parent)) throw new MachineFilesException("Parent directory does not exist");
            Store(path, content);
            Writes.Add(path);
        }
    }

    public async Task MkdirAsync(string path, CancellationToken ct = default)
    {
        await Enter("mkdir", path, ct).ConfigureAwait(false);
        lock (_lock) MakeDirs(path);
    }

    public async Task DeleteAsync(string path, bool recursive, CancellationToken ct = default)
    {
        await Enter("delete", path, ct).ConfigureAwait(false);
        lock (_lock)
        {
            if (_files.Remove(path)) return;
            var prefix = path + Sep;
            var inside = _files.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList();
            if (inside.Count > 0 && !recursive) throw new MachineFilesException("Directory not empty");
            foreach (var k in inside) _files.Remove(k);
            _dirs.RemoveWhere(d => d == path || d.StartsWith(prefix, StringComparison.Ordinal));
        }
    }

    public async Task<IReadOnlyList<FileEntry>?> ListAsync(string path, CancellationToken ct = default)
    {
        await Enter("list", path, ct).ConfigureAwait(false);
        lock (_lock)
        {
            if (!_dirs.Contains(path)) return null;
            var prefix = path + Sep;
            var dirs = _dirs.Where(d => d.StartsWith(prefix, StringComparison.Ordinal) && !d[prefix.Length..].Contains(Sep))
                .Select(d => new FileEntry(d[prefix.Length..], d, true));
            var files = _files.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal) && !k[prefix.Length..].Contains(Sep))
                .Select(k => new FileEntry(k[prefix.Length..], k, false));
            return [.. dirs.Concat(files).OrderBy(e => !e.IsDirectory).ThenBy(e => e.Name, StringComparer.Ordinal)];
        }
    }

    // ---- direct access for tests: a bot editing its own copy, a person editing by hand ----

    /// <summary>Writes a file directly (making its folders), as something outside Mercury would.</summary>
    public void Put(string path, string text)
    {
        lock (_lock)
        {
            if (Parent(path) is { } parent) MakeDirs(parent);
            Store(path, text);
        }
    }

    public string? Read(string path) { lock (_lock) return _files.TryGetValue(path, out var f) ? f.Text : null; }

    public bool Exists(string path) { lock (_lock) return _files.ContainsKey(path) || _dirs.Contains(path); }

    public IReadOnlyList<string> Paths { get { lock (_lock) return [.. _files.Keys.Order(StringComparer.Ordinal)]; } }

    private void Store(string path, string text)
    {
        _version++;
        var at = (now ?? (() => DateTimeOffset.UtcNow))();
        _files[path] = (text, $"stamp-{_version:x4}-{(uint)path.GetHashCode():x8}", at.ToUnixTimeMilliseconds());
    }

    private void MakeDirs(string path)
    {
        for (var p = path; p is not null && p.Length > Home.Length - 1; p = Parent(p)) _dirs.Add(p);
        _dirs.Add(Home);
    }
}
