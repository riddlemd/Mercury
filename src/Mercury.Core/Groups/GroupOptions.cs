using System.Text;
using System.Text.RegularExpressions;

namespace Mercury.Core.Groups;

/// <summary>
/// A group's options, kept in its file's front matter (<c>leader</c>, <c>handoff</c>, <c>max_exchanges</c>,
/// <c>needs_approval</c>) and written into the rules as a short generated block so the bots read them. Rules:
/// <c>docs/collab-groups.md</c>.
/// </summary>
/// <param name="Leader">A member's reach, or null for none (an older file's member name is read as that member's reach).</param>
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

/// <summary>The rules part of a group's body: the text people edit, and the generated options block after it.</summary>
public static class GroupRules
{
    public const string OptionsOpen = "<!-- collab-options -->";
    public const string OptionsClose = "<!-- /collab-options -->";

    /// <summary>The generated block (markers included), or "" when no option is set.</summary>
    public static string Block(GroupOptions o)
    {
        if (o.IsEmpty) return "";
        var lines = new List<string> { OptionsOpen, "## Group options" };
        if (!string.IsNullOrWhiteSpace(o.Leader))
            lines.Add($"- Leader: {o.Leader!.Trim()}. Ask them first about priorities, and tell them when you finish something the others depend on.");
        if (o.Handoff)
            lines.Add("- Hand-off: work that needs another member's tags (another OS, architecture or hardware) goes to that member; never do it yourself.");
        if (o.MaxExchanges is { } n)
            lines.Add($"- Exchanges: after {n} messages traded with other members on one matter, stop and check with the user before going on.");
        if (o.NeedsApproval.Count > 0)
            lines.Add($"- Needs the user's approval first: {string.Join(", ", o.NeedsApproval)}. Wait for their say-so, whoever asks.");
        lines.Add(OptionsClose);
        return string.Join("\n", lines);
    }

    /// <summary>The rules with an existing generated block rewritten in place for <paramref name="o"/> (an older file's block can still
    /// name a leader by a member's old display name); rules without a block are returned as they are.</summary>
    public static string Refresh(string rules, GroupOptions o)
    {
        var open = rules.IndexOf(OptionsOpen, StringComparison.Ordinal);
        if (open < 0) return rules;
        var close = rules.IndexOf(OptionsClose, open, StringComparison.Ordinal);
        if (close < 0) return rules;
        var block = Block(o);
        // No option left: the block goes with the blank lines around it.
        if (block.Length == 0) return Strip(rules);
        return rules[..open] + block + rules[(close + OptionsClose.Length)..];
    }

    /// <summary>The rules without the generated block and the blank lines around it.</summary>
    public static string Strip(string rules)
    {
        var text = rules.Replace("\r\n", "\n");
        var open = text.IndexOf(OptionsOpen, StringComparison.Ordinal);
        if (open < 0) return text.Trim();
        var close = text.IndexOf(OptionsClose, open, StringComparison.Ordinal);
        if (close < 0) return text.Trim();
        var end = close + OptionsClose.Length;
        return (text[..open].TrimEnd() + "\n\n" + text[end..].TrimStart()).Trim();
    }

    /// <summary>The part of the body a person edits: the text before <c>## Board</c>, minus the generated block.</summary>
    public static string Editable(string body) => Strip(GroupFileEditor.BeforeBoard(body));

    /// <summary>Edited rules followed by the generated block for these options.</summary>
    public static string Compose(string editable, GroupOptions o)
    {
        var rules = Strip(editable);
        var block = Block(o);
        return block.Length == 0 ? rules : rules.Length == 0 ? block : rules + "\n\n" + block;
    }
}
