namespace Mercury.Core.Groups;

/// <summary>How far a thread has used the group's <c>max_exchanges</c>.</summary>
public enum MeterLevel { Ok, Warn, Over }

/// <summary>One acknowledgement in a run: who said it and a short form of what.</summary>
public sealed record ChatterSample(int From, string Text);

/// <summary>
/// Acknowledgements in a row between the same two members. <see cref="Children"/> are indexes into the thread's
/// <see cref="GroupThread.Children"/>; <see cref="Span"/> is first to last message.
/// </summary>
public sealed record ChatterRun(IReadOnlyList<int> Children, int A, int B, IReadOnlyList<ChatterSample> Samples, TimeSpan? Span)
{
    public int Count => Children.Count;

    /// <summary>A stable id for remembering whether the person opened this run.</summary>
    public string Id => $"run:{Children[0]}";
}

/// <summary>What watching one thread found: each bot-to-bot message's kind, its chatter runs, the exchange count and whether it loops.</summary>
public sealed record ThreadWatch(IReadOnlyDictionary<int, KindVerdict> Kinds, KindVerdict? RootKind, int Exchanges, int? Max,
    IReadOnlyList<ChatterRun> Runs, bool IsLoop, string? LoopReason, IReadOnlyList<int> LoopMembers, int LoopMessages, bool LoopByMax = false)
{
    /// <summary>Acknowledgements inside chatter runs (the pill's "N acks folded").</summary>
    public int Folded => Runs.Sum(r => r.Count);

    public MeterLevel? Meter => Max is { } max ? ChatterWatch.Level(Exchanges, max) : null;

    /// <summary>The meter bar's fill, 0..1.</summary>
    public double Fill => Max is { } max and > 0 ? Math.Min(1, (double)Exchanges / max) : 0;

    public ChatterRun? RunOf(int child) => Runs.FirstOrDefault(r => r.Children.Contains(child));

    /// <summary>The banner's sentence: who traded what with no new work, and the limit when it was passed.</summary>
    public string Banner(string a, string b) => !IsLoop ? "" : LoopByMax
        ? $"{a} and {b} have traded {Exchanges} messages with no new request or result, past the group's limit of {Max} exchanges."
        : $"{a} and {b} have traded {LoopMessages} acknowledgements with no new request or result{(Max is { } m && Exchanges > m ? $", past the group's limit of {m} exchanges" : "")}.";
}

/// <summary>
/// Watches a thread for chatter and loops. A <b>run</b> is acknowledgements in a row between the same two members (silent turns
/// are skipped, any other message ends it); two or more is chatter. A <b>loop</b> is a trailing run of <c>loopAfter</c> or more,
/// or more bot-to-bot messages than the group's <c>max_exchanges</c> with no Request or Result in the last half of them. Pure.
/// </summary>
public static class ChatterWatch
{
    public const int MinLoopAfter = 2;
    public const int MaxLoopAfter = 20;
    public const int DefaultLoopAfter = 4;

    /// <summary>Sample texts in a run are cut at this many characters.</summary>
    public const int SampleChars = 48;

    /// <summary>Under two thirds of the limit is fine, from two thirds on it's amber, past it red.</summary>
    public static MeterLevel Level(int exchanges, int max) => exchanges > max ? MeterLevel.Over : exchanges * 3 >= max * 2 ? MeterLevel.Warn : MeterLevel.Ok;

    private sealed record Msg(int Index, int From, IReadOnlyList<int> To, string Text, DateTimeOffset? At, KindVerdict Verdict)
    {
        public string Pair => string.Join('-', new[] { From }.Concat(To).Distinct().Order());
    }

