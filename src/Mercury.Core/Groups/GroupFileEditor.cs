using System.Text;
using System.Text.RegularExpressions;

namespace Mercury.Core.Groups;

/// <summary>Why a group file can't be changed the way asked (said in the person's words).</summary>
public sealed class GroupEditException(string message) : Exception(message);

/// <summary>
/// Adds a member to, or removes one from, a group file's text. Only the member's own lines (and, when added, one empty
/// <c>### name</c> heading under <c>## Board</c>) are touched: every other byte stays, including the line endings,
/// byte order mark, comments and keys Mercury doesn't know. The result is parsed again before it is returned, so a
/// change that would leave the file unreadable never leaves this class. Rules: <c>docs/collab-groups.md</c>.
/// </summary>
public static partial class GroupFileEditor
{
    /// <summary>The text with <paramref name="member"/> appended to <c>members:</c> and, when the file has a
    /// <c>## Board</c> and <paramref name="addBoardSection"/>, an empty <c>### name</c> under it.</summary>
    public static string AddMember(string text, GroupMember member, bool addBoardSection = true)
    {
        // What the file can hold: one line per value, no padding.
        member = new GroupMember(SingleLine(member.Name), SingleLine(member.Profile), SingleLine(member.Machine),
            [.. member.Platforms.Select(SingleLine)], SingleLine(member.Reach));
        var before = Parse(text);
        if (before.Members.Any(m => Same(m, member.Profile, member.Machine)))
            throw new GroupEditException($"“{member.Profile}” on {member.Machine} is already in the group.");

        var doc = new Doc(text);
        var list = doc.MembersList();
        var eol = doc.Eol;
        var entry = new List<string>();
        var dash = new string(' ', list.DashIndent);
        var field = new string(' ', list.FieldIndent);
        // The first entry's own spacing is reused ("-   name:"): its dash column and its gap give the field column.
        entry.Add($"{dash}- {new string(' ', list.FieldIndent - list.DashIndent - 2)}name: {Scalar(member.Name)}{eol}");
        entry.Add($"{field}profile: {Scalar(member.Profile)}{eol}");
        entry.Add($"{field}machine: {Scalar(member.Machine)}{eol}");
        entry.Add($"{field}platforms: [{string.Join(", ", member.Platforms.Select(Flow))}]{eol}");
        entry.Add($"{field}reach: {Scalar(member.Reach)}{eol}");
        doc.Lines.InsertRange(list.LastContent + 1, entry);

        if (addBoardSection) doc.AddBoardHeading(member.Name);
        var result = doc.Text();

        var parsed = Parse(result);
        if (parsed.Members.Count != before.Members.Count + 1 || !Equal(parsed.Members[^1], member))
            throw new GroupEditException("The group file couldn't be updated safely; edit it by hand.");
        return result;
    }

    /// <summary>The text without the member of that profile on that machine (matched case-insensitively), its
    /// <c>### name</c> board section kept.</summary>
    public static string RemoveMember(string text, string profile, string machine)
    {
        var before = Parse(text);
        var index = before.Members.FindIndex(m => Same(m, profile, machine));
        if (index < 0) throw new GroupEditException($"“{profile}” on {machine} isn't in the group.");
        if (before.Members.Count == 1) throw new GroupEditException("A group needs at least one member: add another before removing this one.");

        var doc = new Doc(text);
        var list = doc.MembersList();
        if (list.Entries.Count != before.Members.Count) throw new GroupEditException("The group file couldn't be updated safely; edit it by hand.");
        var (from, to) = list.Entries[index];
        doc.Lines.RemoveRange(from, to - from + 1);
        var result = doc.Text();

        var parsed = Parse(result);
        if (parsed.Members.Count != before.Members.Count - 1 || parsed.Members.Any(m => Same(m, profile, machine)))
            throw new GroupEditException("The group file couldn't be updated safely; edit it by hand.");
        return result;
    }

    private static bool Equal(GroupMember a, GroupMember b) =>
        (a.Name, a.Profile, a.Machine, a.Reach) == (b.Name, b.Profile, b.Machine, b.Reach) && a.Platforms.SequenceEqual(b.Platforms);

    private static bool Same(GroupMember m, string profile, string machine) =>
        m.Profile.Equals(profile, StringComparison.OrdinalIgnoreCase) && m.Machine.Trim().Equals(machine.Trim(), StringComparison.OrdinalIgnoreCase);

