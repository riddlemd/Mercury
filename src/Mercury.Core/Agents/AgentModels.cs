using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Mercury.Core.Settings;

namespace Mercury.Core.Agents;

/// <summary>An agent (a Hermes profile) as one machine's <c>GET /api/profiles</c> lists it.</summary>
public sealed record AgentRow(
    string Name, string Path, bool IsDefault, string? Model, string? Provider, int SkillCount,
    string? DisplayName, string? BotTitle, string? Description, string? Color, string? Glyph = null, string? Project = null)
{
    /// <summary>The agent's name in the app: its bot title, else its display name, else its id ("Hermes" for the default).</summary>
    public string Label => First(BotTitle, DisplayName) ?? (IsDefault ? "Hermes" : Name);

    private static string? First(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
}

/// <summary>A profile the gateway started deleting but couldn't finish; the directory says so.</summary>
public sealed record UnfinishedDelete(string Name, string Message);

public sealed record AgentDirectory(IReadOnlyList<AgentRow> Agents, IReadOnlyList<UnfinishedDelete> UnfinishedDeletes);

public sealed record SkillRow(string Name, string Description, string Category, bool Enabled, bool Locked, string Provenance, string? Path = null, string? HubName = null, int Usage = 0,
    string? Revoked = null)
{
    /// <summary>Delisted as malicious: Hermes keeps it off and refuses to turn it on (409); <see cref="Revoked"/> says why.</summary>
    public bool IsRevoked => Revoked is { Length: > 0 };
}

/// <summary>A toolset ("Actions" in the reference client): a named group of tools the agent may use.</summary>
public sealed record ToolsetRow(string Name, string Label, string Description, bool Enabled, bool Available, bool Configured, IReadOnlyList<string> Tools);

/// <summary>A routine (cron job) the agent runs on its own.</summary>
public sealed record RoutineRow(string Id, string Name, string Schedule, bool Enabled, string State, string? LastStatus, string? LastError,
    DateTimeOffset? NextRunAt, DateTimeOffset? LastRunAt, string Prompt,
    bool NoAgent = false, string? Script = null, string Deliver = "local", string? ScheduleText = null, bool Running = false)
{
    public bool Paused => State == "paused" || !Enabled;
    public bool Failing => LastStatus == "error" || State == "error";
}

/// <summary>Where a job's output can go (<c>GET /api/cron/delivery-targets</c>); <c>local</c> only saves it.</summary>
public sealed record DeliveryTarget(string Id, string Name, bool HomeTargetSet);

/// <summary>A chat app (messaging platform) the agent can be reached on, with the fields its setup asks for.</summary>
public sealed record ChatAppRow(string Id, string Name, string Description, bool Enabled, bool Configured, string State, string? Error,
    IReadOnlyList<AppField> Fields);

/// <summary>One key a chat app's setup asks for: its prompt, whether it is required, saved, and a secret (masked).</summary>
public sealed record AppField(string Key, string Prompt, string Description, bool Required, bool IsSet, bool IsPassword, string? Redacted);

/// <summary>A chat in the agent's archive (<c>GET /api/sessions?archived=only</c>).</summary>
public sealed record ArchivedChat(string Id, string Title, DateTimeOffset? LastActive, int Messages);

/// <summary>One key of the agent's <c>.env</c> as <c>GET /api/env</c> lists it: never the value, only whether it is set
/// and its last characters.</summary>
public sealed record EnvKey(string Key, string Description, string? Url, string Category, bool IsPassword, bool IsSet, string? Redacted,
    string Provider, string ProviderLabel, bool Advanced, bool ChannelManaged);

/// <summary>An OAuth-capable model provider (<c>GET /api/providers/oauth</c>) and whether this agent is signed in.</summary>
public sealed record OAuthProvider(string Id, string Name, string Flow, bool LoggedIn, string? Source, bool Disconnectable, string? DisconnectHint);

/// <summary>A started sign-in: the page to open (or the code to type there), and how often to ask how it went.</summary>
public sealed record OAuthStart(string SessionId, string Flow, string? Url, string? UserCode, int PollSeconds, int ExpiresSeconds);

/// <summary>A sign-in's progress: <c>pending</c> until <c>approved</c>, or why it ended (and, for a CLI-run sign-in,
/// the page it printed once it did).</summary>
public sealed record OAuthPoll(string Status, string? Error, string? Url);

/// <summary>A configured MCP server (a connected app).</summary>
public sealed record McpServer(string Name, bool Enabled, string Transport, string? Url, string? Command, string? Description, bool FromPlugin);

/// <summary>One way to run a toolset (a provider row of its setup): its keys, whether it is the one in use, its readiness.</summary>
public sealed record ToolProviderSetup(string Name, string Tag, bool Active, string Status, IReadOnlyList<KeyField> Keys);

public sealed record KeyField(string Key, string Prompt, string? Url, bool IsSet);

/// <summary>A source of saved logins: the agent's own vault, or a password manager that may need unlocking.</summary>
public sealed record VaultSource(string Name, string DisplayName, bool Enabled, bool NeedsUnlock, bool Unlocked, bool Installed);

/// <summary>A saved login's metadata (never its secret).</summary>
public sealed record VaultItem(string Id, string Kind, string Label, string? Origin, string? Identifier, string Backend);

/// <summary>An auxiliary task's model route: Auto (follows the main model) or a pinned provider and model.</summary>
public sealed record AuxRoute(string Provider, string Model)
{
    public bool IsAuto => Provider is "" or "auto" or "main" || Model.Length == 0;

    public string Text => IsAuto ? "Auto" : $"{Model} · {Provider}";
}

public sealed record PluginRow(string Key, string Name, string Description, string Status, string Source, string? Version)
{
    public bool Enabled => Status == "enabled";
}

/// <summary>A provider of the model catalog; <paramref name="ApiUrl"/> is the endpoint an auxiliary route on it carries.</summary>
public sealed record ModelProvider(string Slug, string Name, bool IsCurrent, IReadOnlyList<string> Models, string? ApiUrl = null);

/// <summary>What a model change answered: done, or a warning the person must accept before it is resent.</summary>
public sealed record ModelChange(bool Ok, bool ConfirmRequired, string? ConfirmMessage);

/// <summary>What the agent page shows from its config: the few fields its rows name.</summary>
public sealed record AgentSettings(string? Model, string? Personality, string? Voice, string ApprovalMode, bool MemoryEnabled, bool UserProfileEnabled,
    string? Workspace, IReadOnlyList<string> Personalities, IReadOnlyList<string> Voices, bool UseRealProfile = false);

/// <summary>Both views of one config read: the agent page's own fields and the Hermes settings rows.</summary>
public sealed record AgentConfig(AgentSettings Agent, Settings.HermesSettings Hermes);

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
                Str(p, "description"), Str(bot, "color"), AgentAppearance.Read(bot), Str(bot, "project")));
        }
        var unfinished = (body?["unfinished_deletes"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(d => new UnfinishedDelete(Str(d, "name") ?? "", Str(d, "message") ?? "")).ToList();
        // The default agent first, then by label, as the reference roster.
        return new AgentDirectory([.. agents.OrderByDescending(a => a.IsDefault).ThenBy(a => a.Label, StringComparer.CurrentCultureIgnoreCase)], unfinished);
    }

    public static IReadOnlyList<SkillRow> Skills(JsonNode? body) =>
        [.. (body as JsonArray ?? []).OfType<JsonObject>().Where(s => Str(s, "name") is { Length: > 0 })
            .Select(s => new SkillRow(Str(s, "name")!, Str(s, "description") ?? "", Str(s, "category") ?? "", Bool(s, "enabled"), Bool(s, "locked"), Str(s, "provenance") ?? "",
                Str(s, "path"), Str(s, "hub_name"), s["usage"] is JsonValue u && u.TryGetValue<int>(out var n) ? n : 0, Str(s, "revoked")))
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
                IntervalText(j) ?? Str(j, "schedule_display") ?? Str(j, "schedule") ?? j["schedule"]?["display"]?.ToString() ?? "",
                j["enabled"] is null || Bool(j, "enabled"), Str(j, "state") ?? "scheduled", Str(j, "last_status"), Str(j, "last_error"),
                Time(j["next_run_at"]), Time(j["last_run_at"]), Str(j, "prompt") ?? "",
                Bool(j, "no_agent"), Str(j, "script"), Str(j, "deliver") is { Length: > 0 } d ? d : "local", ScheduleText(j), RunInFlight(j)))];
    }

    // A run is in flight while its latest execution is claimed or running, or the list names a live one (a scheduler-fired run a
    // refused Run-now row hides from latest_execution). Hermes before the executions ledger sends neither: never running.
    private static bool RunInFlight(JsonObject j) =>
        Str(j["latest_execution"] as JsonObject, "status") is "claimed" or "running" || j["live_execution"] is JsonObject;

    // What the schedule box shows when editing: the string Hermes's own parser takes back (a cron expression, "every Nm",
    // a timestamp), not the display wording ("once at …") it can't parse.
    private static string? ScheduleText(JsonObject j)
    {
        if (j["schedule"] is not JsonObject s) return Str(j, "schedule");
        return Str(s, "kind") switch
        {
            "cron" when Str(s, "expr") is { Length: > 0 } expr => expr,
            "interval" when IntervalText(j) is { } every => every,
            "once" when Str(s, "run_at") is { Length: > 0 } at => at,
            _ => Str(s, "display"),
        };
    }

    // Hermes keeps intervals in minutes and words them that way ("every 1440m"); minutes are its smallest unit, so the
    // largest whole unit reads best and still parses back to the same interval.
    private static string? IntervalText(JsonObject j)
    {
        if (j["schedule"] is not JsonObject s || Str(s, "kind") != "interval" || JsonNumber.Long(s["minutes"]) is not { } mins || mins <= 0) return null;
        return mins % 1440 == 0 ? $"every {mins / 1440}d" : mins % 60 == 0 ? $"every {mins / 60}h" : $"every {mins}m";
    }

    public static IReadOnlyList<DeliveryTarget> DeliveryTargets(JsonNode? body) =>
        [.. (body?["targets"] as JsonArray ?? []).OfType<JsonObject>().Where(t => Str(t, "id") is { Length: > 0 })
            .Select(t => new DeliveryTarget(Str(t, "id")!, Str(t, "name") ?? Str(t, "id")!, t["home_target_set"] is null || Bool(t, "home_target_set")))];

    public static IReadOnlyList<ChatAppRow> ChatApps(JsonNode? body) =>
        [.. (body?["platforms"] as JsonArray ?? []).OfType<JsonObject>().Where(p => Str(p, "id") is { Length: > 0 })
            .Select(p => new ChatAppRow(Str(p, "id")!, Str(p, "name") ?? Str(p, "id")!, Str(p, "description") ?? "", Bool(p, "enabled"), Bool(p, "configured"),
                Str(p, "state") ?? "", Str(p, "error_message"),
                [.. (p["env_vars"] as JsonArray ?? []).OfType<JsonObject>().Where(f => Str(f, "key") is { Length: > 0 })
                    .Select(f => new AppField(Str(f, "key")!, Str(f, "prompt") ?? Str(f, "key")!, Str(f, "description") ?? "", Bool(f, "required"),
                        Bool(f, "is_set"), Bool(f, "is_password"), Str(f, "redacted_value")))]))];

    public static IReadOnlyList<ArchivedChat> Archived(JsonNode? body) =>
        [.. (body?["sessions"] as JsonArray ?? body as JsonArray ?? []).OfType<JsonObject>().Where(r => Str(r, "id") is { Length: > 0 })
            .Select(r => new ArchivedChat(Str(r, "id")!, First(Str(r, "title"), Str(r, "preview")) ?? "Untitled chat",
                JsonNumber.Unix(r["last_active"] ?? r["started_at"]), JsonNumber.Int(r["message_count"]) ?? 0))];

    /// <summary>The keys of <c>GET /api/env</c> (a map of name to facts), provider keys first by provider, then by name.</summary>
    public static IReadOnlyList<EnvKey> EnvKeys(JsonNode? body) =>
        [.. (body as JsonObject ?? []).Where(kv => kv.Value is JsonObject).Select(kv =>
            {
                var o = (JsonObject)kv.Value!;
                return new EnvKey(kv.Key, Str(o, "description") ?? "", Str(o, "url"), Str(o, "category") ?? "", Bool(o, "is_password"), Bool(o, "is_set"),
                    Str(o, "redacted_value"), Str(o, "provider") ?? "", Str(o, "provider_label") ?? "", Bool(o, "advanced"), Bool(o, "channel_managed"));
            })
            .OrderBy(k => k.ProviderLabel.Length == 0).ThenBy(k => k.ProviderLabel, StringComparer.OrdinalIgnoreCase).ThenBy(k => k.Key, StringComparer.Ordinal)];

    public static IReadOnlyList<OAuthProvider> OAuthProviders(JsonNode? body) =>
        [.. (body?["providers"] as JsonArray ?? []).OfType<JsonObject>().Where(p => Str(p, "id") is { Length: > 0 })
            .Select(p => new OAuthProvider(Str(p, "id")!, Str(p, "name") ?? Str(p, "id")!, Str(p, "flow") ?? "",
                p["status"] is JsonObject st && Bool(st, "logged_in"), p["status"] is JsonObject st2 ? First(Str(st2, "source_label"), Str(st2, "source")) : null,
                p["disconnectable"] is null || Bool(p, "disconnectable"), Str(p, "disconnect_hint")))];

    public static OAuthStart OAuthStarted(JsonNode? body) =>
        new(Str(body as JsonObject, "session_id") ?? throw new Gateway.GatewayRpcException("oauth start", null, "no sign-in session"),
            Str(body as JsonObject, "flow") ?? "", First(Str(body as JsonObject, "auth_url"), Str(body as JsonObject, "verification_url")),
            Str(body as JsonObject, "user_code"), Math.Max(1, JsonNumber.Int(body?["poll_interval"]) ?? 2), JsonNumber.Int(body?["expires_in"]) ?? 600);

    public static OAuthPoll OAuthPolled(JsonNode? body) =>
        new(Str(body as JsonObject, "status") ?? "pending", First(Str(body as JsonObject, "error_message"), Str(body as JsonObject, "error")), Str(body as JsonObject, "auth_url"));

    public static IReadOnlyList<McpServer> McpServers(JsonNode? body) =>
        [.. (body?["servers"] as JsonArray ?? []).OfType<JsonObject>().Where(s => Str(s, "name") is { Length: > 0 })
            .Select(s => new McpServer(Str(s, "name")!, s["enabled"] is null || Bool(s, "enabled"), Str(s, "transport") ?? (Str(s, "url") is null ? "stdio" : "http"),
                Str(s, "url"), Str(s, "command"), Str(s, "description"), PluginOwned(s)))];

    // Hermes always sends source ("plugin" or "config"); the plugin name only decides when source is missing.
    private static bool PluginOwned(JsonObject s) =>
        Str(s, "source") is { } source ? source == "plugin" : Str(s, "plugin") is { Length: > 0 };

    public static IReadOnlyList<ToolProviderSetup> ToolsetSetup(JsonNode? body) =>
        [.. (body?["providers"] as JsonArray ?? []).OfType<JsonObject>().Where(p => Str(p, "name") is { Length: > 0 })
            .Select(p => new ToolProviderSetup(Str(p, "name")!, First(Str(p, "tag"), Str(p, "badge")) ?? "", Bool(p, "is_active"), Str(p, "status") ?? "",
                [.. (p["env_vars"] as JsonArray ?? []).OfType<JsonObject>().Where(e => Str(e, "key") is { Length: > 0 })
                    .Select(e => new KeyField(Str(e, "key")!, Str(e, "prompt") ?? Str(e, "key")!, Str(e, "url"), Bool(e, "is_set")))]))];

    public static IReadOnlyList<VaultSource> VaultSources(JsonNode? body) =>
        [.. (body?["sources"] as JsonArray ?? []).OfType<JsonObject>().Where(s => Str(s, "name") is { Length: > 0 })
            .Select(s => new VaultSource(Str(s, "name")!, Str(s, "display_name") ?? Str(s, "name")!, Bool(s, "enabled"), Bool(s, "needs_unlock"), Bool(s, "unlocked"),
                s["installed"] is null || Bool(s, "installed")))];

    public static IReadOnlyList<VaultItem> VaultItems(JsonNode? body) =>
        [.. (body?["items"] as JsonArray ?? []).OfType<JsonObject>().Where(i => Str(i, "id") is { Length: > 0 })
            .Select(i => new VaultItem(Str(i, "id")!, Str(i, "kind") ?? "login", First(Str(i, "label"), Str(i, "origin")) ?? Str(i, "id")!, Str(i, "origin"),
                Str(i, "identifier"), Str(i, "backend") ?? "local"))];

    private static string? First(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();

    public static IReadOnlyList<PluginRow> Plugins(JsonNode? body) =>
        [.. (body?["plugins"] as JsonArray ?? []).OfType<JsonObject>().Where(p => (Str(p, "key") ?? Str(p, "name")) is { Length: > 0 })
            .Select(p => new PluginRow(Str(p, "key") ?? Str(p, "name")!, Str(p, "name") ?? Str(p, "key")!, Str(p, "description") ?? "", Str(p, "status") ?? "",
                Str(p, "source") ?? "", Str(p, "version")))
            .OrderByDescending(p => p.Enabled).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase)];

    public static IReadOnlyList<ModelProvider> ModelOptions(JsonNode? body) =>
        [.. (body?["providers"] as JsonArray ?? []).OfType<JsonObject>().Where(p => Str(p, "slug") is { Length: > 0 })
            .Select(p => new ModelProvider(Str(p, "slug")!, Str(p, "name") ?? Str(p, "slug")!, Bool(p, "is_current"),
                [.. (p["models"] as JsonArray ?? []).Select(m => m?.ToString() ?? "").Where(m => m.Length > 0)], Blank(Str(p, "api_url"))))];

    /// <summary>The page's fields from a config record (<c>GET /api/config</c>). The record holds secrets: read the named
    /// fields only, never log or show the record.</summary>
    public static AgentSettings Settings(JsonNode? config)
    {
        var workspace = Str(config?["terminal"] as JsonObject, "cwd");
        var personalities = Personalities.Available(config);
        // Each configured voice provider has its own block under tts (edge, openai, …); "streaming" is a setting, not one.
        var voices = (config?["tts"] as JsonObject)?.Where(kv => kv.Value is JsonObject && kv.Key != "streaming").Select(kv => kv.Key).ToList() ?? [];
        return new AgentSettings(HermesSettings.ConfiguredModel(config), Blank(Str(config?["display"] as JsonObject, "personality")), Blank(Str(config?["tts"] as JsonObject, "provider")),
            Str(config?["approvals"] as JsonObject, "mode") ?? "smart",
            config?["memory"]?["memory_enabled"] is not JsonValue m || m.GetValueKind() != JsonValueKind.False,
            config?["memory"]?["user_profile_enabled"] is not JsonValue u || u.GetValueKind() != JsonValueKind.False,
            workspace is null or "." ? null : workspace, personalities, voices,
            config?["browser"]?["use_real_profile"] is JsonValue r && r.GetValueKind() == JsonValueKind.True);
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    private static DateTimeOffset? Time(JsonNode? n) =>
        n is JsonValue v && v.GetValueKind() == JsonValueKind.String && DateTimeOffset.TryParse(v.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t)
            ? t : JsonNumber.Unix(n);

    internal static string? Str(JsonObject? o, string key) =>
        o?[key] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    private static bool Bool(JsonObject o, string key) => o[key] is JsonValue v && v.GetValueKind() == JsonValueKind.True;
}
