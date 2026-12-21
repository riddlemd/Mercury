using Mercury.Core.Chat;

namespace Mercury.Core.Groups;

/// <summary>Where a thread stands.</summary>
public enum ThreadStatus { Working, Waiting, Done, Failed, Skipped }

/// <summary>A thread's child: a bot-to-bot message, or a member's answer to the person.</summary>
public enum ThreadChildKind { Message, Answer }

/// <summary>
/// One line under a thread's root. A <see cref="ThreadChildKind.Message"/> is a letter between members (<see cref="Item"/>);
/// an <see cref="ThreadChildKind.Answer"/> is <see cref="From"/>'s final reply to the person (<see cref="Row"/>; <see cref="To"/> is empty:
/// the person). <see cref="Inferred"/> is true when the message was put here by time and by who was involved, not by anything it says.
/// </summary>
public sealed record ThreadChild(ThreadChildKind Kind, DateTimeOffset? At, int From, IReadOnlyList<int> To, string Text, TimelineSource Source, bool Inferred,
    TimelineItem? Item = null, BroadcastRow? Row = null);

/// <summary>
/// A root and what followed from it. A person's root (<see cref="FromPerson"/>) is a send from the group, to one member or to all;
/// a bot-only root is the first of a bot-to-bot exchange that no send of the person explains (<see cref="From"/> is the sender).
/// </summary>
public sealed record GroupThread(string Id, bool FromPerson, int From, IReadOnlyList<int> To, bool AllMembers, DateTimeOffset? At, string Text, TimelineSource Source,
    BroadcastCard? Card, TimelineItem? Letter, IReadOnlyList<ThreadChild> Children, ThreadStatus Status, int Asked, int Answered, TimeSpan? Duration, bool OpenByDefault)
{
    public int Replies => Children.Count(c => c.Kind == ThreadChildKind.Answer);

    public int BotMessages => Children.Count(c => c.Kind == ThreadChildKind.Message);

    /// <summary>The status pill: "Done · 18 min", "Working · 1 of 2 answered", "Waiting for answer".</summary>
    public string StatusLabel => Status switch
    {
        ThreadStatus.Done => Duration is { } d ? $"Done · {GroupThreads.DurationText(d)}" : "Done",
        ThreadStatus.Working => FromPerson && Asked > 1 ? $"Working · {Answered} of {Asked} answered" : "Working",
        ThreadStatus.Waiting => "Waiting for answer",
        ThreadStatus.Failed => "Failed",
        _ => "Skipped",
    };

    /// <summary>What a collapsed thread says it holds: "2 replies, 1 bot-to-bot message".</summary>
    public string Summary
    {
        get
        {
            var parts = new List<string>();
            if (Replies > 0) parts.Add(Replies == 1 ? "1 reply" : $"{Replies} replies");
            if (BotMessages > 0) parts.Add(BotMessages == 1 ? "1 bot-to-bot message" : $"{BotMessages} bot-to-bot messages");
            return parts.Count == 0 ? "no replies yet" : string.Join(", ", parts);
        }
    }
}

/// <summary>
/// Turns the group's timeline into threads. A person's send starts a thread; the letters between members that follow from it
/// (after it, before the recipient's final answer to the person plus a short grace, between members already involved) and the
/// recipients' answers are its children. A letter nobody's send explains starts a bot-only thread. Pure: no clock, no I/O.
/// </summary>
public static class GroupThreads
{
    /// <summary>How long after a recipient's final answer a bot-to-bot letter still belongs to the thread (the wrap-up).</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(2);

    // Machines' clocks differ by seconds: a letter may look this much older than the send that caused it.
    private static readonly TimeSpan Skew = TimeSpan.FromSeconds(5);

    // Unexplained letters between the same members belong to one bot-only thread while they keep coming within this gap.
    private static readonly TimeSpan BotGap = TimeSpan.FromMinutes(30);

    private sealed class Open
    {
        public required BroadcastCard Card;
        public required DateTimeOffset At;
        public required DateTimeOffset Deadline;
        public required HashSet<int> Involved;
        public required int Order;
        public List<TimelineItem> Letters { get; } = [];
    }

    private sealed class Bots
    {
        public required TimelineItem Root;
        public required HashSet<int> Involved;
        public DateTimeOffset Last;
        public List<TimelineItem> Letters { get; } = [];
    }

