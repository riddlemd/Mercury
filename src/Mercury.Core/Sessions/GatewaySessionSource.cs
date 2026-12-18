using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mercury.Core.Gateway;

namespace Mercury.Core.Sessions;

/// <summary>
/// The catalog's data from the local gateway owner: the roster over the socket (<c>profiles.list</c>), each
/// profile's recents from the REST sidebar route (as the reference client), live status from <c>session.active_list</c>.
/// </summary>
public sealed class GatewaySessionSource(GatewayChannel channel, IRestClient http, string gateway = GatewayRegistry.LocalId) : ISessionSource
{
    /// <summary>Not conversations: tool integrations, one-shot runs and sub-agents (the reference client hides the same).</summary>
    internal const string ExcludedSources = "acp,kanban,oneshot,subagent,tool";

    public async Task<IReadOnlyList<ProfileInfo>> ListProfilesAsync(CancellationToken ct)
    {
        var result = await channel.RequestAsync("profiles.list", new JsonObject(), ct: ct).ConfigureAwait(false);
        return ParseProfiles(result);
    }

    public async Task<SidebarPage> ListSessionsAsync(ProfileInfo profile, int limit, string? etag, CancellationToken ct)
    {
        var name = Uri.EscapeDataString(profile.Name);
        var path = $"/api/profiles/sessions/sidebar?recents_profile={name}&recents_limit={limit}&recents_exclude={ExcludedSources}&cron_limit=1&messaging_limit=1";
        var response = await http.GetAsync(path, profile.Home, etag, ct).ConfigureAwait(false);
        return response.NotModified
            ? new SidebarPage([], response.ETag, true, false, null)
            : ParseSidebar(response.Body, profile.Name, gateway) with { ETag = response.ETag };
    }

    public async Task<IReadOnlyDictionary<string, SessionStatus>> ActiveAsync(ProfileInfo profile, CancellationToken ct)
    {
        var result = await channel.RequestAsync("session.active_list", new JsonObject { ["profile"] = profile.Name }, ct: ct).ConfigureAwait(false);
        return ParseActive(result);
    }

    internal static IReadOnlyList<ProfileInfo> ParseProfiles(JsonNode? result)
    {
        var list = new List<ProfileInfo>();
        foreach (var row in result?["profiles"] as JsonArray ?? [])
        {
            if (row is not JsonObject p || Str(p, "name") is not { Length: > 0 } name || Str(p, "path") is not { Length: > 0 } home) continue;
            var bot = p["ui_meta"]?["hermes-bots"] as JsonObject;
            if (bot?["hidden"]?.GetValueKind() == JsonValueKind.True) continue;
            var isDefault = p["is_default"]?.GetValueKind() == JsonValueKind.True;
            var label = First(Str(bot, "title"), Str(p, "display_name")) ?? (isDefault ? "Hermes" : name);
            var color = First(Str(bot, "color")) ?? ProfileInfo.FallbackColor(name);
            list.Add(new ProfileInfo(name, home, label, color, isDefault, p["has_avatar"]?.GetValueKind() == JsonValueKind.True));
        }
        // The default agent first, then by label, as the reference roster.
        return [.. list.OrderByDescending(p => p.IsDefault).ThenBy(p => p.Label, StringComparer.CurrentCultureIgnoreCase)];
    }

    internal static SidebarPage ParseSidebar(JsonNode? body, string profile, string gateway = GatewayRegistry.LocalId)
    {
        var recents = body?["recents"];
        if (recents?["failed"]?.GetValueKind() == JsonValueKind.True)
            throw new GatewayRpcException("sessions/sidebar", null, Str(body?["profiles_failed"]?[profile] as JsonObject, "error") ?? "load_failed");
        var rows = new List<SessionRow>();
        foreach (var row in recents?["sessions"] as JsonArray ?? [])
        {
            if (row is not JsonObject r || Str(r, "id") is not { Length: > 0 } id) continue;
            rows.Add(new SessionRow(
                Profile: Str(r, "profile") ?? profile, Id: id,
                Title: Str(r, "title"), Preview: Str(r, "preview"), Source: Str(r, "source"),
                LastActive: Unix(r["last_active"] ?? r["started_at"]),
                MessageCount: Int(r["message_count"]) ?? 0,
                Pinned: r["pinned"]?.GetValueKind() == JsonValueKind.True,
                Unread: r["unread"]?.GetValueKind() == JsonValueKind.True)
            {
                Gateway = gateway,
                Compacted = Str(r, "continuation_kind") == "compression",
            });
        }
        var truncated = recents?["profiles_truncated"]?[profile]?.GetValueKind() == JsonValueKind.True;
        var total = Int(recents?["profiles_usage"]?[profile]?["sessions"]);
        return new SidebarPage(rows, null, false, truncated, total);
    }

    internal static IReadOnlyDictionary<string, SessionStatus> ParseActive(JsonNode? result)
    {
        var map = new Dictionary<string, SessionStatus>();
        foreach (var row in result?["sessions"] as JsonArray ?? [])
        {
            if (row is not JsonObject s || Str(s, "id") is not { Length: > 0 } id) continue;
            var status = Str(s, "status") switch
            {
                "working" => SessionStatus.Working,
                "waiting" => SessionStatus.Waiting,
                "starting" => SessionStatus.Starting,
                _ => SessionStatus.Idle,
            };
            if (status != SessionStatus.Idle) map[id] = status;
        }
        return map;
    }

    private static string? Str(JsonObject? o, string key) =>
        o?[key] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    private static string? First(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

    private static int? Int(JsonNode? n) => JsonNumber.Int(n);

    private static DateTimeOffset Unix(JsonNode? n) => JsonNumber.Unix(n)
        ?? (n is JsonValue s && s.GetValueKind() == JsonValueKind.String && double.TryParse(s.GetValue<string>(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
            ? DateTimeOffset.FromUnixTimeMilliseconds((long)(d * 1000)) : DateTimeOffset.UnixEpoch);
}
