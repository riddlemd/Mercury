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
    public static string AddMember(string text, GroupMember member, bool addBoardSection = true, bool leaderIfFirst = false)
    {
        // What the file can hold: one line per value, no padding.
        member = new GroupMember(SingleLine(member.Name), SingleLine(member.Profile), SingleLine(member.Machine),
            MemberTags.NormalizeAll(member.Tags), SingleLine(member.Reach));
        var before = Parse(text);
        if (before.Members.Any(m => Same(m, member.Profile, member.Machine)))
            throw new GroupEditException($"“{member.Profile}” on {member.Machine} is already in the group.");

        var doc = new Doc(text);
        var list = doc.MembersList(allowEmpty: before.Members.Count == 0);
        var eol = doc.Eol;
        var entry = new List<string>();
        var dash = new string(' ', list.DashIndent);
        var field = new string(' ', list.FieldIndent);
        // The first entry's own spacing is reused ("-   name:"): its dash column and its gap give the field column.
        entry.Add($"{dash}- {new string(' ', list.FieldIndent - list.DashIndent - 2)}name: {Scalar(member.Name)}{eol}");
        entry.Add($"{field}profile: {Scalar(member.Profile)}{eol}");
        entry.Add($"{field}machine: {Scalar(member.Machine)}{eol}");
        entry.Add($"{field}tags: [{string.Join(", ", member.Tags.Select(Flow))}]{eol}");
        entry.Add($"{field}reach: {Scalar(member.Reach)}{eol}");
        doc.Lines.InsertRange(list.LastContent + 1, entry);

        if (addBoardSection) doc.AddBoardHeading(member.Name);
        var result = doc.Text();

        var parsed = Parse(result);
        if (parsed.Members.Count != before.Members.Count + 1 || !Equal(parsed.Members[^1], member))
            throw new GroupEditException("The group file couldn't be updated safely; edit it by hand.");
        // The first member of a group that has no leader leads it, when the person's defaults say so.
        if (leaderIfFirst && before.Members.Count == 0 && string.IsNullOrWhiteSpace(ReadFile(text).Options.Leader))
            result = SetOptions(result, ReadFile(result).Options with { Leader = member.Name });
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

    /// <summary>The text with one member's tags set: its <c>tags</c> line is written (a <c>platforms</c> line, or both, becomes
    /// that one line, in the place of the first) and nothing else changes, not even the other members' <c>platforms</c> lines.
    /// Tags that already read the same leave the text as it was. The member is matched by profile and machine.</summary>
    public static string SetMemberTags(string text, string profile, string machine, IEnumerable<string> tags)
    {
        var wanted = MemberTags.NormalizeAll(tags);
        var before = Parse(text);
        var index = before.Members.FindIndex(m => Same(m, profile, machine));
        if (index < 0) throw new GroupEditException($"“{profile}” on {machine} isn't in the group.");

        var doc = new Doc(text);
        var list = doc.MembersList();
        if (list.Entries.Count != before.Members.Count) throw new GroupEditException("The group file couldn't be updated safely; edit it by hand.");
        var (from, to) = list.Entries[index];
        var keys = doc.TagKeys(from, to, out var column);
        if (before.Members[index].Tags.SequenceEqual(wanted)) return text;
        doc.WriteTags(from, to, column, keys, $"tags: [{string.Join(", ", wanted.Select(Flow))}]");
        var result = doc.Text();

        var parsed = Parse(result);
        if (parsed.Members.Count != before.Members.Count || !parsed.Members[index].Tags.SequenceEqual(wanted)
            || parsed.Members.Where((_, i) => i != index).Zip(before.Members.Where((_, i) => i != index)).Any(p => !Equal(p.First, p.Second) || !p.First.Machine.Equals(p.Second.Machine, StringComparison.Ordinal)))
            throw new GroupEditException("The group file couldn't be updated safely; edit it by hand.");
        return result;
    }

    private static bool Equal(GroupMember a, GroupMember b) =>
        (a.Name, a.Profile, a.Machine, a.Reach) == (b.Name, b.Profile, b.Machine, b.Reach) && a.Tags.SequenceEqual(b.Tags);

    private static bool Same(GroupMember m, string profile, string machine) =>
        m.Profile.Equals(profile, StringComparison.OrdinalIgnoreCase) && m.Machine.Trim().Equals(machine.Trim(), StringComparison.OrdinalIgnoreCase);

    private static (List<GroupMember> Members, string Name) Read(string text)
    {
        var group = ReadFile(text);
        return ([.. group.Members], group.Name);
    }

    private static GroupFile ReadFile(string text)
    {
        var result = GroupFileParser.Parse(text, "group.md");
        return result.Group ?? throw new GroupEditException(result.Error ?? "The group file can't be read.");
    }

    // ---- the header, the options and the rules ----

    /// <summary>The text with the group's name, goal and repo set (a blank goal or repo removes its line). A value that
    /// already reads the same is left exactly as written.</summary>
    public static string SetHeader(string text, string name, string? goal, string? repo)
    {
        var clean = SingleLine(name);
        if (clean.Length == 0) throw new GroupEditException("A group needs a name.");
        var before = ReadFile(text);
        var (g, r) = (Blank(goal), Blank(repo));
        var doc = new Doc(text);
        if (before.Name != clean) doc.SetKey("group", Scalar(clean));
        if (before.Goal != g) doc.SetKey("goal", g is null ? null : Scalar(g));
        if (before.Repo != r) doc.SetKey("repo", r is null ? null : Scalar(r));
        var result = doc.Text();
        var after = ReadFile(result);
        if (after.Name != clean || after.Goal != g || after.Repo != r || after.Members.Count != before.Members.Count)
            throw new GroupEditException("The group file couldn't be updated safely; edit it by hand.");
        return result;
    }

    private static string? Blank(string? v) => string.IsNullOrWhiteSpace(v) ? null : SingleLine(v);

    /// <summary>The text with the group's options set in the front matter (unset ones removed) and the generated
    /// options block in the rules rewritten to match.</summary>
    public static string SetOptions(string text, GroupOptions options)
    {
        var before = ReadFile(text);
        var o = Normalize(options);
        var doc = new Doc(text);
        foreach (var (key, value) in OptionValues(o)) doc.SetKey(key, value);
        var result = ReplaceRules(doc.Text(), GroupRules.Compose(GroupRules.Editable(before.Body), o));
        var after = ReadFile(result);
        if (!after.Options.Same(o) || after.Members.Count != before.Members.Count)
            throw new GroupEditException("The group file couldn't be updated safely; edit it by hand.");
        return result;
    }

    /// <summary>The text with the rules (the body above <c>## Board</c>) replaced by <paramref name="editable"/> followed by the
    /// generated options block for the file's own options. The board and hand-offs stay.</summary>
    public static string SetRules(string text, string editable)
    {
        var before = ReadFile(text);
        var result = ReplaceRules(text, GroupRules.Compose(editable, before.Options));
        var after = ReadFile(result);
        if (!after.Options.Same(before.Options) || after.Members.Count != before.Members.Count)
            throw new GroupEditException("The group file couldn't be updated safely; edit it by hand.");
        return result;
    }

    private static string ReplaceRules(string text, string rules)
    {
        static string Norm(string s) => s.Replace("\r\n", "\n").Trim();
        if (Norm(BeforeBoard(ReadFile(text).Body)) == Norm(rules)) return text;
        var doc = new Doc(text);
        doc.ReplaceBody(Norm(rules));
        return doc.Text();
    }

    private static GroupOptions Normalize(GroupOptions o) => new(Blank(o.Leader), o.Handoff, o.MaxExchanges is > 0 ? o.MaxExchanges : null,
        [.. o.NeedsApproval.Select(SingleLine).Where(i => i.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)]);

    private static IEnumerable<(string Key, string? Value)> OptionValues(GroupOptions o)
    {
        yield return ("leader", o.Leader is null ? null : Scalar(o.Leader));
        yield return ("handoff", o.Handoff ? "on" : null);
        yield return ("max_exchanges", o.MaxExchanges?.ToString(System.Globalization.CultureInfo.InvariantCulture));
        yield return ("needs_approval", o.NeedsApproval.Count == 0 ? null : $"[{string.Join(", ", o.NeedsApproval.Select(Flow))}]");
    }

    /// <summary>The front-matter lines for these options (a new file's), in file order.</summary>
    public static IEnumerable<string> OptionLines(GroupOptions options) =>
        OptionValues(Normalize(options)).Where(p => p.Value is not null).Select(p => $"{p.Key}: {p.Value}");

    /// <summary>A value as one line of YAML the parser reads back unchanged.</summary>
    public static string ScalarText(string value) => Scalar(value);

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

        // Sets a top-level front-matter key to a value already written as YAML (null removes it). The key's own lines (a list
        // or block under it) are replaced; a new key goes in just above members:.
        public void SetKey(string key, string? value)
        {
            var at = -1;
            for (var i = Open + 1; i < Close && at < 0; i++)
                if (Indent(Lines[i]) == 0 && Regex.IsMatch(Content(Lines[i]), $@"^{Regex.Escape(key)}\s*:", RegexOptions.IgnoreCase)) at = i;
            if (at >= 0)
            {
                var end = at;
                for (var j = at + 1; j < Close; j++)
                {
                    if (Blank(Lines[j]) || CommentOnly(Lines[j])) continue;
                    if (Indent(Lines[j]) > 0 || Dash(Lines[j])) end = j; else break;
                }
                Lines.RemoveRange(at, end - at + 1);
                if (value is not null) Lines.Insert(at, $"{key}: {value}{Eol}");
                return;
            }
            if (value is null) return;
            var members = -1;
            for (var i = Open + 1; i < Close && members < 0; i++)
                if (Indent(Lines[i]) == 0 && Regex.IsMatch(Content(Lines[i]), @"^members\s*:", RegexOptions.IgnoreCase)) members = i;
            Lines.Insert(members >= 0 ? members : Close, $"{key}: {value}{Eol}");
        }

        // The lines between the front matter and ## Board (or the end) become one blank line, the rules and, before a board, one blank line.
        public void ReplaceBody(string rules)
        {
            var (board, _) = BoardSection();
            var to = board >= 0 ? board : Lines.Count;
            var fresh = new List<string> { Eol };
            if (rules.Length > 0) fresh.AddRange(rules.Split('\n').Select(l => l + Eol));
            if (board >= 0 && rules.Length > 0) fresh.Add(Eol);
            if (!Terminated(Close)) Lines[Close] += Eol;
            Lines.RemoveRange(Close + 1, to - Close - 1);
            Lines.InsertRange(Close + 1, fresh);
        }

        public MemberList MembersList(bool allowEmpty = false)
        {
            var key = -1;
            for (var i = Open + 1; i < Close && key < 0; i++)
            {
                if (allowEmpty && MembersEmpty().Match(Content(Lines[i])) is { Success: true } flow)
                {
                    // "members: []" opens into a block list: the brackets go, the line keeps its ending.
                    Lines[i] = flow.Groups[1].Value + Lines[i][Content(Lines[i]).Length..];
                    key = i;
                }
                else if (MembersKey().IsMatch(Content(Lines[i]))) key = i;
            }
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
            if (entries.Count == 0 && allowEmpty) return new MemberList(keyIndent + 2, keyIndent + 4, key, []);
            if (entries.Count == 0) throw new GroupEditException("The group file has no members to edit.");
            return new MemberList(dashIndent, fieldIndent, lastContent, entries);
        }

        // The "tags:"/"platforms:" keys of one member entry (lines from..to), each with the line it starts on, whether it is the
        // tags key, and the last line of its own value (a block list under it); column is where the entry's keys start.
        public List<(int Line, bool IsTags, int End)> TagKeys(int from, int to, out int column)
        {
            var first = Content(Lines[from]);
            var after = first.TrimStart()[1..];
            column = Indent(Lines[from]) + 1 + (after.Length - after.TrimStart().Length);
            var keys = new List<(int, bool, int)>();
            for (var i = from; i <= to; i++)
            {
                var m = TagKey().Match(Content(Lines[i]));
                if (!m.Success || (i != from && Indent(Lines[i]) != column)) continue;
                var end = i;
                for (var j = i + 1; j <= to; j++)
                {
                    if (Blank(Lines[j]) || CommentOnly(Lines[j])) continue;
                    if (Indent(Lines[j]) > column || Dash(Lines[j])) end = j; else break;
                }
                keys.Add((i, m.Groups[2].Value.Equals("tags", StringComparison.OrdinalIgnoreCase), end));
            }
            return keys;
        }

        // Puts one "tags: [...]" line where the entry's first tags/platforms key was (after its last line when it had none)
        // and drops the other key and any lines of a block list under either.
        public void WriteTags(int from, int to, int column, List<(int Line, bool IsTags, int End)> keys, string value)
        {
            if (keys.Count == 0)
            {
                Lines.Insert(to + 1, new string(' ', column) + value + Eol);
                return;
            }
            var primary = keys[0];
            foreach (var key in keys.OrderByDescending(k => k.Line))
            {
                if (key == primary)
                {
                    var line = Lines[key.Line];
                    var prefix = TagKey().Match(Content(line)).Groups[1].Value;
                    Lines.RemoveRange(key.Line + 1, key.End - key.Line);
                    Lines[key.Line] = prefix + value + line[Content(line).Length..];
                }
                else Lines.RemoveRange(key.Line, key.End - key.Line + 1);
            }
        }

        [GeneratedRegex(@"^(\s*(?:-\s+)?)(tags|platforms)\s*:", RegexOptions.IgnoreCase)]
        private static partial Regex TagKey();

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

        [GeneratedRegex(@"^(\s*members\s*:)\s*\[\s*\]\s*(#.*)?$")]
        private static partial Regex MembersEmpty();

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
