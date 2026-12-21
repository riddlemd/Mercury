using Mercury.Core.Chat;

namespace Mercury.Core.Groups;

/// <summary>Where one member stands on an all-members card.</summary>
public enum BroadcastStatus { Sending, Waiting, Answered, Skipped, Failed }

/// <summary>
/// One member's row on a broadcast card. <see cref="Detail"/> is the skip reason or the error; <see cref="Answer"/> the member's
/// final reply; <see cref="Link"/> the member's Bot Chat at the message (an empty message id: the chat only).
/// </summary>
public sealed record BroadcastRow(int Member, BroadcastStatus Status, string? Detail, string? Answer, TimelineSource? Link, DateTimeOffset? AnsweredAt);

/// <summary>One all-members send in the group's conversation: what was said and a row per member.</summary>
public sealed record BroadcastCard(string Id, DateTimeOffset At, string Text, IReadOnlyList<BroadcastRow> Rows)
{
    /// <summary>The send went to one member only (a single row); false for a send to all members.</summary>
    public bool Single { get; init; }
}

/// <summary>
/// Builds the broadcast cards from what this run sent (<see cref="BroadcastRecord"/>) and from the members' Bot Chats. A send is
/// found in a member's chat by its text, no earlier than the send; its answer is the member's last reply before the next
/// message of the person. After a restart there are no records: a message that opens with the group-wide line, or the same text
/// in two or more members' chats within two minutes, is a broadcast (a single unmarked message to one member never is).
/// </summary>
public static class BroadcastCards
{
    private static readonly TimeSpan Skew = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan MarkedWindow = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan PlainWindow = TimeSpan.FromMinutes(2);

    private sealed record Cand(int Member, int Index, ChatMessage Message, string Norm, DateTimeOffset At);

