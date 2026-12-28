using System.Text.Json;

namespace Mercury.Core.Plugin;

/// <summary>
/// Which machines had a current, turned-on plugin last time Mercury looked, and for which bundled version: a small file in
/// Mercury's data folder. It lets a machine that was ready open at once after a restart while its plugin is read again in the
/// background (a slow machine otherwise sits gated for a minute). With no path it lasts for the session only.
/// </summary>
public sealed class PluginReadyMemory(string? path)
{
    private readonly Lock _gate = new();
    private Dictionary<string, string>? _ready;

    public static string FileIn(string dataFolder) => Path.Combine(dataFolder, "plugin-ready.json");

    /// <summary>Whether the machine was ready for exactly this bundled version (a newer Mercury must read it again).</summary>
    public bool WasReady(string hostId, string bundled)
    {
        lock (_gate) return Load().TryGetValue(hostId, out var version) && version == bundled;
    }

    public void Mark(string hostId, string bundled)
    {
        lock (_gate)
        {
            var ready = Load();
            if (ready.TryGetValue(hostId, out var had) && had == bundled) return;
            ready[hostId] = bundled;
            Save(ready);
        }
    }

    public void Clear(string hostId)
    {
        lock (_gate)
        {
            var ready = Load();
            if (ready.Remove(hostId)) Save(ready);
        }
    }

    private Dictionary<string, string> Load()
    {
        if (_ready is not null) return _ready;
        try
        {
            if (path is not null && File.Exists(path) && JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) is { } saved)
                return _ready = saved;
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        return _ready = [];
    }

    // A lost write only costs one slow first check next time, so a failure here is swallowed.
    private void Save(Dictionary<string, string> ready)
    {
        if (path is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(ready));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