    private static (List<GroupMember> Members, string Name) Read(string text)
    {
        var result = GroupFileParser.Parse(text, "group.md");
        if (result.Group is not { } group) throw new GroupEditException(result.Error ?? "The group file can't be read.");
        return ([.. group.Members], group.Name);
    }

    private static ParsedMembers Parse(string text) => new(Read(text).Members);

    private sealed record ParsedMembers(List<GroupMember> Members);

    // ---- writing values ----

    // A value as one line of YAML the parser reads back unchanged: plain when that is safe, else double-quoted.
    private static string Scalar(string value)
    {
        var v = SingleLine(value);
        return NeedsQuotes(v, flow: false) ? Quote(v) : v;
    }

    // An item of a [a, b] list: also quoted when it holds a comma or a bracket.
    private static string Flow(string value)
    {
        var v = SingleLine(value);
        return NeedsQuotes(v, flow: true) ? Quote(v) : v;
    }

    private static string SingleLine(string value) => LineBreaks().Replace(value, " ").Trim();

    private static string Quote(string v) => "\"" + v.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    private static bool NeedsQuotes(string v, bool flow) =>
        v.Length == 0
        || "-?:,[]{}#&*!|>'\"%@`".Contains(v[0])
        || v.Contains(": ") || v.EndsWith(':') || v.Contains(" #") || v.Contains('"') || v.Contains('\'')
        || (flow && (v.Contains(',') || v.Contains('[') || v.Contains(']')));

    [GeneratedRegex(@"[\r\n]+")]
    private static partial Regex LineBreaks();

    // ---- the document as lines that keep their own endings ----

    private sealed record MemberList(int DashIndent, int FieldIndent, int LastContent, List<(int From, int To)> Entries);

    private sealed partial class Doc
    {
        public Doc(string text)
        {
            Lines = [];
            var start = 0;
            for (var i = 0; i < text.Length; i++)
            {
                if (text[i] != '\n') continue;
                Lines.Add(text[start..(i + 1)]);
                start = i + 1;
            }
            if (start < text.Length) Lines.Add(text[start..]);
            Eol = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            var open = Lines.FindIndex(l => Content(l).Trim().Length > 0);
            var close = open < 0 ? -1 : Lines.FindIndex(open + 1, l => Content(l).TrimEnd() == "---");
            if (open < 0 || Content(Lines[open]).Trim('\uFEFF').TrimEnd() != "---" || close < 0) throw new GroupEditException("The group file has no front matter to edit.");
            (Open, Close) = (open, close);
        }

        public List<string> Lines { get; }

        public string Eol { get; }

        private int Open { get; }

        private int Close { get; }

        public string Text() => string.Concat(Lines);

        public bool Terminated(int line) => Lines[line].EndsWith('\n');

        private static string Content(string line) => line.TrimEnd('\r', '\n');

        private static int Indent(string line) => Content(line).Length - Content(line).TrimStart().Length;

        private static bool Blank(string line) => Content(line).Trim().Length == 0;

        private static bool CommentOnly(string line) => Content(line).TrimStart().StartsWith('#');

        private static bool Dash(string line) => Content(line).TrimStart() is var t && (t == "-" || t.StartsWith("- ", StringComparison.Ordinal));

        public MemberList MembersList()
        {
            var key = -1;
            for (var i = Open + 1; i < Close && key < 0; i++)
                if (MembersKey().IsMatch(Content(Lines[i]))) key = i;
            if (key < 0) throw new GroupEditException("The group file has no members: list to edit.");
            var keyIndent = Indent(Lines[key]);

            var entries = new List<(int, int)>();
            var dashIndent = -1;
            var fieldIndent = 0;
            var lastContent = key;
            var entryStart = -1;
            for (var i = key + 1; i < Close; i++)
            {
                var line = Lines[i];
                if (Blank(line) || CommentOnly(line)) continue;
                var indent = Indent(line);
                var isDash = Dash(line);
                if (indent < keyIndent || (indent == keyIndent && !isDash)) break;
                if (isDash && (dashIndent < 0 || indent == dashIndent))
                {
                    if (dashIndent < 0)
                    {
                        dashIndent = indent;
                        var after = Content(line).TrimStart()[1..];
                        fieldIndent = indent + 1 + (after.Length - after.TrimStart().Length);
                        if (after.Trim().Length == 0) fieldIndent = indent + 2;
                    }
                    if (entryStart >= 0) entries.Add((entryStart, lastContent));
                    entryStart = i;
                }
                lastContent = i;
            }
            if (entryStart >= 0) entries.Add((entryStart, lastContent));
            if (entries.Count == 0) throw new GroupEditException("The group file has no members to edit.");
            return new MemberList(dashIndent, fieldIndent, lastContent, entries);
        }

