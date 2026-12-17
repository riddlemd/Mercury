using System.Text.RegularExpressions;

namespace Mercury.Core.Chat;

public enum DiffKind { Context, Add, Remove, Gap }

/// <summary>One drawn diff line: its change, its text without the +/- marker, and its old and new line numbers.</summary>
public sealed record DiffLine(DiffKind Kind, string Text, int? OldNo = null, int? NewNo = null);

/// <summary>
/// A unified diff read for drawing, as the reference client's <c>chat/diff-lines.tsx</c> reads it: the file-header
/// preamble (<c>diff --git</c>, <c>--- a/</c>, <c>+++ b/</c>, Hermes's <c>a → b</c> line) is dropped since the step
/// already names the file, each <c>@@</c> hunk sets the line numbers, and hunks are parted by a gap line.
/// </summary>
public static partial class Diff
{
    private static readonly string[] s_headerPrefixes = ["diff --git", "index ", "--- ", "+++ ", "similarity ", "rename ", "new file", "deleted file"];

    [GeneratedRegex(@"^@@ -(\d+)(?:,\d+)? \+(\d+)(?:,\d+)? @@")]
    private static partial Regex HunkHeader();

    [GeneratedRegex(@"^\s*┊\s*review diff\s*\n", RegexOptions.IgnoreCase)]
    private static partial Regex ReviewChrome();

    /// <summary>The gateway's rendered edit preview without its terminal colours and "┊ review diff" banner.</summary>
    public static string Clean(string? rendered) =>
        string.IsNullOrWhiteSpace(rendered) ? "" : ReviewChrome().Replace(string.Concat(Ansi.Parse(rendered).Select(s => s.Text)), "").Trim('\n');

    public static IReadOnlyList<DiffLine> Parse(string diff)
    {
        var lines = Clean(diff).Replace("\r\n", "\n").Split('\n');
        var output = new List<DiffLine>();
        if (!lines.Any(l => HunkHeader().IsMatch(l)))
            // Not hunked (a bare +/- listing): draw its lines as they are, without the file-header preamble.
            return [.. lines.Where(l => l.Length > 0 && !IsHeader(l)).Select(l => new DiffLine(KindOf(l), Unmark(l)))];
        // Lines before the first hunk are the preamble that names the file, which the step already does.
        int? oldNo = null, newNo = null;
        foreach (var line in lines)
        {
            if (HunkHeader().Match(line) is { Success: true } hunk)
            {
                if (output.Count > 0) output.Add(new DiffLine(DiffKind.Gap, ""));
                oldNo = int.Parse(hunk.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                newNo = int.Parse(hunk.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
                continue;
            }
            // Outside a hunk, and a "\ No newline at end of file" note, carry nothing.
            if (oldNo is null || line.StartsWith('\\')) continue;
            var kind = KindOf(line);
            output.Add(kind switch
            {
                DiffKind.Add => new DiffLine(kind, Unmark(line), NewNo: newNo++),
                DiffKind.Remove => new DiffLine(kind, Unmark(line), OldNo: oldNo++),
                _ => new DiffLine(kind, Unmark(line), oldNo++, newNo++),
            });
        }
        return output;
    }

    /// <summary>A replacement drawn as a diff when the gateway sent none (still running, or stored without one).</summary>
    public static IReadOnlyList<DiffLine> Replacement(string? oldText, string? newText)
    {
        var removed = Split(oldText).Select(l => new DiffLine(DiffKind.Remove, l));
        var added = Split(newText).Select(l => new DiffLine(DiffKind.Add, l));
        return [.. removed, .. added];
    }

    /// <summary>A whole new file as added lines.</summary>
    public static IReadOnlyList<DiffLine> Created(string? content) =>
        [.. Split(content).Select((l, i) => new DiffLine(DiffKind.Add, l, NewNo: i + 1))];

    public static (int Added, int Removed) Stats(IReadOnlyList<DiffLine> lines) =>
        (lines.Count(l => l.Kind == DiffKind.Add), lines.Count(l => l.Kind == DiffKind.Remove));

    private static IEnumerable<string> Split(string? text) =>
        string.IsNullOrEmpty(text) ? [] : text.Replace("\r\n", "\n").TrimEnd('\n').Split('\n');

    // Inside a hunk every +/- line is a change, even one whose text starts "++" or "--": the headers never get here.
    private static DiffKind KindOf(string line) =>
        line.StartsWith('+') ? DiffKind.Add : line.StartsWith('-') ? DiffKind.Remove : DiffKind.Context;

    // The +/-/space gutter goes; the change reads by colour, and indentation stays.
    private static string Unmark(string line) => KindOf(line) != DiffKind.Context || line.StartsWith(' ') ? line[1..] : line;

    private static bool IsHeader(string line) => s_headerPrefixes.Any(p => line.StartsWith(p, StringComparison.Ordinal)) || IsArrowHeader(line);

    private static bool IsArrowHeader(string line)
    {
        var t = line.Trim();
        return t.Contains('→') && !t.StartsWith('+') && !t.StartsWith('-') && !t.StartsWith('@') && !t.EndsWith('→');
    }
}
