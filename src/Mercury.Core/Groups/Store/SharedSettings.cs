using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Mercury.Core.Groups.Store;

/// <summary>The shared Collab settings (<c>&lt;home&gt;/mercury/settings.json</c>): a revision, who wrote it, and the defaults.</summary>
public sealed record SharedSettingsDoc(int Rev, CollabDefaults Collab, string UpdatedBy, DateTimeOffset? UpdatedAt);

/// <summary>Where a settings read found its copy.</summary>
public sealed record SharedSettingsRead(SharedSettingsDoc? Best, string? Machine, IReadOnlyList<string> StoreMachines);

/// <summary>
/// Collab settings shared by every Mercury that reaches the same machines. A copy sits on each machine that holds a group
/// store; the highest revision wins (a tie goes to the later write). A save is refused when any copy moved past the revision
/// this Mercury last read (another instance saved meanwhile), and otherwise writes revision + 1 to every online store machine.
/// Machines without a store are never written: the store comes into being with its first group.
/// </summary>
public static class SharedSettings
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    public static string ToText(SharedSettingsDoc doc) => new JsonObject
    {
        ["rev"] = doc.Rev,
        ["updated_by"] = doc.UpdatedBy,
        ["updated_at"] = doc.UpdatedAt?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
        ["collab"] = Collab(doc.Collab),
    }.ToJsonString(Json) + "\n";

    // The defaults' own settings only: the derived read-only properties (Template, LeaderIfFirst, Peers) stay out.
    private static JsonNode? Collab(CollabDefaults collab)
    {
        var node = JsonSerializer.SerializeToNode(collab, Json) as JsonObject;
        foreach (var derived in new[] { nameof(CollabDefaults.Template), nameof(CollabDefaults.LeaderIfFirst), nameof(CollabDefaults.Peers) }) node?.Remove(derived);
        return node;
    }

    public static SharedSettingsDoc? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            if (JsonNode.Parse(text) is not JsonObject o || o["collab"] is not JsonObject c) return null;
            var collab = c.Deserialize<CollabDefaults>(Json) ?? new CollabDefaults();
            var rev = o["rev"] is JsonValue v && v.TryGetValue<int>(out var r) ? r : 0;
            DateTimeOffset? at = DateTimeOffset.TryParse(o["updated_at"]?.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;
            return new SharedSettingsDoc(rev, collab, o["updated_by"]?.ToString() ?? "", at);
        }
        catch (JsonException) { return null; }
    }

    /// <summary>Reads every online machine's copy; machines that hold a store (its <c>mercury</c> folder) are listed.</summary>
    public static async Task<SharedSettingsRead> LoadAsync(IReadOnlyList<StoreMachine> machines, CancellationToken ct = default)
    {
        SharedSettingsDoc? best = null;
        string? where = null;
        var stores = new List<string>();
        foreach (var m in machines.Where(m => m.Online))
        {
            try
            {
                var home = await m.Files.HomeAsync(ct).ConfigureAwait(false);
                if (await m.Files.ListAsync(StorePaths.Root(home), ct).ConfigureAwait(false) is null) continue;
                stores.Add(m.Id);
                if (Parse(await m.Files.ReadTextAsync(StorePaths.Settings(home), ct).ConfigureAwait(false)) is not { } doc) continue;
                if (best is null || doc.Rev > best.Rev || (doc.Rev == best.Rev && (doc.UpdatedAt ?? default) > (best.UpdatedAt ?? default)))
                    (best, where) = (doc, m.Label);
            }
            catch (MachineFilesException) { }
        }
        return new SharedSettingsRead(best, where, stores);
    }

    /// <summary>Saves the defaults as revision (highest seen + 1). Returns why not, or null. <paramref name="expectedRev"/> is the
    /// revision this Mercury last read; a newer copy anywhere refuses the save.</summary>
    public static async Task<string?> SaveAsync(IReadOnlyList<StoreMachine> machines, CollabDefaults collab, int expectedRev, InstanceIdentity me, DateTimeOffset now, CancellationToken ct = default)
    {
        var read = await LoadAsync(machines, ct).ConfigureAwait(false);
        if (read.StoreMachines.Count == 0) return "No machine holds a group store yet.";
        if (read.Best is { } best && best.Rev > expectedRev)
            return $"Changed by {best.UpdatedBy} {StoreText.Ago(best.UpdatedAt, now)}: reload.";
        var doc = new SharedSettingsDoc(Math.Max(expectedRev, read.Best?.Rev ?? 0) + 1, collab, me.Name, now);
        var failed = new List<string>();
        foreach (var m in machines.Where(m => read.StoreMachines.Contains(m.Id)))
        {
            try { await m.Files.WriteTextAsync(StorePaths.Settings(await m.Files.HomeAsync(ct).ConfigureAwait(false)), ToText(doc), ct).ConfigureAwait(false); }
            catch (MachineFilesException e) { failed.Add($"{m.Label}: {e.Message}"); }
        }
        return failed.Count == 0 ? null : $"Not saved on {string.Join("; ", failed)}";
    }
}
