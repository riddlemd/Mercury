using System.Text.RegularExpressions;
using Mercury.Core.Groups.Board;

namespace Mercury.Core.Groups;

public static partial class GroupFileEditor
{
    public const string BoardKey = "task_board";

    /// <summary>The text with the group's task board set as a <c>task_board:</c> block in the front matter (none removes it).
    /// Only that block changes; the same board leaves the text exactly as it was. Tokens are never written.</summary>
    public static string SetBoard(string text, BoardConfig board)
    {
        var before = ReadFile(text);
        var b = board.Normalized();
        if (before.Board.Same(b)) return text;
        var doc = new Doc(text);
        doc.SetBlock(BoardKey, b.Kind == BoardKind.None ? null : BoardLines(b));
        var result = doc.Text();
        var after = ReadFile(result);
        if (!after.Board.Same(b) || after.Members.Count != before.Members.Count || !after.Options.Same(before.Options) || after.Body != before.Body)
            throw new GroupEditException("The group file couldn't be updated safely; edit it by hand.");
        return result;
    }

    // The block's lines under the key, indented two spaces (users four), in a fixed order.
    private static List<string> BoardLines(BoardConfig b)
    {
        var lines = new List<string> { $"  kind: {BoardConfig.KindKey(b.Kind)}", $"  url: {Scalar(b.Url)}" };
        if (b.Project is { } project) lines.Add($"  project: {Scalar(project)}");
        lines.Add($"  every: {b.EveryMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture)}");
        if (b.Users.Count > 0)
        {
            lines.Add("  users:");
            foreach (var (member, user) in b.Users.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)) lines.Add($"    {Scalar(member)}: {Scalar(user)}");
        }
        return lines;
    }

    private sealed partial class Doc
    {
        // Sets a top-level key to a block (the key line, then these lines under it); null removes the key and its lines.
        // The block takes the old key's place; a new one goes just above members:.
        public void SetBlock(string key, IReadOnlyList<string>? lines)
        {
            var at = -1;
            for (var i = Open + 1; i < Close && at < 0; i++)
                if (Indent(Lines[i]) == 0 && Regex.IsMatch(Content(Lines[i]), $@"^{Regex.Escape(key)}\s*:", RegexOptions.IgnoreCase)) at = i;
            var insertAt = at;
            if (at >= 0)
            {
                var end = at;
                for (var j = at + 1; j < Close; j++)
                {
                    if (Blank(Lines[j]) || CommentOnly(Lines[j])) continue;
                    if (Indent(Lines[j]) > 0 || Dash(Lines[j])) end = j; else break;
                }
                Lines.RemoveRange(at, end - at + 1);
            }
            if (lines is null) return;
            // A new block goes just above members: (always there: the parser refuses a file without it).
            if (insertAt < 0)
                for (var i = Open + 1; i < Close && insertAt < 0; i++)
                    if (Indent(Lines[i]) == 0 && Regex.IsMatch(Content(Lines[i]), @"^members\s*:", RegexOptions.IgnoreCase)) insertAt = i;
            Lines.InsertRange(insertAt, [$"{key}:{Eol}", .. lines.Select(l => l + Eol)]);
        }
    }
}
