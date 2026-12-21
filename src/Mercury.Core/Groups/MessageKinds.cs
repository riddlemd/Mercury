using System.Text.RegularExpressions;

namespace Mercury.Core.Groups;

/// <summary>What a bot-to-bot message is for.</summary>
public enum MessageKind { Request, Result, Blocker, Ack }

/// <summary>A message's kind with the short reason it was given (shown on hover: the label is a guess from the text alone).</summary>
public sealed record KindVerdict(MessageKind Kind, string Why)
{
    public string Label => Kind switch { MessageKind.Request => "Request", MessageKind.Result => "Result", MessageKind.Blocker => "Blocker", _ => "Ack" };

    public string Css => Kind switch { MessageKind.Request => "k-req", MessageKind.Result => "k-res", MessageKind.Blocker => "k-blk", _ => "k-ack" };
}

/// <summary>
/// Labels a letter between members Request, Result, Blocker or Ack from its text alone (no model, deterministic). An Ack is short
/// and carries no request, result or blocker (thanks, agreement, a sign-off), or nearly repeats the message before it.
/// A silent turn (<c>NO_REPLY</c>, <c>[SILENT]</c>) is not a message and gets no label. Rules: <c>docs/collab-groups.md</c> § Conversation.
/// </summary>
public static partial class MessageKinds
{
    /// <summary>A message this short (after the stamp and prefix are stripped) with no work in it is an Ack.</summary>
    public const int AckMaxChars = 200;

    [GeneratedRegex(@"^\W*(NO_REPLY|\[SILENT\])\W*$", RegexOptions.IgnoreCase)]
    private static partial Regex SilentText();

    [GeneratedRegex(@"^\s*Message from 🤖[^:\n]*:\s*")]
    private static partial Regex Stamp();

    [GeneratedRegex(@"^\s*\[(?:Via |To all members|From )[^\]\n]*\]\s*")]
    private static partial Regex Prefix();

    [GeneratedRegex(@"```")]
    private static partial Regex CodeBlock();

    [GeneratedRegex(@"\b\d+\s*(?:/\s*\d+\s*)?(?:pass(?:ed|es|ing)?|fail(?:ed|s|ing|ures?)?)\b|\b(?:pass(?:ed)?|fail(?:ed|ures?)?)\s*[:=]?\s*\d+\b", RegexOptions.IgnoreCase)]
    private static partial Regex Verdicts();

    [GeneratedRegex(@"\b(?:blocked|can'?t|can’t|cannot|unable to|waiting (?:on|for)|stuck|failed to|auth(?:entication)? failed|permission denied|timed out)\b|\b(?<!\b0 )(?<!\bno )(?<!\bzero )errors?\b", RegexOptions.IgnoreCase)]
    private static partial Regex Blockers();

    [GeneratedRegex(@"\bplease\s+(?:run|check|build|send|review|merge|push|pull|test|verify|fix|update|look|take|confirm|reply|resend|open|rebase|retry|try|add|remove|revert|tell|ask|make|start|stop|do|share|post|investigate)\b|\b(?:can|could|would|will) you\b|\bI need you to\b|\bneed you to\b|\?", RegexOptions.IgnoreCase)]
    private static partial Regex StrongRequests();

