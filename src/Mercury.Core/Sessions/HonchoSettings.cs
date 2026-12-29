using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mercury.Core.Groups.Store;

namespace Mercury.Core.Sessions;

/// <summary>
/// An agent whose Honcho memory settings are saved under a name that isn't its own any more (a profile was renamed): the
/// <c>hosts</c> block of <see cref="Path"/> is called <see cref="OldKey"/>, the Honcho plugin looks for <see cref="NewKey"/>.
/// <see cref="Hash"/> pins the file text it was read from, so a fix never overwrites a file that changed since.
/// <see cref="Fixed"/> is the state after the block was moved: only the gateway restart is left.
/// </summary>
public sealed record HonchoMismatch(string Profile, string OldKey, string NewKey, string Path, string Hash, bool Fixed = false)
{
    /// <summary>What the person's dismissal is kept under; changes when the problem does (moved, or another name).</summary>
    public string DismissKey(string hostId) => $"{(Fixed ? "memory-fixed" : "memory")}:{hostId}:{Profile}:{OldKey}:{NewKey}";
}

/// <summary>How a <see cref="HonchoSettings.FixAsync"/> ended.</summary>
public enum HonchoFixResult { Fixed, Changed, Refused }

/// <summary>The end of a fix: what happened, in plain words.</summary>
public sealed record HonchoFixOutcome(HonchoFixResult Result, string Message);

/// <summary>
/// The Honcho plugin's host-key rules (<c>plugins/honcho/client.py</c>), mirrored. A profile's memory settings live in the
/// <c>hosts</c> object of <c>honcho.json</c> under <c>hermes</c> (the default profile) or <c>hermes_&lt;profile&gt;</c>; a
/// legacy <c>hermes.&lt;profile&gt;</c> also counts as present. A renamed profile leaves its block under the old key, the plugin
/// finds nothing and falls back to defaults. Pure logic; <see cref="HonchoSettings"/> reads and writes the file.
/// </summary>
public static class HonchoHosts
{
    public const string FileName = "honcho.json";

    /// <summary>The block key of a profile: <c>hermes</c> for default/custom/empty, else <c>hermes_&lt;sanitized&gt;</c> (letters, digits, <c>_</c>, <c>-</c> kept, others become <c>_</c>, edge <c>_</c> trimmed).</summary>
    public static string KeyFor(string? profile)
    {
        var name = (profile ?? "").Trim();
        if (name.Length == 0 || name is "default" or "custom") return "hermes";
        var clean = new string([.. name.Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '_')]).Trim('_');
        return "hermes_" + (clean.Length == 0 ? "profile" : clean);
    }

    /// <summary>The key including the top-level <c>defaultHost</c> override, which applies to the default profile only.</summary>
    public static string KeyFor(string? profile, JsonObject root)
    {
        var key = KeyFor(profile);
        return key == "hermes" && root["defaultHost"] is JsonValue v && v.TryGetValue<string>(out var host) && host.Trim() is { Length: > 0 } t ? t : key;
    }

    /// <summary>The legacy dot form of a profile's key (<c>hermes.coder</c>), or null for the default profile.</summary>
    public static string? DotKeyFor(string profile) => KeyFor(profile) == "hermes" ? null : "hermes." + profile.Trim();

    /// <summary>
    /// The block to move for <paramref name="profile"/>, or null when there is nothing to do or no obvious candidate. A mismatch is
    /// the profile's key (and dot form) missing from <c>hosts</c> while exactly one block belongs to no current profile
    /// (an orphan). After a rename, <paramref name="renamedFrom"/>'s own block is the candidate if it is there. The default
    /// profile is never offered a move.
    /// </summary>
    public static (string OldKey, string NewKey)? Find(JsonObject root, string profile, IEnumerable<string> profiles, string? renamedFrom = null)
    {
        var expected = KeyFor(profile, root);
        if (KeyFor(profile) == "hermes") return null;
        if (root["hosts"] is not JsonObject hosts) return null;
        var keys = hosts.Select(h => h.Key).ToList();
        if (keys.Contains(expected) || (DotKeyFor(profile) is { } dot && keys.Contains(dot))) return null;

        if (!string.IsNullOrWhiteSpace(renamedFrom))
        {
            var from = renamedFrom.Trim();
            var old = new[] { KeyFor(from), DotKeyFor(from) }.OfType<string>().FirstOrDefault(k => k != "hermes" && keys.Contains(k));
            if (old is not null) return (old, expected);
        }

        var taken = new HashSet<string>(StringComparer.Ordinal) { "hermes" };
        foreach (var p in profiles.Append(profile))
        {
            taken.Add(KeyFor(p, root));
            if (DotKeyFor(p) is { } d) taken.Add(d);
        }
        var orphans = keys.Where(k => IsProfileKey(k) && !taken.Contains(k)).ToList();
        return orphans.Count == 1 ? (orphans[0], expected) : null;
    }

    private static bool IsProfileKey(string key) =>
        (key.StartsWith("hermes_", StringComparison.Ordinal) && key.Length > "hermes_".Length)
        || (key.StartsWith("hermes.", StringComparison.Ordinal) && key.Length > "hermes.".Length);

    /// <summary>The file with only <paramref name="oldKey"/> renamed to <paramref name="newKey"/> in <c>hosts</c>: same position, every other key and value kept, indented.</summary>
    public static string Rename(JsonObject root, string oldKey, string newKey)
    {
        var result = new JsonObject();
        foreach (var (key, value) in root)
        {
            if (key == "hosts" && value is JsonObject hosts)
            {
                var renamed = new JsonObject();
                foreach (var (hostKey, hostValue) in hosts) renamed.Add(hostKey == oldKey ? newKey : hostKey, hostValue?.DeepClone());
                result.Add(key, renamed);
            }
            else result.Add(key, value?.DeepClone());
        }
        return result.ToJsonString(Options) + "\n";
    }

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string HashOf(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>Parses the file; null when it isn't a JSON object (left alone, never offered).</summary>
    public static JsonObject? Parse(string? text)
    {
        if (text is null) return null;
        try { return JsonNode.Parse(text) as JsonObject; }
        catch (JsonException) { return null; }
    }
}

