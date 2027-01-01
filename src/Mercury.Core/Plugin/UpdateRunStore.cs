using System.Text.Json;

namespace Mercury.Core.Plugin;

/// <summary>One machine in an Update all run and the plugin version it is being brought to.</summary>
public sealed record UpdateRunMachine(string Id, string Target);

/// <summary>An Update all that is under way: when it began and which machines it covers.</summary>
public sealed record UpdateRun(DateTimeOffset StartedAt, IReadOnlyList<UpdateRunMachine> Machines);

/// <summary>
/// The Update all run in flight, in a small file of its own in Mercury's data folder (not the layout, which holds view settings that
/// are rewritten on every window change and would carry a stale run around). It is what lets a Mercury that was closed or killed
/// mid-run (its own gateway restarting can do that) pick the run up again. With no path it lasts for the session only.
/// </summary>
public sealed class UpdateRunStore(string? path)
{
    private readonly Lock _gate = new();
    private UpdateRun? _session;

    public static string FileIn(string dataFolder) => Path.Combine(dataFolder, "plugin-update-run.json");

    public void Save(UpdateRun run)
    {
        lock (_gate)
        {
            _session = run;
            Write(() =>
            {
                var temp = path! + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(run));
                File.Move(temp, path!, overwrite: true);
            });
        }
    }

    /// <summary>The saved run, or null when there is none or the file can't be read (a damaged file is no run).</summary>
    public UpdateRun? Load()
    {
        lock (_gate)
        {
            if (path is null) return _session;
            try { return File.Exists(path) ? JsonSerializer.Deserialize<UpdateRun>(File.ReadAllText(path)) : null; }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return null; }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _session = null;
            Write(() => File.Delete(path!));
        }
    }

    // A lost write only costs the resume after a crash, so a failure here is swallowed.
    private void Write(Action action)
    {
        if (path is null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            action();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
