using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Mercury.Core.Groups.Store;

/// <summary>
/// A member's section of a group file's board: the <c>### &lt;member name&gt;</c> heading under <c>## Board</c> and its lines,
/// up to the next <c>###</c>/<c>##</c>/<c>#</c> heading (code fences respected). Names compare case-insensitively.
/// </summary>
public static partial class BoardSections
{
    private static string[] Lines(string text) => text.Replace("\r\n", "\n").Split('\n');

    // [from, to) of the member's section in the lines, or null.
    private static (int From, int To)? Find(string[] lines, string member, out int boardEnd)
    {
        boardEnd = -1;
        var fenced = false;
        var inBoard = false;
        var front = FrontMatterEnd(lines);
        (int From, int To)? found = null;
        var heading = $"### {member.Trim()}";
        for (var i = front; i < lines.Length; i++)
        {
            var t = lines[i].TrimStart();
            if (t.StartsWith("```", StringComparison.Ordinal) || t.StartsWith("~~~", StringComparison.Ordinal)) { fenced = !fenced; continue; }
            if (fenced) continue;
            if (!inBoard)
            {
                if (BoardHeading().IsMatch(lines[i])) inBoard = true;
                continue;
            }
            if (TopHeading().IsMatch(lines[i]))
            {
                if (found is { To: < 0 } open) found = (open.From, i);
                boardEnd = i;
                return found;
            }
            if (SubHeading().IsMatch(lines[i]))
            {
                if (found is { To: < 0 } open) found = (open.From, i);
                if (found is null && lines[i].Trim().Equals(heading, StringComparison.OrdinalIgnoreCase)) found = (i, -1);
            }
        }
        if (!inBoard) return null;
        boardEnd = lines.Length;
        if (found is { To: < 0 } last) found = (last.From, lines.Length);
        return found;
    }

    private static int FrontMatterEnd(string[] lines)
    {
        var start = 0;
        while (start < lines.Length && lines[start].Trim('\uFEFF').Trim().Length == 0) start++;
        if (start >= lines.Length || lines[start].Trim('\uFEFF').TrimEnd() != "---") return 0;
        for (var i = start + 1; i < lines.Length; i++) if (lines[i].TrimEnd() == "---") return i + 1;
        return lines.Length;
    }

    /// <summary>The heading name a member's section goes by in <paramref name="text"/>: its reach, or the <c>name:</c> an older file
    /// gave it when only that heading is there (a section written before members lost their display names).</summary>
    public static string NameIn(string text, GroupMember member)
    {
        if (member.LegacyName is not { Length: > 0 } old || old.Trim().Equals(member.Label, StringComparison.OrdinalIgnoreCase)) return member.Label;
        var lines = Lines(text);
        return Find(lines, member.Label, out _) is null && Find(lines, old, out _) is not null ? old : member.Label;
    }

    /// <summary>The member's section (heading included, trailing blank lines dropped), or null when the board has none.</summary>
    public static string? Section(string text, string member)
    {
        var lines = Lines(text);
        if (Find(lines, member, out _) is not { } at) return null;
        var to = at.To;
        while (to > at.From + 1 && lines[to - 1].Trim().Length == 0) to--;
        return string.Join("\n", lines[at.From..to]);
    }

    /// <summary>The text with the member's section replaced by <paramref name="section"/> (added at the board's end when it has
    /// none; unchanged when the file has no board). Everything else is kept byte for byte, line endings included.</summary>
    public static string Replace(string text, string member, string section)
    {
        var eol = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = Lines(text).ToList();
        var replacement = section.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');
        var at = Find([.. lines], member, out var boardEnd);
        if (at is { } a)
        {
            var to = a.To;
            while (to > a.From + 1 && lines[to - 1].Trim().Length == 0) to--;
            lines.RemoveRange(a.From, to - a.From);
            lines.InsertRange(a.From, replacement);
        }
        else
        {
            if (boardEnd < 0) return text;
            var insert = boardEnd;
            while (insert > 0 && lines[insert - 1].Trim().Length == 0) insert--;
            var add = new List<string> { "" };
            add.AddRange(replacement);
            if (boardEnd < lines.Count && insert == boardEnd) add.Add("");
            lines.InsertRange(insert, add);
        }
        return string.Join(eol, lines);
    }

    /// <summary>A short hash of a section's text (line endings and trailing spaces ignored); empty for none.</summary>
    public static string Hash(string? section)
    {
        if (section is null) return "";
        var norm = string.Join("\n", section.Replace("\r\n", "\n").Split('\n').Select(l => l.TrimEnd())).Trim();
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(norm)))[..16];
    }

    [GeneratedRegex(@"^##\s+Board\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex BoardHeading();

    [GeneratedRegex(@"^#{1,2}\s")]
    private static partial Regex TopHeading();

    [GeneratedRegex(@"^###\s")]
    private static partial Regex SubHeading();
}

/// <summary>A member's copy of the group on its own machine, as the board merge sees it.</summary>
/// <param name="MemberKey">The member's key (<c>profile@machine</c>), as the home meta records board hashes.</param>
public sealed record MirrorBoard(string MemberKey, string MemberName, string MirrorText);

/// <summary>What a merge took: the merged home text and the members whose sections came from their own machines.</summary>
public sealed record BoardMergeResult(string Text, IReadOnlyList<string> Taken)
{
    public bool Changed => Taken.Count > 0;
}

/// <summary>
/// The board merge. Each member's bot edits only its OWN section, in the copy on its OWN machine (the mirror). A member's section
/// is taken from its mirror when it differs from what Mercury last put there (the hash the home's meta recorded for that member)
/// and from the home's own; nothing else of a mirror is ever taken. A member with no recorded hash (its machine never got a
/// copy from the store) is left alone, so a stray old copy can't overwrite the home.
/// </summary>
public static class BoardMerge
{
    public static BoardMergeResult Merge(string homeText, IEnumerable<MirrorBoard> mirrors, IReadOnlyDictionary<string, string> recorded)
    {
        var text = homeText;
        var taken = new List<string>();
        // A group with a task board keeps its work there: Mercury never brings member sections back into its file.
        if (GroupFileParser.Parse(homeText, "group.md").Group?.Board.IsSet == true) return new BoardMergeResult(text, taken);
        foreach (var m in mirrors)
        {
            if (BoardSections.Section(m.MirrorText, m.MemberName) is not { } mine) continue;
            var hash = BoardSections.Hash(mine);
            if (!recorded.TryGetValue(m.MemberKey, out var last) || last == hash) continue;
            if (BoardSections.Hash(BoardSections.Section(text, m.MemberName)) == hash) continue;
            text = BoardSections.Replace(text, m.MemberName, mine);
            taken.Add(m.MemberName);
        }
        return new BoardMergeResult(text, taken);
    }
}
