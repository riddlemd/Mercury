using System.Text.Json;
using System.Text.Json.Nodes;
using Mercury.Core.Chat;

namespace Mercury.Core.Library;

/// <summary>
/// Stored rows from <c>GET /api/sessions/{id}/messages</c> (the table's own columns: <c>content</c>, <c>tool_name</c>) as the
/// messages the item scanner reads: assistant text and tool results, one message per row. Everything else holds no items.
/// </summary>
public static class RestTranscript
{
    public static List<ChatMessage> Build(IEnumerable<JsonNode?> rows)
    {
        var messages = new List<ChatMessage>();
        var index = 0;
        foreach (var node in rows)
        {
            index++;
            if (node is not JsonObject row || Str(row, "display_kind") == "hidden") continue;
            var message = new ChatMessage { Id = $"r{index}", Role = ChatRole.Assistant, Timestamp = JsonNumber.Unix(row["timestamp"]) };
            switch (Str(row, "role"))
            {
                case "assistant" when Str(row, "content") is { } text && !string.IsNullOrWhiteSpace(text):
                    message.Parts.Add(new TextPart { Text = text });
                    break;
                case "tool":
                    message.Parts.Add(new ToolPart
                    {
                        ToolId = Str(row, "tool_call_id") ?? $"tool-{index}",
                        Name = Str(row, "tool_name") ?? Str(row, "name") ?? "tool",
                        Result = row["content"] is JsonValue { } v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : row["content"]?.ToJsonString(),
                        Status = ToolStatus.Done,
                    });
                    break;
                default:
                    continue;
            }
            messages.Add(message);
        }
        return messages;
    }

    private static string? Str(JsonObject o, string key) => o[key] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
}
