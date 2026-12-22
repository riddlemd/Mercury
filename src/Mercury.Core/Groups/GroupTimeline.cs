using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;
using Mercury.Core.Sessions;

namespace Mercury.Core.Groups;

/// <summary>Where a timeline item came from: member <see cref="Member"/>'s Bot Chat, the bubble <see cref="MessageId"/> (its <c>data-message</c> id).</summary>
public sealed record TimelineSource(int Member, string MessageId);

/// <summary>
/// One exchange between two members. <see cref="Letter"/> is the sender's <c>message_agent</c> call (drawn as the letter
/// card); a message seen only on the receiving side has none. <see cref="Delivered"/> is where it arrived, when both ends are known.
/// </summary>
public sealed record TimelineItem(DateTimeOffset? At, int From, IReadOnlyList<int> To, string Text, ToolPart? Letter, TimelineSource Source)
{
    public TimelineSource? Delivered { get; init; }

    /// <summary>Set on the person's send to all members (<see cref="From"/> is -1: the person); its card.</summary>
    public BroadcastCard? Broadcast { get; init; }
}

/// <summary>Reads a Bot Chat's latest messages through the gateway's transcript, as the chat view does, without opening the chat.</summary>
public static class BotChatTranscript
{
    /// <summary>The newest <paramref name="pages"/> pages (80 rows each) as messages, oldest first. No stored chat: none.</summary>
    public static async Task<List<ChatMessage>> ReadAsync(IGatewayRpc rpc, string profile, string? sessionId, int pages = 3, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(sessionId)) return [];
        var rows = new List<JsonNode?>();
        string? cursor = null;
        for (var page = 0; page < pages; page++)
        {
            var p = new JsonObject { ["session_id"] = sessionId, ["order"] = "latest", ["limit"] = ChatSession.PageSize, ["cursor"] = cursor };
            if (profile != SessionActions.LaunchProfile) p["profile"] = profile;
            var answer = await rpc.RequestAsync("session.transcript", p, ct: ct).ConfigureAwait(false);
            // Older pages go in front: rows are oldest first inside a page, pages come newest first.
            rows.InsertRange(0, answer?["rows"] as JsonArray ?? []);
            cursor = answer?["next_cursor"] is JsonValue v && v.TryGetValue<string>(out var next) && next.Length > 0 ? next : null;
            if (cursor is null) break;
        }
        return TranscriptBuilder.Build(rows);
    }
}

/// <summary>
/// The conversation between a group's members, merged from each member's Bot Chat: what a member sent another with
/// <c>message_agent</c> and what arrived as "Message from …" from another member. Only the exchanges between members
/// count; messages to or from anyone else, and the person's own messages, are left out (except a send to all members, drawn as a broadcast card).
/// </summary>
public static class GroupTimeline
{
    /// <param name="members">The group's members, in file order; an item names them by index.</param>
    /// <param name="transcripts">Each member's Bot Chat messages (null: not loaded).</param>
    /// <param name="aliases">Extra names each member answers to (its agent's display name).</param>
    public static IReadOnlyList<TimelineItem> Build(IReadOnlyList<GroupMember> members, IReadOnlyList<IReadOnlyList<ChatMessage>?> transcripts,
        IReadOnlyList<IReadOnlyList<string>>? aliases = null, string? groupName = null, IReadOnlyList<BroadcastRecord>? broadcasts = null)
    {
        int Find(int except, params string?[] names)
        {
            foreach (var name in names)
            {
                if (string.IsNullOrWhiteSpace(name)) continue;
                for (var j = 0; j < members.Count; j++)
                    if (j != except && (members[j].Answers(name) || (aliases is not null && j < aliases.Count && aliases[j].Any(a => new GroupMember(a, "", "", [], "").Answers(name)))))
                        return j;
            }
            return -1;
        }

        var sent = new List<TimelineItem>();
        var received = new List<TimelineItem>();
        for (var i = 0; i < members.Count && i < transcripts.Count; i++)
        {
            foreach (var message in transcripts[i] ?? [])
            {
                if (message.Role == ChatRole.Assistant)
                {
                    foreach (var tool in message.Parts.OfType<ToolPart>())
                    {
                        if (AgentDelivery.Letter(tool) is not { } letter) continue;
                        var to = letter.Targets.Select(t => Find(i, t.Handle)).Where(j => j >= 0).Distinct().ToList();
                        if (to.Count > 0) sent.Add(new TimelineItem(tool.At ?? message.Timestamp, i, to, letter.Message, tool, new TimelineSource(i, message.Id)));
                    }
                }
                else if (message.Role == ChatRole.User && message.Notice is null
                    && MessageAttribution.Of(message.PlainText, messagingChat: false) is { Kind: AttributionKind.Agent } who)
                {
                    var from = Find(i, who.Handle, who.Sender);
                    if (from >= 0) received.Add(new TimelineItem(message.Timestamp, from, [i], who.Body, null, new TimelineSource(i, message.Id)));
                }
            }
        }

        // A message that left one member and arrived at another is one exchange: it keeps the sender's letter and points at the arrival too.
        var items = sent.ToList();
        var claimed = new HashSet<(int Sent, int To)>();
        foreach (var arrival in received.OrderBy(r => r.At ?? DateTimeOffset.MinValue))
        {
            var match = -1;
            for (var s = 0; s < sent.Count && match < 0; s++)
            {
                var candidate = sent[s];
                if (candidate.From == arrival.From && candidate.To.Contains(arrival.To[0]) && !claimed.Contains((s, arrival.To[0]))
                    && SameText(candidate.Text, arrival.Text) && NotBefore(arrival.At, candidate.At))
                    match = s;
            }
            if (match < 0) { items.Add(arrival); continue; }
            claimed.Add((match, arrival.To[0]));
            // items starts as a copy of sent and arrivals only append, so a send keeps its position; a record lookup
            // would miss it once a first arrival replaced it (a letter to several members arrives more than once).
            if (items[match].Delivered is null) items[match] = items[match] with { Delivered = arrival.Source };
        }
        // The person's own sends to all members: the one kind of the person's messages the conversation keeps.
        if (groupName is not null)
            foreach (var card in BroadcastCards.Build(groupName, transcripts, broadcasts ?? []))
            {
                var link = card.Rows.FirstOrDefault(r => r.Link is not null)?.Link ?? new TimelineSource(0, "");
                items.Add(new TimelineItem(card.At, -1, [.. card.Rows.Select(r => r.Member)], card.Text, null, link) { Broadcast = card });
            }
        return [.. items.OrderBy(i => i.At ?? DateTimeOffset.MinValue)];
    }

    // The arrival may carry the text with something around it; the send's own words must be inside.
    private static bool SameText(string sent, string arrived)
    {
        var a = Squash(sent);
        var b = Squash(arrived);
        return a.Length > 0 && b.Contains(a[..Math.Min(a.Length, 160)], StringComparison.Ordinal);
    }

    private static string Squash(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    // A delivery can't come long before the call that made it (clocks differ between machines by seconds).
    private static bool NotBefore(DateTimeOffset? arrived, DateTimeOffset? sentAt) =>
        arrived is not { } a || sentAt is not { } s || a >= s - TimeSpan.FromMinutes(2);
}