/// <summary>
/// Looks for, and moves, an agent's Honcho settings block on one machine. The file is the profile's own <c>honcho.json</c> when it
/// has one, else the default profile's (blocks accumulate there). Reads only, until <see cref="FixAsync"/>.
/// </summary>
public sealed class HonchoSettings(IMachineFiles files)
{
    /// <summary>The agent's mismatch, or null (nothing wrong, no file, no obvious candidate). A refused read throws <see cref="MachineFilesException"/>.</summary>
    public async Task<HonchoMismatch?> CheckAsync(AgentHome agent, IReadOnlyList<AgentHome> all, string? renamedFrom = null, CancellationToken ct = default)
    {
        if (HonchoHosts.KeyFor(agent.Profile) == "hermes") return null;
        var (path, text) = await ReadFileAsync(agent, all, ct).ConfigureAwait(false);
        if (text is null || HonchoHosts.Parse(text) is not { } root) return null;
        if (HonchoHosts.Find(root, agent.Profile, all.Select(a => a.Profile), renamedFrom) is not { } found) return null;
        return new HonchoMismatch(agent.Profile, found.OldKey, found.NewKey, path, HonchoHosts.HashOf(text));
    }

    /// <summary>Moves the block to the agent's name. The file is read again first: if it changed since the check, or the new name has
    /// appeared, nothing is written.</summary>
    public async Task<HonchoFixOutcome> FixAsync(HonchoMismatch mismatch, CancellationToken ct = default)
    {
        string? text;
        try { text = await files.ReadTextAsync(mismatch.Path, ct).ConfigureAwait(false); }
        catch (MachineFilesException e) { return new(HonchoFixResult.Refused, $"Couldn't read the memory settings: {e.Message}."); }
        var root = HonchoHosts.Parse(text);
        if (text is null || root is null || HonchoHosts.HashOf(text) != mismatch.Hash || root["hosts"] is not JsonObject hosts
            || !hosts.ContainsKey(mismatch.OldKey) || hosts.ContainsKey(mismatch.NewKey))
            return new(HonchoFixResult.Changed, "The memory settings changed in the meantime. Nothing was changed; check again.");
        try { await files.WriteTextAsync(mismatch.Path, HonchoHosts.Rename(root, mismatch.OldKey, mismatch.NewKey), ct).ConfigureAwait(false); }
        catch (MachineFilesException) { return new(HonchoFixResult.Refused, "Hermes refused to change honcho.json."); }
        return new(HonchoFixResult.Fixed, $"Memory settings moved to \"{mismatch.NewKey}\".");
    }

    private async Task<(string Path, string? Text)> ReadFileAsync(AgentHome agent, IReadOnlyList<AgentHome> all, CancellationToken ct)
    {
        var own = StorePaths.Join(agent.Home, HonchoHosts.FileName);
        var text = await files.ReadTextAsync(own, ct).ConfigureAwait(false);
        if (text is not null) return (own, text);
        var home = all.FirstOrDefault(a => a.Profile == "default")?.Home;
        if (home is null)
            try { home = await files.HomeAsync(ct).ConfigureAwait(false); }
            catch (MachineFilesException) { return (own, null); }
        var shared = StorePaths.Join(home, HonchoHosts.FileName);
        return shared == own ? (own, null) : (shared, await files.ReadTextAsync(shared, ct).ConfigureAwait(false));
    }
}