        // An empty "### name" at the end of the "## Board" section: after its last line with text, a blank line, then the heading.
        public void AddBoardHeading(string name)
        {
            var (board, end) = BoardSection();
            if (board < 0) return;
            var heading = $"### {SingleLine(name)}";
            for (var i = board + 1; i < end; i++)
                if (Content(Lines[i]).Trim().Equals(heading, StringComparison.OrdinalIgnoreCase)) return;
            var last = board;
            for (var i = board + 1; i < end; i++)
                if (!Blank(Lines[i])) last = i;
            var unterminated = !Terminated(last);
            if (unterminated) Lines[last] += Eol;
            Lines.InsertRange(last + 1, [Eol, unterminated ? heading : heading + Eol]);
        }

        private (int Board, int End) BoardSection()
        {
            var fenced = false;
            var board = -1;
            for (var i = Close + 1; i < Lines.Count; i++)
            {
                var text = Content(Lines[i]);
                if (text.TrimStart().StartsWith("```", StringComparison.Ordinal) || text.TrimStart().StartsWith("~~~", StringComparison.Ordinal)) { fenced = !fenced; continue; }
                if (fenced) continue;
                if (board < 0)
                {
                    if (BoardHeading().IsMatch(text)) board = i;
                }
                else if (Heading().IsMatch(text)) return (board, i);
            }
            return (board, Lines.Count);
        }

        [GeneratedRegex(@"^\s*members\s*:\s*(#.*)?$")]
        private static partial Regex MembersKey();

        [GeneratedRegex(@"^##\s+Board\s*$", RegexOptions.IgnoreCase)]
        private static partial Regex BoardHeading();

        [GeneratedRegex(@"^#{1,2}\s")]
        private static partial Regex Heading();
    }

    /// <summary>The body's lines before its <c>## Board</c> heading (outside code fences), or all of them.</summary>
    internal static string BeforeBoard(string body)
    {
        var lines = body.Replace("\r\n", "\n").Split('\n');
        var fenced = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var t = lines[i].TrimStart();
            if (t.StartsWith("```", StringComparison.Ordinal) || t.StartsWith("~~~", StringComparison.Ordinal)) { fenced = !fenced; continue; }
            if (!fenced && Regex.IsMatch(lines[i], @"^##\s+Board\s*$", RegexOptions.IgnoreCase)) return string.Join("\n", lines[..i]).Trim();
        }
        return body.Replace("\r\n", "\n").Trim();
    }
}

/// <summary>Changes a group file on disk: read, edit the text, write beside it, move over the original.</summary>
public static class GroupFileWriter
{
    /// <summary>Applies <paramref name="edit"/> to the file's text and replaces the file with the result in one move (a temp file
    /// beside it, so a reader never sees half a file). Bytes the edit doesn't change (byte order mark, line endings) stay.
    /// Refused, with the file untouched, when the edit throws or the file changed while the edit ran.</summary>
    public static void Edit(string path, Func<string, string> edit)
    {
        string text;
        DateTime stamp;
        long length;
        try
        {
            var info = new FileInfo(path);
            (stamp, length) = (info.LastWriteTimeUtc, info.Length);
            text = new UTF8Encoding(false).GetString(File.ReadAllBytes(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new GroupEditException($"Couldn't read the group file: {e.Message}");
        }

        var next = edit(text);
        var temp = Path.Combine(Path.GetDirectoryName(path) ?? ".", $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(temp, new UTF8Encoding(false).GetBytes(next));
            var now = new FileInfo(path);
            if (now.LastWriteTimeUtc != stamp || now.Length != length)
                throw new GroupEditException("The group file changed while it was being edited; nothing was written. Try again.");
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new GroupEditException($"Couldn't write the group file: {e.Message}");
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { }
        }
    }
}