    /// <param name="items">The group's timeline: letters, and the person's sends as items with a <see cref="TimelineItem.Broadcast"/> card.</param>
    /// <param name="busy">Members working right now (their Bot Chat has a turn running).</param>
    public static IReadOnlyList<GroupThread> Build(IReadOnlyList<TimelineItem> items, IReadOnlyCollection<int>? busy = null)
    {
        busy ??= [];
        var opens = new List<Open>();
        foreach (var item in items.Where(i => i.Broadcast is not null).OrderBy(i => i.At ?? DateTimeOffset.MinValue))
        {
            var card = item.Broadcast!;
            var recipients = card.Rows.Where(r => r.Status is BroadcastStatus.Sending or BroadcastStatus.Waiting or BroadcastStatus.Answered).ToList();
            var deadline = recipients.Count == 0
                ? card.At
                : recipients.Max(r => r.Status == BroadcastStatus.Answered ? (r.AnsweredAt ?? card.At) + Grace : DateTimeOffset.MaxValue);
            opens.Add(new Open { Card = card, At = card.At, Deadline = deadline, Involved = [.. recipients.Select(r => r.Member)], Order = opens.Count });
        }

        var bots = new List<Bots>();
        foreach (var letter in items.Where(i => i.Broadcast is null).OrderBy(i => i.At ?? DateTimeOffset.MinValue))
        {
            var at = letter.At ?? DateTimeOffset.MinValue;
            var claim = opens
                .Where(o => at >= o.At - Skew && at <= o.Deadline)
                .Select(o => (Open: o, Rank: o.Involved.Contains(letter.From) ? 2 : letter.To.Any(o.Involved.Contains) ? 1 : 0))
                .Where(c => c.Rank > 0)
                .OrderByDescending(c => c.Rank).ThenByDescending(c => c.Open.Order)
                .Select(c => c.Open).FirstOrDefault();
            if (claim is not null)
            {
                claim.Letters.Add(letter);
                claim.Involved.Add(letter.From);
                claim.Involved.UnionWith(letter.To);
                continue;
            }
            var thread = bots.Where(b => at - b.Last <= BotGap && (b.Involved.Contains(letter.From) || letter.To.Any(b.Involved.Contains)))
                .OrderByDescending(b => b.Last).FirstOrDefault();
            if (thread is null)
            {
                bots.Add(new Bots { Root = letter, Involved = [letter.From, .. letter.To], Last = at });
                continue;
            }
            thread.Letters.Add(letter);
            thread.Involved.Add(letter.From);
            thread.Involved.UnionWith(letter.To);
            thread.Last = at;
        }

        var threads = new List<GroupThread>();
        foreach (var o in opens) threads.Add(FromPerson(o, busy));
        foreach (var b in bots) threads.Add(FromBots(b, busy));
        var ordered = threads.OrderBy(t => t.At ?? DateTimeOffset.MinValue).ToList();
        var newest = ordered.Count - 1;
        for (var i = 0; i < ordered.Count; i++)
        {
            var t = ordered[i];
            ordered[i] = t with { OpenByDefault = i == newest || t.Status is ThreadStatus.Working or ThreadStatus.Waiting };
        }
        return ordered;
    }

    private static GroupThread FromPerson(Open o, IReadOnlyCollection<int> busy)
    {
        var card = o.Card;
        var kids = new List<ThreadChild>();
        foreach (var row in card.Rows.Where(r => r.Status == BroadcastStatus.Answered && r.Answer is not null))
            kids.Add(new ThreadChild(ThreadChildKind.Answer, row.AnsweredAt, row.Member, [], row.Answer!, row.Link ?? new TimelineSource(row.Member, ""), false, Row: row));
        foreach (var letter in o.Letters)
            kids.Add(Message(letter));
        kids = [.. kids.OrderBy(k => k.At ?? DateTimeOffset.MinValue)];

        var asked = card.Rows.Count(r => r.Status != BroadcastStatus.Skipped);
        var answered = card.Rows.Count(r => r.Status == BroadcastStatus.Answered);
        var pending = card.Rows.Any(r => r.Status is BroadcastStatus.Sending or BroadcastStatus.Waiting);
        var status = asked == 0 ? ThreadStatus.Skipped
            : pending ? (card.Rows.Any(r => r.Status == BroadcastStatus.Sending) || o.Involved.Any(busy.Contains) ? ThreadStatus.Working : ThreadStatus.Waiting)
            : answered > 0 ? ThreadStatus.Done : ThreadStatus.Failed;
        var last = kids.Select(k => k.At).Where(a => a is not null).DefaultIfEmpty(null).Max();
        var to = card.Rows.Where(r => r.Status != BroadcastStatus.Skipped).Select(r => r.Member).ToList();
        var link = card.Rows.FirstOrDefault(r => r.Link is not null)?.Link ?? new TimelineSource(card.Rows.FirstOrDefault()?.Member ?? 0, "");
        return new GroupThread(card.Id, true, -1, to, !card.Single, card.At, card.Text, link, card, null, kids, status, asked, answered,
            last is { } end && end >= card.At ? end - card.At : null, false);
    }

    private static GroupThread FromBots(Bots b, IReadOnlyCollection<int> busy)
    {
        var kids = b.Letters.Select(Message).ToList();
        var all = new[] { b.Root }.Concat(b.Letters).ToList();
        var waiting = all.Where(i => i.Letter is not null && AgentDelivery.Letter(i.Letter) is { ExpectsReply: true, Status: LetterStatus.Sending or LetterStatus.Queued }).ToList();
        var failed = all.All(i => i.Letter is not null && AgentDelivery.Letter(i.Letter) is { Status: LetterStatus.Failed });
        var status = failed ? ThreadStatus.Failed
            : waiting.Count > 0 ? (b.Involved.Any(busy.Contains) ? ThreadStatus.Working : ThreadStatus.Waiting)
            : ThreadStatus.Done;
        var rootAt = b.Root.At;
        var last = kids.Select(k => k.At).Where(a => a is not null).DefaultIfEmpty(null).Max();
        return new GroupThread($"bots:{b.Root.Source.Member}/{b.Root.Source.MessageId}/{b.Root.Letter?.ToolId}", false, b.Root.From, b.Root.To, false, rootAt, b.Root.Text, b.Root.Source,
            null, b.Root, kids, status, 0, 0, rootAt is { } start && last is { } end && end >= start ? end - start : null, false);
    }

    private static ThreadChild Message(TimelineItem letter) =>
        new(ThreadChildKind.Message, letter.At, letter.From, letter.To, letter.Text, letter.Source, true, letter);

    /// <summary>"under a minute", "18 min", "2 h 5 min", "3 d".</summary>
    public static string DurationText(TimeSpan span) => span.TotalMinutes switch
    {
        < 1 => "under a minute",
        < 60 => $"{(int)span.TotalMinutes} min",
        < 1440 => span.Minutes == 0 ? $"{(int)span.TotalHours} h" : $"{(int)span.TotalHours} h {span.Minutes} min",
        _ => $"{(int)span.TotalDays} d",
    };
}
