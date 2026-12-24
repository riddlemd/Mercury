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

    /// <summary>As <see cref="SetBoard"/>, and when the group changes mode (a board set where there was none, or removed) also rewrites
    /// the file for the new mode: the track-your-work bullet in the rules (any bullet starting like the template's or the task-board
    /// one, whole line), the body of <c>## Board</c> (up to its first <c>###</c> or <c>##</c> heading), and the member sections and
    /// Hand-offs log. To a task board: empty sections and an empty log (a heading and only blank lines or comments) are removed, the
    /// others are kept, moved under one read-only <see cref="BoardModeText.OldNotesHeading"/>. Back to the file: an empty section for
    /// each member and the log are recreated. Refused when the Board text has a code fence that never closes (its end can't be found
    /// without eating the notes below).</summary>
    public static string SetBoardMode(string text, BoardConfig board)
    {
        var before = ReadFile(text);
        var target = board.Normalized();
        var result = SetBoard(text, target);
        // A file put on a board before modes existed keeps the file mode's parts; on its next save it gets the full rewrite. A file
        // already converted is left as it is, so hand edits to its Board text survive.
        if (before.Board.IsSet == target.IsSet && !(target.IsSet && HasFileModeParts(result))) return result;
        var doc = new Doc(result);
        var rewrite = doc.ApplyBoardMode(target.IsSet, [.. ReadFile(result).Members.Select(m => SingleLine(Store.BoardSections.NameIn(result, m)))]);
        return rewrite.Any ? doc.Text() : result;
    }

    /// <summary>What <see cref="SetBoardMode"/> would rewrite for this board, worded for the confirm; empty when the group stays in file mode
    /// same, or the file has nothing to change (or can't be read: saving reports that).</summary>
    public static IReadOnlyList<string> BoardModeChanges(string text, BoardConfig board)
    {
        try
        {
            var target = board.Normalized();
            var file = ReadFile(text);
            if (file.Board.IsSet == target.IsSet && !(target.IsSet && HasFileModeParts(text))) return [];
            var r = new Doc(text).ApplyBoardMode(target.IsSet, [.. file.Members.Select(m => SingleLine(Store.BoardSections.NameIn(text, m)))]);
            var changes = new List<string>();
            if (r.Track) changes.Add(target.IsSet ? "Rules: track-your-work line → task board" : "Rules: track-your-work line → group file");
            if (r.Text) changes.Add(target.IsSet ? "Board section text → column workflow" : "Board section text → per-member sections");
            if (r.Removed) changes.Add("Empty member sections and Hand-offs log → removed");
            if (r.Moved) changes.Add("Notes in member sections and Hand-offs → moved under “Old notes” (read-only)");
            if (r.Recreated) changes.Add("Member sections and Hand-offs log → recreated (empty)");
            return changes;
        }
        catch (GroupEditException)
        {
            return [];
        }
    }

    // Whether a file still has the file mode's parts below its Board heading: a ### member section (outside the old notes) or a
    // Hand-offs log.
    private static bool HasFileModeParts(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        // The same heading and fence rules as the editor's own Board lookup, so both agree on where the section starts.
        var board = -1;
        var fenced = false;
        for (var i = 0; i < lines.Length && board < 0; i++)
        {
            if (Doc.IsFence(lines[i])) { fenced = !fenced; continue; }
            if (!fenced && Doc.BoardHeading().IsMatch(lines[i])) board = i;
        }
        if (board < 0) return false;
        fenced = false;
        var inOld = false;
        for (var i = board + 1; i < lines.Length; i++)
        {
            if (Doc.IsFence(lines[i])) { fenced = !fenced; continue; }
            if (fenced) continue;
            if (Regex.IsMatch(lines[i], @"^##\s+Hand-offs\s*$", RegexOptions.IgnoreCase)) return true;
            if (lines[i].TrimEnd() == BoardModeText.OldNotesHeading) { inOld = true; continue; }
            if (Regex.IsMatch(lines[i], @"^##\s")) inOld = false;
            if (!inOld && Regex.IsMatch(lines[i], @"^###\s")) return true;
        }
        return false;
    }

    /// <summary>What a mode rewrite changed in the file.</summary>
    private readonly record struct ModeRewrite(bool Track, bool Text, bool Removed, bool Moved, bool Recreated)
    {
        public bool Any => Track || Text || Removed || Moved || Recreated;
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
        /// <summary>Rewrites the file for the mode, in place (see <see cref="SetBoardMode"/>).</summary>
        public ModeRewrite ApplyBoardMode(bool taskBoard, IReadOnlyList<string> members)
        {
            var (board, end) = BoardSection();
            var bullet = BoardModeText.TrackRule(taskBoard);
            var track = false;
            for (var i = Close + 1; i < (board >= 0 ? board : Lines.Count); i++)
            {
                var content = Content(Lines[i]);
                if (!BoardModeText.IsTrackRule(content) || content == bullet) continue;
                Lines[i] = bullet + Lines[i][content.Length..];
                track = true;
            }
            if (board < 0) return new(track, false, false, false, false);

            // The Board text runs to the first ### or ## heading (outside a code fence), else to the end.
            var to = Lines.Count;
            var fenced = false;
            for (var i = board + 1; i < Lines.Count && to == Lines.Count; i++)
            {
                var content = Content(Lines[i]);
                if (IsFence(content)) { fenced = !fenced; continue; }
                if (!fenced && UpToSubHeading().IsMatch(content)) to = i;
            }
            // A code fence left open in the Board text would swallow the member notes and the log below it: the text can't be delimited.
            if (fenced) throw new GroupEditException("The group file couldn't be updated safely; edit it by hand.");

            return taskBoard ? ToTaskBoard(board, to, end, track) : ToFile(board, to, members, track);
        }

        internal static bool IsFence(string content) => content.TrimStart().StartsWith("```", StringComparison.Ordinal) || content.TrimStart().StartsWith("~~~", StringComparison.Ordinal);

        // The line of the first heading matching the pattern from a line on (outside code fences), or -1; and where its section ends.
        private int FindHeading(string pattern, int from)
        {
            var fenced = false;
            for (var i = from; i < Lines.Count; i++)
            {
                var content = Content(Lines[i]);
                if (IsFence(content)) { fenced = !fenced; continue; }
                if (!fenced && Regex.IsMatch(content, pattern, RegexOptions.IgnoreCase)) return i;
            }
            return -1;
        }

        private int SectionEnd(int heading, string stopPattern)
        {
            var fenced = false;
            for (var i = heading + 1; i < Lines.Count; i++)
            {
                var content = Content(Lines[i]);
                if (IsFence(content)) { fenced = !fenced; continue; }
                if (!fenced && Regex.IsMatch(content, stopPattern)) return i;
            }
            return Lines.Count;
        }

        // A section is empty when, under its heading, there are only blank lines and HTML comments.
        private bool EmptySection(int from, int to) =>
            Regex.Replace(string.Join("\n", Enumerable.Range(from, to - from).Select(i => Content(Lines[i]))), "<!--.*?-->", "", RegexOptions.Singleline).Trim().Length == 0;

        private List<string> Trimmed(int from, int to)
        {
            while (to > from + 1 && Blank(Lines[to - 1])) to--;
            return [.. Enumerable.Range(from, to - from).Select(i => Content(Lines[i]))];
        }

        private ModeRewrite ToTaskBoard(int board, int to, int end, bool track)
        {
            // The member sections under the Board text, and the Hand-offs log after it: empty ones go, the others are moved.
            var kept = new List<List<string>>();
            var removed = false;
            for (var i = to; i < end;)
            {
                var next = i + 1;
                while (next < end && !Regex.IsMatch(Content(Lines[next]), @"^###\s")) next++;
                if (EmptySection(i + 1, next)) removed = true; else kept.Add(Trimmed(i, next));
                i = next;
            }
            var log = FindHeading(@"^##\s+Hand-offs\s*$", end);
            var logEnd = log < 0 ? -1 : SectionEnd(log, @"^#{1,2}\s");
            if (log >= 0)
            {
                if (EmptySection(log + 1, logEnd)) removed = true;
                else
                {
                    var lines = Trimmed(log, logEnd);
                    lines[0] = "### Hand-offs";
                    kept.Add(lines);
                }
            }
            var old = FindHeading("^" + Regex.Escape(BoardModeText.OldNotesHeading) + @"\s*$", end);
            var oldEnd = old < 0 ? -1 : SectionEnd(old, @"^#{1,2}\s");
            var moved = kept.Count > 0;
            var text = BoardModeText.BoardBody(taskBoard: true, oldNotes: moved || old >= 0);
            var current = string.Join("\n", Enumerable.Range(board + 1, to - board - 1).Select(i => Content(Lines[i]))).Trim();
            var textChanged = current != text.Trim();
            if (!textChanged && !removed && !moved) return new(track, false, false, false, false);

            var block = new List<string>();
            foreach (var section in kept) { if (block.Count > 0) block.Add(""); block.AddRange(section); }

            // Edits from the bottom of the file up (so earlier line numbers stay true): the log and the old-notes section in
            // whichever order they lie, then the Board region.
            void DropLog()
            {
                if (log < 0) return;
                var from = log;
                if (logEnd == Lines.Count) while (from > end && Blank(Lines[from - 1])) from--;
                Lines.RemoveRange(from, logEnd - from);
            }
            void AddToOld()
            {
                if (old < 0 || !moved) return;
                var at = Math.Min(oldEnd, Lines.Count);
                while (at > old + 1 && Blank(Lines[at - 1])) at--;
                Lines.InsertRange(at, new[] { Eol }.Concat(block.Select(l => l + Eol)));
            }
            if (old > log) { AddToOld(); DropLog(); } else { DropLog(); AddToOld(); }
            var fresh = text.Split('\n').Select(l => l + Eol).ToList();
            if (old < 0 && moved) { fresh.Add(Eol); fresh.Add(BoardModeText.OldNotesHeading + Eol); fresh.Add(Eol); fresh.AddRange(block.Select(l => l + Eol)); }
            var follows = end < Lines.Count;
            if (follows) fresh.Add(Eol);
            if (!Terminated(board)) Lines[board] += Eol;
            Lines.RemoveRange(board + 1, end - board - 1);
            Lines.InsertRange(board + 1, fresh);
            return new(track, textChanged, removed, moved, false);
        }

        private ModeRewrite ToFile(int board, int to, IReadOnlyList<string> members, bool track)
        {
            var text = BoardModeText.BoardBody(taskBoard: false, oldNotes: false);
            var current = string.Join("\n", Enumerable.Range(board + 1, to - board - 1).Select(i => Content(Lines[i]))).Trim();
            var textChanged = current != text.Trim();
            if (textChanged)
            {
                var fresh = text.Split('\n').Select(l => l + Eol).ToList();
                if (to < Lines.Count) fresh.Add(Eol);
                if (!Terminated(board)) Lines[board] += Eol;
                Lines.RemoveRange(board + 1, to - board - 1);
                Lines.InsertRange(board + 1, fresh);
            }
            var recreated = false;
            foreach (var name in members) recreated |= AddBoardHeading(name);
            if (FindHeading(@"^##\s+Hand-offs\s*$", board + 1) < 0)
            {
                var last = Lines.Count - 1;
                if (!Terminated(last)) Lines[last] += Eol;
                Lines.Add(Eol);
                Lines.AddRange(GroupTemplates.HandOffs.Replace("\r\n", "\n").Split('\n').Select(l => l + Eol));
                recreated = true;
            }
            return new(track, textChanged, false, false, recreated);
        }

        [GeneratedRegex(@"^#{1,3}\s")]
        private static partial Regex UpToSubHeading();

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
            // The parser also reads an indented root, which has no column-0 members: line to anchor on.
            if (insertAt < 0) throw new GroupEditException("The group file's front matter has no top-level members: line; edit it by hand.");
            Lines.InsertRange(insertAt, [$"{key}:{Eol}", .. lines.Select(l => l + Eol)]);
        }
    }
}
