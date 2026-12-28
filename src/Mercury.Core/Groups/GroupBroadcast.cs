using Mercury.Core.Chat;

namespace Mercury.Core.Groups;

/// <summary>How one member's copy of an all-members send went.</summary>
public enum OutcomeKind { Sending, Sent, Skipped, Failed }

/// <summary>One member's outcome; <see cref="Reason"/> says why for Skipped (offline) and Failed (the error).</summary>
public sealed record MemberOutcome(OutcomeKind Kind, string? Reason = null);

/// <summary>
/// One send to all members as the person made it: the exact text that went into each Bot Chat (prefix included) and, per
/// member in file order, what happened. Kept in memory for the session; the Bot Chats alone rebuild the card after a restart.
/// </summary>
public sealed record BroadcastRecord(string Id, DateTimeOffset At, string Sent, IReadOnlyList<MemberOutcome> Outcomes)
{
    /// <summary>Set when the send went to one member only: that member's index (the other outcomes are not part of it).</summary>
    public int? Single { get; init; }

    public string Shown => GroupBroadcast.Plain(Sent);

    /// <summary>One line for the composer after a send: who was skipped (and why) and whose send failed. Null when all went.</summary>
    public string? Note(IReadOnlyList<MemberView> members)
    {
        string Who(int i) => i < members.Count ? members[i].Member.Label : "?";
        var skipped = Outcomes.Select((o, i) => (o, i)).Where(p => p.o.Kind == OutcomeKind.Skipped).Select(p => $"{Who(p.i)} ({p.o.Reason})").ToList();
        var failed = Outcomes.Select((o, i) => (o, i)).Where(p => p.o.Kind == OutcomeKind.Failed).Select(p => $"{Who(p.i)} ({p.o.Reason})").ToList();
        var parts = new List<string>();
        if (skipped.Count > 0) parts.Add($"Not sent to {string.Join(", ", skipped)}.");
        if (failed.Count > 0) parts.Add($"Failed for {string.Join(", ", failed)}.");
        return parts.Count == 0 ? null : string.Join(' ', parts);
    }

    /// <summary>Names of the members that were skipped.</summary>
    public IReadOnlyList<string> SkippedNames(IReadOnlyList<MemberView> members) =>
        [.. Outcomes.Select((o, i) => (o, i)).Where(p => p.o.Kind == OutcomeKind.Skipped && p.i < members.Count).Select(p => members[p.i].Member.Label)];
}

/// <summary>A choice in the composer's "Message" list.</summary>
public sealed record ComposerChoice(string Key, string Label, bool Enabled);

/// <summary>Sending one message to every online member, and the wording that marks it as group-wide.</summary>
public static class GroupBroadcast
{
    /// <summary>The composer's key for "All members".</summary>
    public const string AllKey = "*";

    public static string Prefix(string group) => $"[To all members of {group}]";

    /// <summary>What goes into each Bot Chat: the text, with the group-wide line first when <paramref name="mark"/>.</summary>
    public static string Compose(string group, string text, bool mark) => mark ? $"{Prefix(group)}\n{text.Trim()}" : text.Trim();

    /// <summary>The line that opens a message sent to one member from the group's composer.</summary>
    public static string ViaPrefix(string group) => $"[Via {group} group]";

    /// <summary>What goes into the one member's Bot Chat: the text, with the "via the group" line first when <paramref name="mark"/>.</summary>
    public static string ComposeSingle(string group, string text, bool mark) => mark ? $"{ViaPrefix(group)}\n{text.Trim()}" : text.Trim();

    /// <summary>The text without a leading group line (all members or via the group).</summary>
    public static string Plain(string text)
    {
        var t = text.TrimStart();
        var all = t.StartsWith("[To all members of ", StringComparison.Ordinal);
        var via = t.StartsWith("[Via ", StringComparison.Ordinal);
        if (!all && !via) return text.Trim();
        var end = t.IndexOf(']');
        if (end < 0) return text.Trim();
        // The via line is "[Via <name> group]" alone on its line; anything else that opens with "[Via " is the person's own text.
        if (via && (!t[..end].EndsWith(" group", StringComparison.Ordinal) || t.IndexOf('\n') is var nl && nl >= 0 && nl < end)) return text.Trim();
        return t[(end + 1)..].Trim();
    }

