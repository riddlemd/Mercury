using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mercury.Core.Chat;

/// <summary>
/// Turns <c>session.transcript</c> rows (flat, oldest first; tool calls are their own <c>role:"tool"</c> rows) into
/// bubbles: each user row is a bubble, and everything after it up to the next user row joins one assistant bubble.
/// </summary>
public static class TranscriptBuilder
{
    public static List<ChatMessage> Build(IEnumerable<JsonNode?> rows)
    {
        var messages = new List<ChatMessage>();
        foreach (var node in rows)
        {
            if (node is not JsonObject row) continue;
            var role = Str(row, "role");
            var stamp = Unix(row["timestamp"]);
            var rowId = Long(row["row_id"]);
            var displayKind = Str(row, "display_kind");
            // Model scaffolding nobody wrote or reads.
            if (displayKind == GatewayNotice.Hidden && role is "user" or "assistant") continue;
            if (role == "user" && GatewayNotice.IsNotice(displayKind))
            {
                messages.Add(NoticeMessage(Key("n", rowId, stamp, messages.Count), displayKind!, row["display_metadata"], Str(row, "text"), rowId, stamp));
                continue;
            }
            switch (role)
            {
                case "user":
                    var user = new ChatMessage { Id = Key("u", rowId, stamp, messages.Count), Role = ChatRole.User, RowId = rowId, Timestamp = stamp };
                    var (typed, attachments) = Attachments.Split(Str(row, "text") ?? "");
                    user.Parts.Add(new TextPart { Text = typed });
                    user.Attachments.AddRange(attachments);
                    messages.Add(user);
                    break;
                case "system":
                    if (Str(row, "row_kind") == "compaction" || !string.IsNullOrWhiteSpace(Str(row, "text")))
                    {
                        var system = new ChatMessage { Id = Key("s", rowId, stamp, messages.Count), Role = ChatRole.System, RowId = rowId, Timestamp = stamp };
                        system.Parts.Add(new TextPart { Text = Str(row, "text") ?? "Earlier messages were compacted." });
                        messages.Add(system);
                    }
                    break;
                case "assistant":
                {
                    var turn = CurrentTurn(messages, rowId, stamp);
                    var reasoning = CollapseRepeat(Str(row, "reasoning") ?? Str(row, "reasoning_content"));
                    if (!string.IsNullOrWhiteSpace(reasoning)) turn.Parts.Add(new ReasoningPart { Text = reasoning });
                    if (Str(row, "text") is { Length: > 0 } text) turn.Parts.Add(new TextPart { Text = text, Sealed = true });
                    turn.RowId = rowId ?? turn.RowId;
                    turn.Timestamp = stamp ?? turn.Timestamp;
                    break;
                }
                case "tool":
                {
                    var turn = CurrentTurn(messages, rowId, stamp);
                    turn.Parts.Add(new ToolPart
                    {
                        ToolId = Str(row, "tool_call_id") ?? $"tool-{turn.Parts.Count}",
                        Name = Str(row, "name") ?? "tool",
                        Context = Str(row, "context"),
                        Labels = ToolLabel.Read(row["labels"]),
                        Args = row["args"] is { } args ? args.ToJsonString() : null,
                        // The stored projection keeps output only for a few tools (write_file, patch, ...).
                        Result = row["content"] is { } content ? (content is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : content.ToJsonString()) : null,
                        Status = ToolStatus.Done,
                        At = stamp,
                    });
                    break;
                }
            }
        }
        MakeIdsUnique(messages, []);
        AgentDelivery.Attach(messages);
        return messages;
    }

    /// <summary>
    /// Gives every message in <paramref name="incoming"/> an id no other message has (among <paramref name="taken"/>
    /// and each other). Ids fall back to row timestamps, and rows the gateway rewrote together (a compaction) share
    /// one, so two bubbles could otherwise claim the same id.
    /// </summary>
    public static void MakeIdsUnique(IReadOnlyList<ChatMessage> incoming, IEnumerable<ChatMessage> taken)
    {
        var used = taken.Select(m => m.Id).ToHashSet();
        foreach (var message in incoming)
        {
            var id = message.Id;
            for (var n = 2; !used.Add(id); n++) id = $"{message.Id}~{n}";
            message.Rename(id);
        }
    }

    /// <summary>A gateway notice: one line (<see cref="ChatMessage.Notice"/>) with the result, if any, as its text. Another
    /// agent's message arrives under the same display kind (older rows carry nothing else to tell them apart), so it is
    /// told by its text and built as the message it is.</summary>
    public static ChatMessage NoticeMessage(string id, string kind, JsonNode? displayMetadata, string? content, long? rowId, DateTimeOffset? stamp)
    {
        if (content is not null && MessageAttribution.Of(content, messagingChat: false) is { Kind: AttributionKind.Agent })
        {
            var incoming = new ChatMessage { Id = id, Role = ChatRole.User, RowId = rowId, Timestamp = stamp };
            incoming.Parts.Add(new TextPart { Text = content.Trim() });
            return incoming;
        }
        var notice = new ChatMessage { Id = id, Role = ChatRole.System, RowId = rowId, Timestamp = stamp, Notice = GatewayNotice.Title(kind, displayMetadata) };
        if (GatewayNotice.Body(content) is { } body) notice.Parts.Add(new TextPart { Text = body, Sealed = true });
        notice.DeliveryReply = AgentDelivery.ParseReplyNotice(content);
        return notice;
    }

    /// <summary>The assistant bubble rows after the last user row join, opening one if the last bubble is not one.</summary>
    private static ChatMessage CurrentTurn(List<ChatMessage> messages, long? rowId, DateTimeOffset? stamp)
    {
        if (messages.Count > 0 && messages[^1].Role == ChatRole.Assistant) return messages[^1];
        var turn = new ChatMessage { Id = Key("a", rowId, stamp, messages.Count), Role = ChatRole.Assistant, RowId = rowId, Timestamp = stamp };
        messages.Add(turn);
        return turn;
    }

    // Row ids are durable; tool rows have none, so their bubble falls back to the timestamp.
    private static string Key(string prefix, long? rowId, DateTimeOffset? stamp, int index) =>
        rowId is { } id ? $"{prefix}{id}" : stamp is { } t ? $"{prefix}t{t.ToUnixTimeMilliseconds()}" : $"{prefix}i{index}";

    /// <summary>
    /// Hermes can store a step's reasoning twice over in one row (the streamed text, then the same text again), while
    /// the live stream carried it once. Only an exact repeat (whitespace aside) collapses; anything else is kept.
    /// </summary>
    internal static string? CollapseRepeat(string? text)
    {
        if (text is null || text.Length < 40) return text;
        var trimmed = text.Trim();
        var head = trimmed[..Math.Min(40, trimmed.Length)];
        for (var at = trimmed.IndexOf(head, 1, StringComparison.Ordinal); at > 0; at = trimmed.IndexOf(head, at + 1, StringComparison.Ordinal))
        {
            var first = trimmed[..at].Trim();
            if (first.Length > 0 && first == trimmed[at..].Trim()) return first;
        }
        return text;
    }

    internal static string? Str(JsonObject? o, string key) =>
        o?[key] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    internal static long? Long(JsonNode? n) => JsonNumber.Long(n);

    internal static DateTimeOffset? Unix(JsonNode? n) => JsonNumber.Unix(n);
}