    [GeneratedRegex(@"(?:^|[.!\n;]\s*)(?:run|check|build|send|review|merge|push|pull|test|verify|fix|update|look|take|confirm|reply|resend|open|rebase|retry|try|add|remove|delete|revert|tell|ask|make|start|stop|investigate|share|post)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Imperatives();

    [GeneratedRegex(@"\b[0-9a-f]{7,40}\b|(?:^|\s)(?:~|\.{1,2})?/[\w.-]+(?:/[\w.@-]+)+|\b[\w-]+\.(?:cs|md|json|razor|css|js|ts|py|png|log|yml|yaml|csproj|sln)\b|\b\d{2,}\b|^\s*(?:[-*•]|\d+[.)])\s+\S+.*\n\s*(?:[-*•]|\d+[.)])\s+\S+", RegexOptions.IgnoreCase | RegexOptions.Multiline)]
    private static partial Regex WeakResults();

    [GeneratedRegex(@"\b(?:thanks?|thank you|thx|ty|cheers|got it|will do|sounds good|sounds great|agreed|roger|ack(?:nowledged)?|noted|understood|makes sense|no worries|you'?re welcome|you’re welcome|np|ok(?:ay)?|great|perfect|awesome|nice|lgtm|good to go|closing (?:this )?(?:out|up)|signing off|talk (?:later|soon)|all set|done here|will review|appreciate)\b|(?:^|\s)(?:👍|🙏|✅|🎉|👌|💯|🫡)", RegexOptions.IgnoreCase)]
    private static partial Regex AckPhrases();

    /// <summary>A silent turn: the whole text is <c>NO_REPLY</c> or <c>[SILENT]</c>. Not a message.</summary>
    public static bool IsSilent(string? text) => string.IsNullOrWhiteSpace(text) || SilentText().IsMatch(text.Trim());

    /// <summary>The text without the <c>Message from 🤖 …:</c> stamp and a leading <c>[Via … group]</c>, <c>[To all members …]</c> or <c>[From … via … group]</c> line.</summary>
    public static string Plain(string? text)
    {
        var t = text ?? "";
        t = Stamp().Replace(t, "", 1);
        t = Prefix().Replace(t, "", 1);
        return t.Trim();
    }

    /// <summary>The kind of <paramref name="text"/>, or null for a silent turn. <paramref name="previous"/> is the message before it between the same two members.</summary>
    public static KindVerdict? Classify(string? text, string? previous = null)
    {
        if (IsSilent(Plain(text))) return null;
        var t = Plain(text);

        if (previous is not null && !IsSilent(Plain(previous)) && NearDuplicate(t, Plain(previous)))
            return new(MessageKind.Ack, "Nearly the same as the message before it");

        var asked = StrongRequests().Match(t);
        if (asked.Success)
            return new(MessageKind.Request, asked.Value == "?" ? "Asks a question" : $"Asks for work: “{asked.Value.Trim()}”");

        var blocked = Blockers().Match(t);
        if (blocked.Success) return new(MessageKind.Blocker, $"Says work is stuck: “{blocked.Value.Trim()}”");

        if (CodeBlock().IsMatch(t)) return new(MessageKind.Result, "Carries a code block");
        var verdict = Verdicts().Match(t);
        if (verdict.Success) return new(MessageKind.Result, $"Reports numbers with pass/fail: “{verdict.Value.Trim()}”");

        var order = Imperatives().Match(t);
        if (order.Success) return new(MessageKind.Request, $"Asks for work: starts with “{order.Value.Trim(' ', '.', '!', ';', ':', '\n')}”");

        var short_ = t.Length < AckMaxChars;
        if (short_ && AckPhrases().IsMatch(t)) return new(MessageKind.Ack, "Short thanks, agreement or sign-off with no work in it");

        var finding = WeakResults().Match(t);
        if (finding.Success) return new(MessageKind.Result, $"Carries findings: “{finding.Value.Trim()}”");

        if (short_) return new(MessageKind.Ack, t.Any(char.IsLetterOrDigit) ? "Short, with no request, result or blocker" : "Only an emoji or a mark: nothing to act on");
        return new(MessageKind.Result, "Long message: treated as new information");
    }

    /// <summary>Same words, or nearly (at least 80 % of the words shared, in messages of three words or more).</summary>
    public static bool NearDuplicate(string a, string b)
    {
        var x = Words(a);
        var y = Words(b);
        if (x.Count == 0 || y.Count == 0) return false;
        if (x.SequenceEqual(y)) return true;
        var left = new HashSet<string>(x);
        var right = new HashSet<string>(y);
        if (left.Count < 3 || right.Count < 3) return false;
        var shared = left.Intersect(right).Count();
        return shared >= 0.8 * left.Union(right).Count();
    }

    private static List<string> Words(string text) =>
        [.. Regex.Matches(text.ToLowerInvariant(), @"[\p{L}\p{N}]+").Select(m => m.Value)];
}
