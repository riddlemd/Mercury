using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mercury.Core.Gateway;

/// <summary>
/// What an open chat holds when its connection drops: the live session id its events are keyed by, the last event
/// seq it applied, that session's replay epoch (when known) and its profile (null for the launch profile). A
/// reconnect hands these to <c>client.hello</c> so the gateway answers every chat's missed events in one round trip.
/// </summary>
public sealed record ReplayCursor(string SessionId, long LastSeq, string? Epoch, string? Profile);

/// <summary>
/// The <c>client.hello</c> answer (Hermes <c>tui_gateway/contracts/canonical_hello.py</c>): one replay window per
/// cursor sent (each a <c>session.events.since</c> result plus <c>session_id</c> and a per-session <c>error</c>) and
/// the unanswered server requests of those sessions, deduped. A channel keeps it until a chat hub takes it once.
/// </summary>
public sealed class GatewayHello
{
    /// <summary>Most sessions one hello replays (<c>MAX_HELLO_SESSIONS</c>); the rest take the per-session path.</summary>
    public const int MaxSessions = 256;

    /// <summary>About how many bytes of events the answer may carry when the gateway pages replays; a window that did
    /// not fit says <c>more</c> and its chat reads on with <c>session.events.since</c> (the reference client's page size).</summary>
    public const int ReplayBudgetBytes = 256 * 1024;

    private readonly Dictionary<string, JsonObject> _windows;

    private GatewayHello(Dictionary<string, JsonObject> windows, IReadOnlyList<GatewayServerRequest> openRequests, bool paging)
    {
        _windows = windows;
        OpenRequests = openRequests;
        ReplayPaging = paging;
    }

    /// <summary>Server requests still waiting on an answer, oldest first, each once.</summary>
    public IReadOnlyList<GatewayServerRequest> OpenRequests { get; }

    /// <summary>The connection accepts <c>max_bytes</c> on <c>session.events.since</c> (ready's <c>replay_paging</c>).</summary>
    public bool ReplayPaging { get; }

    /// <summary>The replay window for <paramref name="sessionId"/>; null when the answer carries none (the chat then
    /// takes the per-session path).</summary>
    public JsonObject? WindowFor(string? sessionId) => sessionId is not null && _windows.TryGetValue(sessionId, out var w) ? w : null;

    /// <summary>The hello params for <paramref name="cursors"/> (at most <see cref="MaxSessions"/>, in the order given:
    /// the gateway spends the byte budget in that order, so the chat on screen goes first).</summary>
    public static JsonObject Params(IEnumerable<ReplayCursor> cursors, JsonObject capabilities, bool paging)
    {
        var watermarks = new JsonObject();
        var epochs = new JsonObject();
        var profiles = new JsonObject();
        foreach (var c in cursors)
        {
            if (watermarks.Count >= MaxSessions) break;
            if (watermarks.ContainsKey(c.SessionId)) continue;
            watermarks[c.SessionId] = c.LastSeq;
            if (!string.IsNullOrEmpty(c.Epoch)) epochs[c.SessionId] = c.Epoch;
            if (!string.IsNullOrEmpty(c.Profile)) profiles[c.SessionId] = c.Profile;
        }
        var p = new JsonObject { ["capabilities"] = capabilities, ["watermarks"] = watermarks };
        // An older endpoint refuses keys it does not know, so the optional maps go only when they say something.
        if (epochs.Count > 0) p["session_epochs"] = epochs;
        if (profiles.Count > 0) p["session_profiles"] = profiles;
        if (paging) p["replay_budget_bytes"] = ReplayBudgetBytes;
        return p;
    }

    /// <summary>Reads the answer; null when it is not the hello shape (the caller then falls back).</summary>
    public static GatewayHello? Parse(JsonNode? result, bool paging)
    {
        if (result is not JsonObject answer || answer["per_session_replay"] is not JsonArray replay) return null;
        var windows = new Dictionary<string, JsonObject>();
        foreach (var entry in replay.OfType<JsonObject>())
            if (entry["session_id"] is JsonValue v && v.TryGetValue<string>(out var sid) && sid.Length > 0)
                windows[sid] = (JsonObject)entry.DeepClone();
        List<GatewayServerRequest> open = [];
        HashSet<string> seen = [];
        foreach (var entry in answer["open_requests"] as JsonArray ?? [])
            if (entry is JsonObject r && r["id"] is JsonValue id && r["method"] is JsonValue m && m.TryGetValue<string>(out var method)
                && r["params"] is JsonObject ps && seen.Add(id.ToString()))
                open.Add(new GatewayServerRequest(id.DeepClone(), method, (JsonObject)ps.DeepClone()));
        return new GatewayHello(windows, open, paging);
    }

    /// <summary>A window the chat can apply on top of what it shows: answered (no per-session <c>error</c>), and
    /// neither <c>snapshot_required</c> nor <c>truncated</c> (either means events were lost and only a fresh read of
    /// the transcript is safe).</summary>
    public static bool IsComplete(JsonObject? window) =>
        window is not null
        && Error(window) is null
        && window["snapshot_required"]?.GetValueKind() != JsonValueKind.True
        && window["truncated"]?.GetValueKind() != JsonValueKind.True;

    /// <summary>The window's per-session refusal (<c>not_found</c>, <c>permission_denied</c>, <c>profile_mismatch</c>,
    /// <c>invalid_params</c>), or null.</summary>
    public static string? Error(JsonObject? window) =>
        window?["error"] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    /// <summary>The window says the byte budget cut it: the rest is read with <c>session.events.since</c> from the last seq.</summary>
    public static bool More(JsonObject? window) => window?["more"]?.GetValueKind() == JsonValueKind.True;
}
