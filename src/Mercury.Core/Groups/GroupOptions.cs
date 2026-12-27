using System.Text;
using System.Text.RegularExpressions;

namespace Mercury.Core.Groups;

/// <summary>
/// A group's options, kept in its file's front matter (<c>leader</c>, <c>handoff</c>, <c>max_exchanges</c>,
/// <c>needs_approval</c>) and added to each member's rules file as a short generated paragraph so the bots read them. Rules:
/// <c>docs/collab-groups.md</c>.
/// </summary>
/// <param name="Leader">A member's reach, or null for none.</param>
/// <param name="Handoff">Members must hand work that needs another member's tags (another OS, architecture or hardware) to that member.</param>
/// <param name="MaxExchanges">Messages members may trade before checking with the user; null = no limit.</param>
/// <param name="NeedsApproval">Things that wait for the user's say-so (merge, push, release, issue, delete, free text).</param>
public sealed record GroupOptions(string? Leader, bool Handoff, int? MaxExchanges, IReadOnlyList<string> NeedsApproval)
{
    public static GroupOptions None { get; } = new(null, false, null, []);

    /// <summary>The approvals offered as ticks; anything else is free text.</summary>
    public static IReadOnlyList<string> KnownApprovals { get; } = ["merge", "push", "release", "issue", "delete"];

    public bool IsEmpty => string.IsNullOrWhiteSpace(Leader) && !Handoff && MaxExchanges is null && NeedsApproval.Count == 0;

    /// <summary>The same options (a record holding a list compares the list by reference).</summary>
    public bool Same(GroupOptions other) =>
        (Leader ?? "") == (other.Leader ?? "") && Handoff == other.Handoff && MaxExchanges == other.MaxExchanges && NeedsApproval.SequenceEqual(other.NeedsApproval);

    /// <summary>Is <paramref name="leader"/> the member shown as <paramref name="label"/> (its reach)? Case and spaces around don't count.</summary>
    public static bool SameLeader(string label, string? leader) =>
        leader?.Trim() is { Length: > 0 } l && l.Equals(label.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>Typed items (<c>merge, push ,, release</c>) as a clean list: split at commas, trimmed, blanks and repeats dropped.</summary>
    public static IReadOnlyList<string> ParseList(string? text) =>
        [.. (text ?? "").Split(',').Select(t => t.Trim()).Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];

    /// <summary>A positive whole number, else null (blank = no limit).</summary>
    public static int? ParseCount(string? text) => int.TryParse(text?.Trim(), out var n) && n > 0 ? n : null;
}

/// <summary>The rules part of a group's body, and the options paragraph added to each member's rules file.</summary>
public static class GroupRules
{
    /// <summary>The generated paragraph, or "" when no option is set.</summary>
    public static string Block(GroupOptions o)
    {
        if (o.IsEmpty) return "";
        var lines = new List<string> { "## Group options" };
        if (!string.IsNullOrWhiteSpace(o.Leader))
            lines.Add($"- Leader: {o.Leader!.Trim()}. Ask them first about priorities, and tell them when you finish something the others depend on.");
        if (o.Handoff)
            lines.Add("- Hand-off: work that needs another member's tags (another OS, architecture or hardware) goes to that member; never do it yourself.");
        if (o.MaxExchanges is { } n)
            lines.Add($"- Exchanges: after {n} messages traded with other members on one matter, stop and check with the user before going on.");
        if (o.NeedsApproval.Count > 0)
            lines.Add($"- Needs the user's approval first: {string.Join(", ", o.NeedsApproval)}. Wait for their say-so, whoever asks.");
        return string.Join("\n", lines);
    }

    /// <summary>The part of the body a person edits: the text before <c>## Board</c>.</summary>
    public static string Editable(string body) => GroupFileEditor.BeforeBoard(body).Replace("\r\n", "\n").Trim();

    /// <summary>The rules followed by a blank line and the options paragraph; the rules as they are when no option is set.</summary>
    public static string WithOptions(string rules, GroupOptions? o)
    {
        var block = o is null ? "" : Block(o);
        return block.Length == 0 ? rules : rules.TrimEnd() + "\n\n" + block;
    }

    /// <summary>The generated "## Members" section: the member's own reach, every OTHER member's reach with its tags, and the rule to
    /// message by reach only. "" when the group has no other member.</summary>
    public static string MembersBlock(string ownReach, IEnumerable<GroupMember> members)
    {
        var others = members.Where(m => !m.Label.Equals(ownReach.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        if (others.Count == 0) return "";
        var lines = new List<string> { "## Members", $"You are `{ownReach.Trim()}`. The other members:" };
        foreach (var m in others)
            lines.Add(m.Tags.Count == 0 ? $"- `{m.Label}`" : $"- `{m.Label}`: {string.Join(", ", m.Tags)}");
        lines.Add("To message a member, call `agent_message` (or `message_agent` in your Bot Chat) with target set to their reach exactly as listed above (machine/profile). Never use a bare name or the @handle a message was signed with: a bare name can resolve to a stale or wrong agent.");
        return string.Join("\n", lines);
    }

    /// <summary>The rules followed by a blank line and the members section; the rules as they are when it is empty.</summary>
    public static string WithMembers(string rules, string ownReach, IEnumerable<GroupMember> members)
    {
        var block = MembersBlock(ownReach, members);
        return block.Length == 0 ? rules : rules.TrimEnd() + "\n\n" + block;
    }
}
