using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Mercury.Core.Agents;

/// <summary>An agent (a Hermes profile) as one machine's <c>GET /api/profiles</c> lists it.</summary>
public sealed record AgentRow(
    string Name, string Path, bool IsDefault, string? Model, string? Provider, int SkillCount,
    string? DisplayName, string? BotTitle, string? Description, string? Color)
{
    /// <summary>The agent's name in the app: its bot title, else its display name, else its id ("Hermes" for the default).</summary>
    public string Label => First(BotTitle, DisplayName) ?? (IsDefault ? "Hermes" : Name);

    private static string? First(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
}

/// <summary>A profile the gateway started deleting but couldn't finish; the directory says so.</summary>
public sealed record UnfinishedDelete(string Name, string Message);

public sealed record AgentDirectory(IReadOnlyList<AgentRow> Agents, IReadOnlyList<UnfinishedDelete> UnfinishedDeletes);

public sealed record SkillRow(string Name, string Description, string Category, bool Enabled, bool Locked, string Provenance);

/// <summary>A toolset ("Actions" in the reference client): a named group of tools the agent may use.</summary>
public sealed record ToolsetRow(string Name, string Label, string Description, bool Enabled, bool Available, bool Configured, IReadOnlyList<string> Tools);

/// <summary>A routine (cron job) the agent runs on its own.</summary>
public sealed record RoutineRow(string Id, string Name, string Schedule, bool Enabled, string State, string? LastStatus, string? LastError,
    DateTimeOffset? NextRunAt, DateTimeOffset? LastRunAt, string Prompt)
{
    public bool Paused => State == "paused" || !Enabled;
    public bool Failing => LastStatus == "error" || State == "error";
}

/// <summary>A chat app (messaging platform) the agent can be reached on.</summary>
public sealed record ChatAppRow(string Id, string Name, string Description, bool Enabled, bool Configured, string State, string? Error);

public sealed record PluginRow(string Key, string Name, string Description, string Status, string Source, string? Version)
{
    public bool Enabled => Status == "enabled";
}

public sealed record ModelProvider(string Slug, string Name, bool IsCurrent, IReadOnlyList<string> Models);

/// <summary>What a model change answered: done, or a warning the person must accept before it is resent.</summary>
public sealed record ModelChange(bool Ok, bool ConfirmRequired, string? ConfirmMessage);

/// <summary>What the agent page shows from its config: the few fields its rows name.</summary>
public sealed record AgentSettings(string? Model, string? Personality, string? Voice, string ApprovalMode, bool MemoryEnabled, bool UserProfileEnabled,
    string? Workspace, IReadOnlyList<string> Personalities, IReadOnlyList<string> Voices);

/// <summary>Agent names, as the gateway enforces them (<c>hermes_cli/profiles.py</c>) and the reference dialog shapes them.</summary>
public static partial class AgentNames
{
    public const string Hint = "Lowercase letters, digits, hyphens, and underscores. Must start with a letter or digit.";

    private static readonly HashSet<string> Reserved = new(StringComparer.Ordinal) { "hermes", "default", "test", "tmp", "root", "sudo" };

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,63}$")]
    private static partial Regex Valid();

    [GeneratedRegex("[^a-z0-9_-]+")]
    private static partial Regex NotAllowed();

    /// <summary>Typed text made a name: lower case, other characters to dashes, no leading dash or underscore.</summary>
    public static string Slug(string typed) => NotAllowed().Replace(typed.ToLowerInvariant(), "-").TrimStart('-', '_');

    /// <summary>Null when <paramref name="name"/> may be created, else why not, in the reference client's words.</summary>
    public static string? Problem(string name) =>
        name.Length == 0 ? "Name is required."
        : !Valid().IsMatch(name) ? $"Invalid name. {Hint}"
        : Reserved.Contains(name) ? $"“{name}” is reserved by Hermes. Pick another name."
        : null;
}

