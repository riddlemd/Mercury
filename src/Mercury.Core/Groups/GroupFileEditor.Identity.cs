using System.Text.RegularExpressions;
using Mercury.Core.Groups.Board;

namespace Mercury.Core.Groups;

public static partial class GroupFileEditor
{
    /// <summary>
    /// The text with one member (matched by its current profile and machine) given its permanent agent id and, when
    /// <paramref name="newProfile"/> differs, followed to the profile its agent lives under now (a Hermes profile rename): its
    /// <c>profile</c> and <c>reach</c>, the board <c>users</c> key (<c>profile@machine</c>), a leader that named it, and a file-mode
    /// board heading move to the new name. An older file's <c>name:</c> line of that member is dropped (members have no display
    /// name). Every other byte stays; nothing changes when there is nothing to change.
    /// </summary>
    public static string SetMemberIdentity(string text, string profile, string machine, string newProfile, string? agentId)
    {
        var before = ReadFile(text);
        var index = before.Members.ToList().FindIndex(m => Same(m, profile, machine));
        if (index < 0) throw new GroupEditException($"“{profile}” on {machine} isn't in the group.");
        var old = before.Members[index];
        var target = SingleLine(newProfile);
        if (target.Length == 0) throw new GroupEditException("A member needs a profile.");
        var renamed = !target.Equals(old.Profile, StringComparison.Ordinal);
        if (renamed && before.Members.Where((_, i) => i != index).Any(m => Same(m, target, old.Machine)))
            throw new GroupEditException($"“{target}” on {old.Machine} is already in the group.");
        var newReach = renamed ? GroupMembership.Reach(old.Machine, target) : old.Reach;
        var id = agentId is { } a && SingleLine(a) is { Length: > 0 } clean ? clean : old.AgentId;

        var result = text;
        if (renamed)
        {
            result = SetEntryKey(result, index, "profile", Scalar(target), keep: true);
            result = SetEntryKey(result, index, "reach", Scalar(newReach), keep: true);
        }
        result = SetEntryKey(result, index, "agent_id", id is null ? null : Scalar(id), keep: true);
        result = SetEntryKey(result, index, "name", null, keep: false);

        var after = ReadFile(result);
        if (renamed)
        {
            // Everything keyed by the old profile or reach follows: the board account map, a leader that named the member, its board section.
            if (after.Board.IsSet && after.Board.UserFor(old.Profile, old.Machine) is { } user)
            {
                var users = new Dictionary<string, string>(after.Board.Users.Where(kv => !kv.Key.Equals(BoardNames.MemberKey(old.Profile, old.Machine), StringComparison.OrdinalIgnoreCase)), StringComparer.OrdinalIgnoreCase)
                {
                    [BoardNames.MemberKey(target, old.Machine)] = user,
                };
                result = SetBoard(result, after.Board with { Users = users });
            }
            if (!after.Board.IsSet)
            {
                var heading = Store.BoardSections.NameIn(text, old);
                if (Store.BoardSections.Section(result, heading) is not null && Store.BoardSections.Section(result, newReach) is null)
                    result = RenameBoardHeading(result, heading, newReach);
            }
        }
        // A leader that meant this member (read as its reach, whether the file named it by reach, profile or an old display name)
        // is written as its reach, the new one after a rename.
        if (GroupOptions.SameLeader(old.Label, before.Options.Leader))
        {
            var lead = ReadFile(result).Options with { Leader = renamed ? newReach : old.Label };
            if (LeaderNeedsWrite(result, lead)) result = WriteLeader(result, lead);
        }

        var check = ReadFile(result);
        var now = check.Members.Count == before.Members.Count ? check.Members[index] : null;
        if (now is null || !now.Profile.Equals(target, StringComparison.Ordinal) || now.AgentId != id || now.Reach != SingleLine(newReach)
            || now.LegacyName is not null || check.Members.Where((_, i) => i != index).Zip(before.Members.Where((_, i) => i != index)).Any(p => !Equal(p.First, p.Second)))
            throw new GroupEditException("The group file couldn't be updated safely; edit it by hand.");
        return result;
    }

    /// <summary>The text after the one-time migration of an older group file on Mercury's first write of it: each member's <c>name:</c>
    /// line dropped and the leader (and the options block) written as the member's reach. Members' ids and renames are
    /// <see cref="SetMemberIdentity"/>'s.</summary>
    public static string DropDisplayNames(string text)
    {
        var result = text;
        var group = ReadFile(text);
        // A file-mode board section still headed by the old name takes the member's reach, so it stays the member's own.
        if (!group.Board.IsSet)
            foreach (var m in group.Members)
                if (Store.BoardSections.NameIn(result, m) is var heading && heading != m.Label && Store.BoardSections.Section(result, heading) is not null)
                    result = RenameBoardHeading(result, heading, m.Label);
        for (var i = 0; i < group.Members.Count; i++)
            if (group.Members[i].LegacyName is not null) result = SetEntryKey(result, i, "name", null, keep: false);
        // The leader as read is already the member's reach (read while the names were there); the file's own leader line and options
        // block may still say the old name.
        var options = group.Options;
        if (LeaderNeedsWrite(result, options)) result = WriteLeader(result, options);
        var after = ReadFile(result);
        if (after.Members.Count != group.Members.Count || after.Members.Any(m => m.LegacyName is not null)
            || after.Members.Zip(group.Members).Any(p => !Equal(p.First, p.Second)) || !after.Options.Same(options))
            throw new GroupEditException("The group file couldn't be updated safely; edit it by hand.");
        return result;
    }

