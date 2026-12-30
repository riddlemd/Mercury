using System.Text.Json;

namespace Mercury.Core.Agents.Folders;

/// <summary>One machine's last good read: its folders file text and its agents' homes and ids.</summary>
public sealed record CachedFolders(string Doc, Dictionary<string, CachedAgent> Agents);

public sealed record CachedAgent(string Home, string? Id);

/// <summary>
/// A display cache of each machine's last good folders read (keyed by machine id), kept in Mercury's data folder so folders paint
/// at launch before any machine answers. Never the source of truth: a live read replaces or drops an entry, and a change is always
/// a live read-modify-write. A cache that can't be read or written only costs the first paint.
/// </summary>
public sealed class AgentFolderCache(string path)
{
    private readonly Lock _lock = new();
    private Dictionary<string, CachedFolders>? _all;

    public static string DefaultPath => AppPaths.AgentFoldersCachePath(null);

    public IReadOnlyDictionary<string, CachedFolders> Load()
    {
        lock (_lock) return new Dictionary<string, CachedFolders>(All());
    }

    public void Set(string machineId, string doc, IReadOnlyDictionary<string, (string Home, string? Id)> agents)
    {
        var entry = new CachedFolders(doc, agents.ToDictionary(a => a.Key, a => new CachedAgent(a.Value.Home, a.Value.Id)));
        lock (_lock)
        {
            var all = All();
            if (all.TryGetValue(machineId, out var old) && old.Doc == entry.Doc && old.Agents.Count == entry.Agents.Count
                && old.Agents.All(a => entry.Agents.TryGetValue(a.Key, out var b) && b == a.Value)) return;
            all[machineId] = entry;
            Save(all);
        }
    }

    public void Remove(string machineId)
    {
        lock (_lock)
        {
            var all = All();
            if (all.Remove(machineId)) Save(all);
        }
    }

    private Dictionary<string, CachedFolders> All()
    {
        if (_all is not null) return _all;
        try { _all = File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<string, CachedFolders>>(File.ReadAllText(path)) ?? [] : []; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { _all = []; }
        return _all;
    }

    private void Save(Dictionary<string, CachedFolders> all)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(all));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