    public static IReadOnlyList<BroadcastCard> Build(string group, IReadOnlyList<IReadOnlyList<ChatMessage>?> transcripts, IReadOnlyList<BroadcastRecord> records)
    {
        var cands = new List<Cand>();
        for (var i = 0; i < transcripts.Count; i++)
        {
            var chat = transcripts[i];
            if (chat is null) continue;
            for (var k = 0; k < chat.Count; k++)
            {
                var m = chat[k];
                if (m.Role != ChatRole.User || m.Notice is not null || string.IsNullOrWhiteSpace(m.PlainText)) continue;
                if (MessageAttribution.Of(m.PlainText, messagingChat: false) is { Kind: AttributionKind.Agent }) continue;
                cands.Add(new Cand(i, k, m, Squash(m.PlainText), m.Timestamp ?? DateTimeOffset.MinValue));
            }
        }

        var claimed = new HashSet<(int, int)>();
        var cards = new List<BroadcastCard>();

        foreach (var record in records.OrderBy(r => r.At))
        {
            var norm = Squash(record.Sent);
            var rows = new List<BroadcastRow>();
            for (var i = 0; i < record.Outcomes.Count; i++)
            {
                if (record.Single is { } only && only != i) continue;
                var outcome = record.Outcomes[i];
                if (outcome.Kind == OutcomeKind.Skipped) { rows.Add(new BroadcastRow(i, BroadcastStatus.Skipped, outcome.Reason, null, null, null)); continue; }
                var hit = cands.Where(c => c.Member == i && c.Norm == norm && !claimed.Contains((c.Member, c.Index)) && (c.At == DateTimeOffset.MinValue || c.At >= record.At - Skew))
                    .OrderBy(c => c.Index).FirstOrDefault();
                if (hit is not null) claimed.Add((hit.Member, hit.Index));
                var link = hit is null ? new TimelineSource(i, "") : new TimelineSource(i, hit.Message.Id);
                switch (outcome.Kind)
                {
                    case OutcomeKind.Failed: rows.Add(new BroadcastRow(i, BroadcastStatus.Failed, outcome.Reason, null, hit is null ? null : link, null)); break;
                    case OutcomeKind.Sending: rows.Add(new BroadcastRow(i, BroadcastStatus.Sending, null, null, hit is null ? null : link, null)); break;
                    default: rows.Add(Reply(i, transcripts, hit, link)); break;
                }
            }
            cards.Add(new BroadcastCard(record.Id, record.At, record.Shown, rows) { Single = record.Single is not null });
        }

        // A message sent to one member from this group (opens with the group's via line) is its own send, however many there are.
        foreach (var via in cands.Where(c => !claimed.Contains((c.Member, c.Index)) && GroupBroadcast.IsVia(c.Message.PlainText, group)).OrderBy(c => c.At).ThenBy(c => c.Member).ToList())
        {
            claimed.Add((via.Member, via.Index));
            var at = via.At == DateTimeOffset.MinValue ? DateTimeOffset.UnixEpoch : via.At;
            cards.Add(new BroadcastCard($"chat:{via.Member}/{via.Message.Id}", at, GroupBroadcast.Plain(via.Message.PlainText),
                [Reply(via.Member, transcripts, via, new TimelineSource(via.Member, via.Message.Id))]) { Single = true });
        }

        // What no record explains: rebuild from the chats alone.
        foreach (var byText in cands.Where(c => !claimed.Contains((c.Member, c.Index))).GroupBy(c => c.Norm))
        {
            var ordered = byText.OrderBy(c => c.At).ThenBy(c => c.Member).ToList();
            var cluster = new List<Cand>();
            foreach (var cand in ordered)
            {
                var window = IsMarked(cluster.Count > 0 ? cluster[0] : cand, group) ? MarkedWindow : PlainWindow;
                if (cluster.Count > 0 && (cand.At - cluster[0].At > window || cluster.Any(c => c.Member == cand.Member)))
                {
                    Close(cluster);
                    cluster = [];
                }
                cluster.Add(cand);
            }
            Close(cluster);
        }

        void Close(List<Cand> cluster)
        {
            if (cluster.Count == 0 || !(IsMarked(cluster[0], group) || cluster.Count >= 2)) return;
            var rows = new List<BroadcastRow>();
            for (var i = 0; i < transcripts.Count; i++)
            {
                var hit = cluster.FirstOrDefault(c => c.Member == i);
                rows.Add(hit is null ? new BroadcastRow(i, BroadcastStatus.Skipped, "no copy in its Bot Chat", null, null, null) : Reply(i, transcripts, hit, new TimelineSource(i, hit.Message.Id)));
            }
            var first = cluster.MinBy(c => c.At)!;
            cards.Add(new BroadcastCard($"chat:{first.Member}/{first.Message.Id}", first.At == DateTimeOffset.MinValue ? DateTimeOffset.UnixEpoch : first.At, GroupBroadcast.Plain(first.Message.PlainText), rows));
        }

        return [.. cards.OrderBy(c => c.At)];
    }

    private static bool IsMarked(Cand c, string group) => GroupBroadcast.IsMarked(c.Message.PlainText, group);

    // The member got it: its answer is its last reply before the person's next message; a reply still streaming isn't an answer yet.
    private static BroadcastRow Reply(int member, IReadOnlyList<IReadOnlyList<ChatMessage>?> transcripts, Cand? hit, TimelineSource link)
    {
        if (hit is null) return new BroadcastRow(member, BroadcastStatus.Waiting, null, null, link, null);
        var chat = transcripts[member]!;
        ChatMessage? last = null;
        var lastText = "";
        for (var j = hit.Index + 1; j < chat.Count; j++)
        {
            var m = chat[j];
            if (m.Role == ChatRole.User && m.Notice is null) break;
            if (m.Role == ChatRole.Assistant && m.Parts.OfType<TextPart>().LastOrDefault(t => !string.IsNullOrWhiteSpace(t.Text)) is { } final) { last = m; lastText = final.Text; }
        }
        return last is null || last.Pending
            ? new BroadcastRow(member, BroadcastStatus.Waiting, null, null, link, null)
            : new BroadcastRow(member, BroadcastStatus.Answered, null, lastText.Trim(), link, last.Timestamp);
    }

    private static string Squash(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
}
