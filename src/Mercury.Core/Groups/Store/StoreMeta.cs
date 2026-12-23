using System.Globalization;
using System.Text.Json.Nodes;

namespace Mercury.Core.Groups.Store;

/// <summary>Which Mercury wrote something: a lasting id (a guid kept in <c>layout.json</c>) and a name for people.</summary>
public sealed record InstanceIdentity(string Id, string Name)
{
    /// <summary>The name an instance goes by: <c>Mercury on &lt;machine&gt;</c>.</summary>
    public static string NameFor(string machine) => $"Mercury on {machine}";

    /// <summary>This Mercury's identity from the layout, making and saving the id the first time (it never changes after).</summary>
    public static InstanceIdentity Ensure(Shell.ShellLayoutStore layout, string machine)
    {
        if (string.IsNullOrWhiteSpace(layout.Layout.InstanceId))
            layout.Update(l => l with { InstanceId = Guid.NewGuid().ToString("D") });
        var name = string.IsNullOrWhiteSpace(layout.Layout.InstanceName) ? NameFor(machine) : layout.Layout.InstanceName;
        return new InstanceIdentity(layout.Layout.InstanceId, name);
    }
}

/// <summary>
/// A group's <c>meta.json</c>: its id, the revision (bumped by every write through the home), who wrote it last and when,
/// the home <c>group.md</c>'s stamp right after that write, and per member the hash of the board section Mercury last put on
/// that member's machine (how a bot's own edit on its mirror is told apart from a stale copy). <see cref="HomeSinceRev"/> is
/// the revision at which the home last moved; <see cref="ImportedFrom"/> the imported group file's key, when imported.
/// </summary>
public sealed record GroupMeta(string Id, int Rev, string InstanceId, string InstanceName, DateTimeOffset? UpdatedAt, string? GroupStamp,
    IReadOnlyDictionary<string, string> Boards, int HomeSinceRev = 0, string? ImportedFrom = null, bool ReadOnlyCopy = false)
{
    public JsonObject ToJson()
    {
        var boards = new JsonObject();
        foreach (var (k, v) in Boards.OrderBy(p => p.Key, StringComparer.Ordinal)) boards[k] = v;
        var o = new JsonObject
        {
            ["id"] = Id,
            ["rev"] = Rev,
            ["updated_by"] = new JsonObject { ["instance_id"] = InstanceId, ["instance_name"] = InstanceName },
            ["updated_at"] = UpdatedAt?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            ["stamp_of_group_md"] = GroupStamp,
            ["boards"] = boards,
            ["home_since_rev"] = HomeSinceRev,
        };
        if (ImportedFrom is not null) o["imported_from"] = ImportedFrom;
        // A machine with no member holds the group only so its agents know it exists: written there only, never by the home.
        if (ReadOnlyCopy)
        {
            o["mirror"] = "read-only";
            o["note"] = "A read-only copy Mercury keeps so agents on this machine know the group exists. Changes made here are overwritten; change the group in Mercury.";
        }
        return o;
    }

    public string ToText() => ToJson().ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) + "\n";

    /// <summary>The meta in a file's text, or null when it isn't one (a broken meta is treated as rev 0 by the store).</summary>
    public static GroupMeta? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            if (JsonNode.Parse(text) is not JsonObject o || o["id"]?.ToString() is not { Length: > 0 } id) return null;
            var by = o["updated_by"] as JsonObject;
            var boards = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (k, v) in o["boards"] as JsonObject ?? []) if (v?.ToString() is { } s) boards[k] = s;
            DateTimeOffset? at = DateTimeOffset.TryParse(o["updated_at"]?.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;
            return new GroupMeta(id, Int(o["rev"]), by?["instance_id"]?.ToString() ?? "", by?["instance_name"]?.ToString() ?? "", at,
                o["stamp_of_group_md"]?.ToString(), boards, Int(o["home_since_rev"]), o["imported_from"]?.ToString(), o["mirror"]?.ToString() == "read-only");
        }
        catch (System.Text.Json.JsonException) { return null; }
    }

    private static int Int(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : n is JsonValue d && d.TryGetValue<double>(out var x) ? (int)x : 0;
}

/// <summary>Short wording the store's views share.</summary>
public static class StoreText
{
    /// <summary>"just now", "3 min ago", "2 h ago", "4 days ago".</summary>
    public static string Ago(DateTimeOffset? at, DateTimeOffset now)
    {
        if (at is not { } t) return "";
        var d = now - t;
        if (d < TimeSpan.FromMinutes(1)) return "just now";
        if (d < TimeSpan.FromHours(1)) return $"{(int)d.TotalMinutes} min ago";
        if (d < TimeSpan.FromDays(1)) return $"{(int)d.TotalHours} h ago";
        var days = (int)d.TotalDays;
        return days == 1 ? "1 day ago" : $"{days} days ago";
    }
}