    // The leader line written as the options say; a file with an options block gets the block rewritten too, one without keeps having none.
    private static string WriteLeader(string text, GroupOptions options)
    {
        if (GroupMembership.Rules(ReadFile(text).Body).Contains(GroupRules.OptionsOpen, StringComparison.Ordinal)) return SetOptions(text, options);
        var doc = new Doc(text);
        doc.SetKey("leader", options.Leader is null ? null : Scalar(options.Leader));
        return doc.Text();
    }

    // Does the file still write the leader other than as read (an old display name), or carry an options block that says otherwise?
    private static bool LeaderNeedsWrite(string text, GroupOptions options)
    {
        if (options.Leader is null) return false;
        if (RawLeader(text) != options.Leader) return true;
        var rules = GroupMembership.Rules(ReadFile(text).Body);
        return rules.Contains(GroupRules.OptionsOpen, StringComparison.Ordinal) && GroupRules.Refresh(rules, options) != rules;
    }

    // The leader exactly as the front matter writes it (before it is read as a member's reach).
    private static string? RawLeader(string text)
    {
        foreach (var line in text.Replace("\r\n", "\n").Split('\n').Skip(1))
        {
            if (line.TrimEnd() == "---") break;
            if (Regex.Match(line, @"^leader\s*:\s*(.*)$") is { Success: true } m)
            {
                var v = m.Groups[1].Value.Trim();
                return v.Length >= 2 && v[0] == v[^1] && v[0] is '"' or '\'' ? v[1..^1] : v;
            }
        }
        return null;
    }

    // Sets (or with a null value removes) one key of one member's entry. A new key goes after the entry's last line, in its key
    // column. Removing the key the entry's dash stands on hands the dash to the entry's next key. With keep, a key already holding
    // that value is left as it is.
    private static string SetEntryKey(string text, int index, string key, string? value, bool keep)
    {
        var doc = new Doc(text);
        var list = doc.MembersList();
        if (list.Entries.Count <= index) throw new GroupEditException("The group file couldn't be updated safely; edit it by hand.");
        var (from, to) = list.Entries[index];
        var keys = doc.EntryKeys(from, to, out var column);
        var at = keys.FindIndex(k => k.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        if (at < 0)
        {
            if (value is null) return text;
            doc.Lines.Insert(to + 1, new string(' ', column) + $"{key}: {value}" + doc.Eol);
            return doc.Text();
        }
        var (_, line, end) = keys[at];
        if (value is not null)
        {
            var content = doc.Lines[line].TrimEnd('\r', '\n');
            var prefix = EntryKeyPattern().Match(content).Groups[1].Value;
            var current = content[(prefix.Length + key.Length)..].TrimStart().TrimStart(':').Trim();
            if (keep && end == line && current == value) return text;
            doc.Lines.RemoveRange(line + 1, end - line);
            doc.Lines[line] = prefix + $"{key}: {value}" + doc.Lines[line][content.Length..];
            return doc.Text();
        }
        var dashLine = line == from;
        var nextKey = at + 1 < keys.Count ? keys[at + 1] : default;
        doc.Lines.RemoveRange(line, end - line + 1);
        if (dashLine)
        {
            // The dash moves onto the next key, keeping the entry's spacing ("- " + gap); an entry left with no key is refused.
            if (nextKey.Key is null) throw new GroupEditException("The group file couldn't be updated safely; edit it by hand.");
            var shift = end - line + 1;
            var next = nextKey.Line - shift;
            var original = text.Replace("\r\n", "\n").Split('\n')[from];
            var dashPrefix = EntryKeyPattern().Match(original).Groups[1].Value;
            var nextContent = doc.Lines[next].TrimEnd('\r', '\n');
            doc.Lines[next] = dashPrefix + nextContent.TrimStart() + doc.Lines[next][nextContent.Length..];
        }
        return doc.Text();
    }

    private static string RenameBoardHeading(string text, string from, string to)
    {
        var section = Store.BoardSections.Section(text, from)!;
        var lines = section.Replace("\r\n", "\n").Split('\n');
        lines[0] = $"### {SingleLine(to)}";
        return Store.BoardSections.Replace(text, from, string.Join("\n", lines));
    }

    [GeneratedRegex(@"^(\s*(?:-\s+)?)[A-Za-z_][A-Za-z0-9_-]*\s*:")]
    private static partial Regex EntryKeyPattern();

    private sealed partial class Doc
    {
        // The keys of one member entry (lines from..to): each key's name, its line and the last line of its own value (a block under
        // it); column is where the entry's keys start.
        public List<(string Key, int Line, int End)> EntryKeys(int from, int to, out int column)
        {
            var first = Content(Lines[from]);
            var after = first.TrimStart()[1..];
            column = Indent(Lines[from]) + 1 + (after.Length - after.TrimStart().Length);
            var keys = new List<(string, int, int)>();
            for (var i = from; i <= to; i++)
            {
                if (Blank(Lines[i]) || CommentOnly(Lines[i])) continue;
                var m = Regex.Match(Content(Lines[i]), @"^\s*(?:-\s+)?([A-Za-z_][A-Za-z0-9_-]*)\s*:");
                if (!m.Success || (i != from && Indent(Lines[i]) != column)) continue;
                var end = i;
                for (var j = i + 1; j <= to; j++)
                {
                    if (Blank(Lines[j]) || CommentOnly(Lines[j])) continue;
                    if (Indent(Lines[j]) > column || (Dash(Lines[j]) && Indent(Lines[j]) >= column)) end = j; else break;
                }
                keys.Add((m.Groups[1].Value, i, end));
            }
            return keys;
        }
    }
}
