using System.Text.Json;

namespace Mercury.Core.Groups.Board;

/// <summary>
/// The person's own Vikunja token for each group's board, kept in a file of this Mercury's data folder only: owner-only
/// permissions, never in the group store (which syncs to other machines), <c>layout.json</c> or a log. Mercury has no
/// keychain-backed secret store of its own (the remote machines' tokens live in Hermes's files), so this is the same
/// footing as an agent's <c>.env</c>. With no path the tokens live for the session only (tests, headless runs).
/// </summary>
public sealed class BoardTokenStore(string? path)
{
    private readonly Lock _gate = new();
    private Dictionary<string, string>? _tokens;

    /// <summary>A group's token changed (its key); the board tab and the settings follow.</summary>
    public event Action<string>? Changed;

    public static string FileIn(string dataFolder) => Path.Combine(dataFolder, "board-tokens.json");

    public string? Get(string groupKey)
    {
        lock (_gate) return Load().GetValueOrDefault(groupKey.Trim());
    }

    /// <summary>Saves the token (trimmed), or forgets it when blank. A write that fails throws and leaves the old file.</summary>
    public void Set(string groupKey, string? token)
    {
        lock (_gate)
        {
            var tokens = Load();
            var clean = token?.Trim() ?? "";
            if (clean.Length == 0) tokens.Remove(groupKey.Trim());
            else tokens[groupKey.Trim()] = clean;
            Save(tokens);
        }
        Changed?.Invoke(groupKey);
    }

    private Dictionary<string, string> Load()
    {
        if (_tokens is not null) return _tokens;
        try
        {
            if (path is not null && File.Exists(path) && JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) is { } saved)
                return _tokens = new(saved, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        return _tokens = new(StringComparer.OrdinalIgnoreCase);
    }

    private void Save(Dictionary<string, string> tokens)
    {
        if (path is null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(tokens));
        // Owner-only before it takes the real name, so the token is never readable by others even briefly.
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(temp, path, overwrite: true);
    }
}
