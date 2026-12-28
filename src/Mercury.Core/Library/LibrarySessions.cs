using System.Text.Json.Nodes;

namespace Mercury.Core.Library;

/// <summary>Reads an agent's recent chats from <c>GET /api/sessions</c>.</summary>
public static class LibrarySessions
{
    public static IReadOnlyList<LibrarySession> Parse(JsonNode? body) =>
        [.. ((body as JsonObject)?["sessions"] as JsonArray ?? body as JsonArray ?? []).OfType<JsonObject>()
            .Select(r => (Row: r, Id: Str(r, "id")))
            .Where(p => !string.IsNullOrEmpty(p.Id))
            .Select(p => new LibrarySession(p.Id!, Title(p.Row), JsonNumber.Read(p.Row["last_active"]) ?? JsonNumber.Read(p.Row["started_at"]) ?? 0, JsonNumber.Int(p.Row["message_count"]) ?? 0))];

    private static string Title(JsonObject row) =>
        new[] { Str(row, "title"), Str(row, "preview") }.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t))?.Trim() ?? "Untitled chat";

    private static string? Str(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