    public static ThreadWatch Analyze(GroupThread thread, int? max, int loopAfter = DefaultLoopAfter)
    {
        loopAfter = Math.Clamp(loopAfter, MinLoopAfter, MaxLoopAfter);
        var kinds = new Dictionary<int, KindVerdict>();
        var seen = new List<Msg>();
        KindVerdict? rootKind = null;

        void Add(int index, int from, IReadOnlyList<int> to, string text, DateTimeOffset? at)
        {
            var pair = string.Join('-', new[] { from }.Concat(to).Distinct().Order());
            var before = seen.LastOrDefault(m => m.Pair == pair);
            if (MessageKinds.Classify(text, before?.Text) is not { } verdict) return;
            seen.Add(new Msg(index, from, to, text, at, verdict));
            if (index >= 0) kinds[index] = verdict;
            else rootKind = verdict;
        }

        // A bot-only thread starts with a letter of its own; it counts as an exchange and gets a label, but never folds.
        if (!thread.FromPerson && thread.Letter is { } root) Add(-1, root.From, root.To, root.Text, root.At);

        // Runs of Acks between one pair; a Result/Request/Blocker, another pair or an answer to the person ends one.
        var runs = new List<List<Msg>>();
        List<Msg>? current = null;
        for (var i = 0; i < thread.Children.Count; i++)
        {
            var kid = thread.Children[i];
            if (kid.Kind == ThreadChildKind.Answer)
            {
                if (MessageKinds.IsSilent(MessageKinds.Plain(kid.Text))) continue;
                current = null;
                continue;
            }
            var before = seen.Count;
            Add(i, kid.From, kid.To, kid.Text, kid.At);
            if (seen.Count == before) continue;
            var msg = seen[^1];
            if (msg.Verdict.Kind != MessageKind.Ack) { current = null; continue; }
            if (current is not null && current[0].Pair != msg.Pair) current = null;
            if (current is null) { current = []; runs.Add(current); }
            current.Add(msg);
        }

        var chatter = runs.Where(r => r.Count >= 2).Select(r =>
        {
            var first = r[0];
            var members = first.Pair.Split('-').Select(int.Parse).ToArray();
            var span = r[0].At is { } a && r[^1].At is { } z && z >= a ? z - a : (TimeSpan?)null;
            return new ChatterRun([.. r.Select(m => m.Index)], members[0], members.Length > 1 ? members[1] : members[0],
                [.. r.Select(m => new ChatterSample(m.From, Cut(MessageKinds.Plain(m.Text))))], span);
        }).ToList();

        var exchanges = seen.Count;
        bool loop = false;
        string? reason = null;
        var loopMembers = Array.Empty<int>();
        var loopMessages = 0;
        var byMax = false;

        // Trailing run: nothing but silent turns came after it.
        var lastIndex = seen.Count == 0 ? -2 : seen[^1].Index;
        var trailing = chatter.FirstOrDefault(r => r.Children[^1] == lastIndex && AnswerFree(thread, lastIndex));
        if (trailing is not null && trailing.Count >= loopAfter)
        {
            loop = true;
            loopMembers = [trailing.A, trailing.B];
            loopMessages = trailing.Count;
            reason = trailing.Span is { } span ? $"{trailing.Count} acks in {GroupThreads.DurationText(span)}" : $"{trailing.Count} acks in a row";
        }
        else if (max is { } limit && exchanges > limit)
        {
            var half = Math.Max(1, exchanges / 2);
            var newWork = seen.Skip(exchanges - half).Any(m => m.Verdict.Kind is MessageKind.Request or MessageKind.Result);
            if (!newWork)
            {
                loop = true;
                var last = seen[^1];
                loopMembers = [.. new[] { last.From }.Concat(last.To).Distinct().Take(2)];
                byMax = true;
                reason = $"{exchanges} of {limit} exchanges, no new work";
            }
        }
        return new ThreadWatch(kinds, rootKind, exchanges, max, chatter, loop, reason, loopMembers, loopMessages, byMax);
    }

    // An answer to the person after the run means the thread moved on.
    private static bool AnswerFree(GroupThread thread, int last)
    {
        for (var i = last + 1; i < thread.Children.Count; i++)
            if (thread.Children[i].Kind == ThreadChildKind.Answer && !MessageKinds.IsSilent(MessageKinds.Plain(thread.Children[i].Text))) return false;
        return true;
    }

    private static string Cut(string text)
    {
        var line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= SampleChars ? line : line[..(SampleChars - 1)].TrimEnd() + "…";
    }
}

/// <summary>Loops the person said are not loops, kept for the session (and which threads' loop alerts are still raised).</summary>
public sealed class LoopAlerts
{
    private readonly HashSet<(string Group, string Thread)> _dismissed = [];
    private readonly Lock _lock = new();

    public bool IsDismissed(string group, string thread) { lock (_lock) return _dismissed.Contains((group, thread)); }

    public void Dismiss(string group, string thread) { lock (_lock) _dismissed.Add((group, thread)); }

    /// <summary>Threads of a group that loop and weren't dismissed.</summary>
    public IReadOnlyList<(GroupThread Thread, ThreadWatch Watch)> Looping(string group, IReadOnlyList<GroupThread> threads, int? max, int loopAfter) =>
        [.. threads.Select(t => (Thread: t, Watch: ChatterWatch.Analyze(t, max, loopAfter))).Where(p => p.Watch.IsLoop && !IsDismissed(group, p.Thread.Id))];
}

/// <summary>One line the stop request sends: the member and the text as it will arrive.</summary>
public sealed record StopSend(int Member, string Text);

/// <summary>"Ask them to stop": one message to each of the two members' Bot Chats, through the same send as the group's composer.</summary>
public static class LoopStop
{
    public const string Body = "Stop this exchange: it has no new work. End your turn with NO_REPLY; don't reply to this.";

    /// <summary>The sends for a looping thread: exactly its two members, with the group's mark line when the setting is on. None when nothing loops.</summary>
    public static IReadOnlyList<StopSend> Plan(string group, ThreadWatch watch, bool mark) =>
        watch.IsLoop ? [.. watch.LoopMembers.Distinct().Take(2).Select(m => new StopSend(m, GroupBroadcast.ComposeSingle(group, Body, mark)))] : [];
}