    internal static bool IsMarked(string text, string group) => text.TrimStart().StartsWith(Prefix(group), StringComparison.Ordinal);

    internal static bool IsVia(string text, string group) => text.TrimStart().StartsWith(ViaPrefix(group), StringComparison.Ordinal);

    /// <summary>
    /// Sends to ONE member (index <paramref name="index"/>) through <paramref name="send"/>; the record is a single-member send
    /// (<see cref="BroadcastRecord.Single"/>) so the conversation can start a thread from it. A send that fails or throws is Failed.
    /// </summary>
    public static async Task<BroadcastRecord> SendOneAsync(string group, IReadOnlyList<MemberView> members, int index, string text, bool mark,
        Func<MemberView, string, Task<string?>> send, DateTimeOffset now, Action<BroadcastRecord>? progress = null)
    {
        var sent = ComposeSingle(group, text, mark);
        var outcomes = members.Select((_, i) => new MemberOutcome(i == index ? OutcomeKind.Sending : OutcomeKind.Skipped, i == index ? null : "not addressed")).ToArray();
        var record = new BroadcastRecord(Guid.NewGuid().ToString("N"), now, sent, outcomes) { Single = index };
        progress?.Invoke(record with { Outcomes = [.. outcomes] });
        try
        {
            var why = await send(members[index], sent).ConfigureAwait(false);
            outcomes[index] = why is null ? new MemberOutcome(OutcomeKind.Sent) : new MemberOutcome(OutcomeKind.Failed, why);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            outcomes[index] = new MemberOutcome(OutcomeKind.Failed, e.Message);
        }
        return record with { Outcomes = [.. outcomes] };
    }

    /// <summary>Why this text can't go to all members now, or null.</summary>
    public static string? CannotSend(IReadOnlyList<MemberView> members, string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "Write a message first.";
        if (members.Count == 0) return "This group has no members.";
        return members.Any(m => m.Online) ? null : "No member is online: nothing was sent.";
    }

    /// <summary>
    /// Sends to every online member at the same time through <paramref name="send"/> (the existing one-member send; it returns why
    /// it didn't send, or null). Members that aren't online are skipped with their state; a send that fails or throws is Failed
    /// with its error. <paramref name="progress"/> sees the record each time an outcome changes. Nothing is sent when no member is online.
    /// </summary>
    public static async Task<BroadcastRecord> SendAsync(string group, IReadOnlyList<MemberView> members, string text, bool mark,
        Func<MemberView, string, Task<string?>> send, DateTimeOffset now, Action<BroadcastRecord>? progress = null)
    {
        var sent = Compose(group, text, mark);
        var outcomes = members.Select(m => m.Online ? new MemberOutcome(OutcomeKind.Sending) : new MemberOutcome(OutcomeKind.Skipped, m.StateText)).ToArray();
        var gate = new Lock();
        var record = new BroadcastRecord(Guid.NewGuid().ToString("N"), now, sent, outcomes);
        if (!members.Any(m => m.Online)) return record;

        BroadcastRecord Snapshot() => record with { Outcomes = [.. outcomes] };
        progress?.Invoke(Snapshot());
        await Task.WhenAll(members.Select(async (member, i) =>
        {
            if (!member.Online) return;
            MemberOutcome result;
            try
            {
                var why = await send(member, sent).ConfigureAwait(false);
                result = why is null ? new MemberOutcome(OutcomeKind.Sent) : new MemberOutcome(OutcomeKind.Failed, why);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                result = new MemberOutcome(OutcomeKind.Failed, e.Message);
            }
            BroadcastRecord shot;
            lock (gate) { outcomes[i] = result; shot = Snapshot(); }
            progress?.Invoke(shot);
        })).ConfigureAwait(false);
        lock (gate) return Snapshot();
    }
}
