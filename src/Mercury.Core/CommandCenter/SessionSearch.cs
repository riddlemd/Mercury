using System.Text.Json;
using System.Text.Json.Nodes;
using Mercury.Core.Gateway;
using Mercury.Core.Sessions;
using Mercury.Core.Tabs;

namespace Mercury.Core.CommandCenter;

/// <summary>A piece of a search snippet: the text, and whether the gateway marked it as the matched words.</summary>
public sealed record SnippetPart(string Text, bool Match);

/// <summary>One chat the gateway's full-text search found, on one machine.</summary>
public sealed record SearchHit(string Gateway, string Profile, string SessionId, string? Title, string Snippet, string? Source,
    string? Role, DateTimeOffset LastActive, bool Archived)
{
    public SessionRef Ref => new(Profile, SessionId, Gateway);

    /// <summary>The snippet without its <c>&gt;&gt;&gt;</c> / <c>&lt;&lt;&lt;</c> match markers (SQLite's <c>snippet()</c> delimiters).</summary>
    public string PlainSnippet => string.Concat(SnippetParts.Select(p => p.Text)).Trim();

    public IReadOnlyList<SnippetPart> SnippetParts => Parts(Snippet);

    /// <summary>The name to show: the chat's title, else its snippet (an untitled chat), else its id.</summary>
    public string DisplayTitle => !string.IsNullOrWhiteSpace(Title) ? Title!.Trim()
        : PlainSnippet is { Length: > 0 } s ? (s.Length > 80 ? s[..80] + "…" : s) : SessionId;

    public static IReadOnlyList<SnippetPart> Parts(string snippet)
    {
        var parts = new List<SnippetPart>();
        var at = 0;
        while (at < snippet.Length)
        {
            var open = snippet.IndexOf(">>>", at, StringComparison.Ordinal);
            if (open < 0) break;
            var close = snippet.IndexOf("<<<", open + 3, StringComparison.Ordinal);
            if (close < 0) break;
            if (open > at) parts.Add(new SnippetPart(snippet[at..open], false));
            if (close > open + 3) parts.Add(new SnippetPart(snippet[(open + 3)..close], true));
            at = close + 3;
        }
        if (at < snippet.Length) parts.Add(new SnippetPart(snippet[at..].Replace(">>>", "").Replace("<<<", ""), false));
        return parts;
    }
}

/// <summary>
/// The gateway's full-text session search, <c>GET /api/sessions/search?q=&amp;limit=&amp;profile=</c> (Hermes
/// <c>hermes_cli/web_routers/sessions.py</c> <c>search_sessions</c>; the reference client's <c>searchSessions</c> in
/// <c>api/sessions.ts</c>), minus the sources Mercury lists in no chat list (<c>exclude_sources</c>). One profile per call: an unscoped request searches only the gateway's launch profile. Results
/// are one per conversation (compression chains collapse onto the live tip), id matches first, then message text, then titles.
/// </summary>
public sealed class SessionSearch(IRestClient http, string gateway)
{
    public const int DefaultLimit = 10;

    public static string Path(string query, string profile, int limit) =>
        $"/api/sessions/search?q={Uri.EscapeDataString(query)}&limit={limit}&profile={Uri.EscapeDataString(profile)}&exclude_sources={ChatSources.SearchExclude}";

    public async Task<IReadOnlyList<SearchHit>> SearchAsync(string profile, string? profileHome, string query, int limit, CancellationToken ct)
    {
        var answer = await http.GetAsync(Path(query, profile, limit), profileHome, ct: ct).ConfigureAwait(false);
        return Parse(answer.Body, profile, gateway);
    }

    public static IReadOnlyList<SearchHit> Parse(JsonNode? body, string profile, string gateway)
    {
        var hits = new List<SearchHit>();
        foreach (var row in body?["results"] as JsonArray ?? [])
        {
            if (row is not JsonObject r || Str(r, "session_id") is not { Length: > 0 } id) continue;
            // The Bot Chat is the agent's pinned row, never a search result (Hermes desktop drops it from its search hits too).
            if (BotChat.IsTitle(Str(r, "title"))) continue;
            var active = JsonNumber.Unix(r["last_active"]) ?? JsonNumber.Unix(r["session_started"]) ?? DateTimeOffset.UnixEpoch;
            hits.Add(new SearchHit(gateway, Str(r, "profile") ?? profile, id, Str(r, "title"), Str(r, "snippet") ?? "", Str(r, "source"),
                Str(r, "role"), active, r["archived"]?.GetValueKind() == JsonValueKind.True));
        }
        return hits;
    }

    private static string? Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.GetValueKind() == JsonValueKind.String && v.GetValue<string>() is { Length: > 0 } s ? s : null;
}