/// <summary>Parses the agent routes' answers; tolerant of missing fields, never of the wrong shape silently.</summary>
public static class AgentParse
{
    public static AgentDirectory Directory(JsonNode? body)
    {
        var agents = new List<AgentRow>();
        foreach (var node in body?["profiles"] as JsonArray ?? [])
        {
            if (node is not JsonObject p || Str(p, "name") is not { Length: > 0 } name) continue;
            var bot = p["ui_meta"]?["hermes-bots"] as JsonObject;
            agents.Add(new AgentRow(name, Str(p, "path") ?? "", Bool(p, "is_default"), Str(p, "model"), Str(p, "provider"),
                JsonNumber.Int(p["skill_count"]) ?? 0, Str(p, "display_name"), Str(p, "bot_title") ?? Str(bot, "title"),
                Str(p, "description"), Str(bot, "color")));
        }
        var unfinished = (body?["unfinished_deletes"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(d => new UnfinishedDelete(Str(d, "name") ?? "", Str(d, "message") ?? "")).ToList();
        // The default agent first, then by label, as the reference roster.
        return new AgentDirectory([.. agents.OrderByDescending(a => a.IsDefault).ThenBy(a => a.Label, StringComparer.CurrentCultureIgnoreCase)], unfinished);
    }

    public static IReadOnlyList<SkillRow> Skills(JsonNode? body) =>
        [.. (body as JsonArray ?? []).OfType<JsonObject>().Where(s => Str(s, "name") is { Length: > 0 })
            .Select(s => new SkillRow(Str(s, "name")!, Str(s, "description") ?? "", Str(s, "category") ?? "", Bool(s, "enabled"), Bool(s, "locked"), Str(s, "provenance") ?? ""))
            .OrderBy(s => s.Category, StringComparer.OrdinalIgnoreCase).ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)];

    public static IReadOnlyList<ToolsetRow> Toolsets(JsonNode? body) =>
        [.. (body as JsonArray ?? []).OfType<JsonObject>().Where(t => Str(t, "name") is { Length: > 0 })
            .Select(t => new ToolsetRow(Str(t, "name")!, Str(t, "label") ?? Str(t, "name")!, Str(t, "description") ?? "", Bool(t, "enabled"),
                t["available"] is null || Bool(t, "available"), t["configured"] is null || Bool(t, "configured"),
                [.. (t["tools"] as JsonArray ?? []).Select(x => x?.ToString() ?? "").Where(x => x.Length > 0)]))];

    public static IReadOnlyList<RoutineRow> Routines(JsonNode? body)
    {
        var rows = body as JsonArray ?? body?["jobs"] as JsonArray ?? [];
        return [.. rows.OfType<JsonObject>().Where(j => Str(j, "id") is { Length: > 0 })
            .Select(j => new RoutineRow(Str(j, "id")!, Str(j, "name") ?? Str(j, "id")!,
                Str(j, "schedule_display") ?? Str(j, "schedule") ?? j["schedule"]?["display"]?.ToString() ?? "",
                j["enabled"] is null || Bool(j, "enabled"), Str(j, "state") ?? "scheduled", Str(j, "last_status"), Str(j, "last_error"),
                Time(j["next_run_at"]), Time(j["last_run_at"]), Str(j, "prompt") ?? ""))];
    }

    public static IReadOnlyList<ChatAppRow> ChatApps(JsonNode? body) =>
        [.. (body?["platforms"] as JsonArray ?? []).OfType<JsonObject>().Where(p => Str(p, "id") is { Length: > 0 })
            .Select(p => new ChatAppRow(Str(p, "id")!, Str(p, "name") ?? Str(p, "id")!, Str(p, "description") ?? "", Bool(p, "enabled"), Bool(p, "configured"),
                Str(p, "state") ?? "", Str(p, "error_message")))];

    public static IReadOnlyList<PluginRow> Plugins(JsonNode? body) =>
        [.. (body?["plugins"] as JsonArray ?? []).OfType<JsonObject>().Where(p => (Str(p, "key") ?? Str(p, "name")) is { Length: > 0 })
            .Select(p => new PluginRow(Str(p, "key") ?? Str(p, "name")!, Str(p, "name") ?? Str(p, "key")!, Str(p, "description") ?? "", Str(p, "status") ?? "",
                Str(p, "source") ?? "", Str(p, "version")))
            .OrderByDescending(p => p.Enabled).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)];

    public static IReadOnlyList<ModelProvider> ModelOptions(JsonNode? body) =>
        [.. (body?["providers"] as JsonArray ?? []).OfType<JsonObject>().Where(p => Str(p, "slug") is { Length: > 0 })
            .Select(p => new ModelProvider(Str(p, "slug")!, Str(p, "name") ?? Str(p, "slug")!, Bool(p, "is_current"),
                [.. (p["models"] as JsonArray ?? []).Select(m => m?.ToString() ?? "").Where(m => m.Length > 0)]))];

    /// <summary>The page's fields from a config record (<c>GET /api/config</c>). The record holds secrets: read the named
    /// fields only, never log or show the record.</summary>
    public static AgentSettings Settings(JsonNode? config)
    {
        var model = config?["model"] switch
        {
            JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>(),
            JsonObject o => Str(o, "default") ?? Str(o, "model"),
            _ => null,
        };
        var workspace = Str(config?["terminal"] as JsonObject, "cwd");
        var personalities = (config?["agent"]?["personalities"] as JsonObject)?.Select(kv => kv.Key).Order(StringComparer.OrdinalIgnoreCase).ToList() ?? [];
        // Each configured voice provider has its own block under tts (edge, openai, …); "streaming" is a setting, not one.
        var voices = (config?["tts"] as JsonObject)?.Where(kv => kv.Value is JsonObject && kv.Key != "streaming").Select(kv => kv.Key).ToList() ?? [];
        return new AgentSettings(Blank(model), Blank(Str(config?["display"] as JsonObject, "personality")), Blank(Str(config?["tts"] as JsonObject, "provider")),
            Str(config?["approvals"] as JsonObject, "mode") ?? "smart",
            config?["memory"]?["memory_enabled"] is not JsonValue m || m.GetValueKind() != JsonValueKind.False,
            config?["memory"]?["user_profile_enabled"] is not JsonValue u || u.GetValueKind() != JsonValueKind.False,
            workspace is null or "." ? null : workspace, personalities, voices);
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    private static DateTimeOffset? Time(JsonNode? n) =>
        n is JsonValue v && v.GetValueKind() == JsonValueKind.String && DateTimeOffset.TryParse(v.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t)
            ? t : JsonNumber.Unix(n);

    internal static string? Str(JsonObject? o, string key) =>
        o?[key] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    private static bool Bool(JsonObject o, string key) => o[key] is JsonValue v && v.GetValueKind() == JsonValueKind.True;
}
