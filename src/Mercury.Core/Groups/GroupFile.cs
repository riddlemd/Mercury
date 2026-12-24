using System.Text;
using Mercury.Core.Chat;

namespace Mercury.Core.Groups;

/// <summary>One bot in a collaboration group: its Hermes profile, the machine it runs on (by that machine's label), its tags
/// (what it covers: see <see cref="MemberTags"/>) and the <c>message_agent</c> target other members use to reach it. A member
/// has no display name: it is shown everywhere by its <see cref="Label"/> (its reach).</summary>
public sealed record GroupMember(string Profile, string Machine, IReadOnlyList<string> Tags, string Reach)
{
    /// <summary>The <c>name:</c> an older group file gave the member. Read only to carry an old <c>leader:</c> or <c>### name</c>
    /// board heading over to the reach; never shown and never written.</summary>
    public string? LegacyName { get; init; }

    /// <summary>The agent's permanent id (<c>agent_id:</c>), the one in its home's <c>mercury/agent-id.json</c>; it follows the agent
    /// through a profile rename. Null until Mercury has given the agent one.</summary>
    public string? AgentId { get; init; }

    /// <summary>How the member is shown: its reach (<c>machine/profile</c>), worked out from the machine and profile when the
    /// file has none.</summary>
    public string Label => Reach.Trim() is { Length: > 0 } r ? r : GroupMembership.Reach(Machine, Profile);

    /// <summary>Does <paramref name="handle"/> (a <c>message_agent</c> target, a sender's handle) mean this member? Compared
    /// the way Hermes routes: case-insensitive, <c>@</c>, <c>machine/</c> and <c>@machine</c> parts dropped. Only the reach and
    /// the profile count; a display name is no handle.</summary>
    public bool Answers(string? handle) =>
        AgentDelivery.Handle(handle ?? "") is { Length: > 0 } wanted
        && (Same(wanted, Profile) || Same(wanted, Reach));

    /// <summary>Is <paramref name="text"/> this member's reach, profile or (only for an older file's value) its old name?
    /// Used to carry an old <c>leader:</c> over to the member's reach.</summary>
    public bool Means(string? text) =>
        text?.Trim() is { Length: > 0 } t
        && (t.Equals(Label, StringComparison.OrdinalIgnoreCase) || t.Equals(Profile, StringComparison.OrdinalIgnoreCase)
            || (LegacyName is { Length: > 0 } old && t.Equals(old, StringComparison.OrdinalIgnoreCase)));

    private static bool Same(string wanted, string other) => other.Length > 0 && AgentDelivery.Handle(other) == wanted;
}

/// <summary>A parsed group file: the header, the members and the markdown body (rules, board, hand-offs).</summary>
public sealed record GroupFile(string Key, string Path, string Name, string? Goal, string? Repo, IReadOnlyList<GroupMember> Members, string Body)
{
    /// <summary>The group's options (<c>leader</c>, <c>handoff</c>, <c>max_exchanges</c>, <c>needs_approval</c>); none set when the keys are absent.</summary>
    public GroupOptions Options { get; init; } = GroupOptions.None;

    /// <summary>The group's stable id in the group store (<c>id:</c>); null for a file that never entered the store.</summary>
    public string? Id { get; init; }

    /// <summary>The machine holding the group's home copy in the group store (<c>home:</c>, a member machine's name); null outside the store.</summary>
    public string? Home { get; init; }

    /// <summary>The group's external task board (<c>task_board:</c>); none when the key is absent. Tokens are never in it.</summary>
    public global::Mercury.Core.Groups.Board.BoardConfig Board { get; init; } = global::Mercury.Core.Groups.Board.BoardConfig.None;

    /// <summary>Is <paramref name="other"/> the same group content (header, members and their tags, options, body, id, home)?
    /// A re-read of an unchanged file is a new object (the member list compares by reference), so a page that resets
    /// state when "the file changed" must ask this, not <c>ReferenceEquals</c>.</summary>
    public bool SameContent(GroupFile? other) =>
        other is not null
        && Key == other.Key && Name == other.Name && Goal == other.Goal && Repo == other.Repo && Body == other.Body
        && Id == other.Id && Home == other.Home && Options.Same(other.Options) && Board.Same(other.Board)
        && Members.Count == other.Members.Count
        && Members.Zip(other.Members).All(p => p.First.Profile == p.Second.Profile
            && p.First.Machine == p.Second.Machine && p.First.Reach == p.Second.Reach && p.First.AgentId == p.Second.AgentId && p.First.Tags.SequenceEqual(p.Second.Tags));
}

/// <summary>A parse's outcome: the group, or the one-line reason the file can't be read.</summary>
public sealed record GroupParseResult(GroupFile? Group, string? Error);

/// <summary>
/// Reads a group's markdown file: YAML front matter between two <c>---</c> lines, then the body. Only the YAML a
/// group file uses is understood (mappings, <c>- </c> lists, <c>[a, b]</c> lists, quoted text, <c>&gt;</c> and <c>|</c>
/// blocks, <c>#</c> comments); a key it doesn't know is ignored. Rules: <c>docs/collab-groups.md</c>.
/// </summary>
public static class GroupFileParser
{
    public static GroupParseResult Parse(string text, string fileName, string path = "")
    {
        try { return new GroupParseResult(Read(text, fileName, path), null); }
        catch (GroupFormatException e) { return new GroupParseResult(null, e.Message); }
    }

    private static GroupFile Read(string text, string fileName, string path)
    {
        var all = text.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var start = 0;
        while (start < all.Length && all[start].Trim().Length == 0) start++;
        if (start >= all.Length || all[start].TrimEnd() != "---")
            throw new GroupFormatException("No front matter: the file must start with a --- line, then group: and members:");
        var end = Array.FindIndex(all, start + 1, l => l.TrimEnd() == "---");
        if (end < 0) throw new GroupFormatException("The front matter is never closed (add a closing --- line).");

        var lines = new List<Line>();
        for (var n = start + 1; n < end; n++)
        {
            var raw = all[n];
            var trimmed = StripComment(raw).TrimEnd();
            if (trimmed.Trim().Length == 0) continue;
            var lead = raw[..(raw.Length - raw.TrimStart().Length)];
            if (lead.Contains('\t')) throw new GroupFormatException($"Line {n + 1}: indent with spaces, not tabs.");
            lines.Add(new Line(n + 1, lead.Length, trimmed.Trim()));
        }
        var at = 0;
        var root = lines.Count == 0 ? new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) : Map(lines, ref at, lines[0].Indent);
        if (at < lines.Count) throw new GroupFormatException($"Line {lines[at].No}: unexpected indentation.");

        var key = System.IO.Path.GetFileNameWithoutExtension(fileName);
        var name = Scalar(root, "group") ?? key;
        var members = new List<GroupMember>();
        if (root.TryGetValue("members", out var raws) && raws is not null)
        {
            if (raws is not List<object?> list) throw new GroupFormatException("'members' must be a list (one - name: … entry per member).");
            for (var i = 0; i < list.Count; i++) members.Add(ReadMember(list[i], i + 1));
        }
        // An empty list (members: []) is a group still waiting for its first member; a missing or blank key is a mistake.
        if (members.Count == 0 && !(root.TryGetValue("members", out var declared) && declared is List<object?>))
            throw new GroupFormatException("The group has no members: add a members: list.");

        var body = string.Join("\n", all[(end + 1)..]).Trim('\n', ' ', '\t');
        return new GroupFile(key, path, name, Scalar(root, "goal"), Scalar(root, "repo"), members, body)
        {
            Options = LeaderAsReach(ReadOptions(root), members), Id = Scalar(root, "id"), Home = Scalar(root, "home"), Board = ReadBoard(root),
        };
    }

    // task_board: { kind, url, project, every, users: { profile@machine: name } }; anything unreadable is no board.
    private static Board.BoardConfig ReadBoard(Dictionary<string, object?> root)
    {
        if (root.GetValueOrDefault("task_board") is not Dictionary<string, object?> map) return Board.BoardConfig.None;
        var kind = Board.BoardConfig.ParseKind(Scalar(map, "kind"));
        if (kind == Board.BoardKind.None) return Board.BoardConfig.None;
        var users = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (map.GetValueOrDefault("users") is Dictionary<string, object?> named)
            foreach (var (member, user) in named)
                if (user is string u && u.Trim().Length > 0 && member.Trim().Length > 0) users[member.Trim()] = u.Trim();
        return new Board.BoardConfig(kind, Board.BoardConfig.CleanUrl(Scalar(map, "url")), Scalar(map, "project"),
            Board.BoardConfig.ParseEvery(Scalar(map, "every")) ?? Board.BoardConfig.DefaultEvery, users);
    }

    // The leader is a member's reach. An older file named it by the member's display name (or a profile): that member's reach is read
    // instead; a value that means no member is kept as written (Group settings shows it as not a member).
    internal static GroupOptions LeaderAsReach(GroupOptions options, IReadOnlyList<GroupMember> members)
    {
        if (options.Leader is not { } leader) return options;
        var lead = members.FirstOrDefault(m => GroupOptions.SameLeader(m.Label, leader)) ?? members.FirstOrDefault(m => m.Means(leader));
        return lead is null ? options : options with { Leader = lead.Label };
    }

    private static GroupOptions ReadOptions(Dictionary<string, object?> root)
    {
        var handoff = Scalar(root, "handoff")?.ToLowerInvariant() is "on" or "true" or "yes" or "1";
        IReadOnlyList<string> needs = root.GetValueOrDefault("needs_approval") switch
        {
            List<object?> items => [.. items.OfType<string>().Select(i => i.Trim()).Where(i => i.Length > 0)],
            string text => GroupOptions.ParseList(text),
            _ => [],
        };
        return new GroupOptions(Scalar(root, "leader"), handoff, GroupOptions.ParseCount(Scalar(root, "max_exchanges")), needs);
    }

    private static GroupMember ReadMember(object? node, int number)
    {
        if (node is not Dictionary<string, object?> map) throw new GroupFormatException($"Member {number} is not a set of profile:/machine: lines.");
        // An older file's display name is kept aside only to carry an old leader or board heading over; a member is its profile and reach.
        var name = Scalar(map, "name");
        var profile = Scalar(map, "profile");
        if (profile is null) throw new GroupFormatException(name is null ? $"Member {number} has no profile." : $"Member '{name}' has no profile.");
        // "tags" wins when the member has it (even empty); an older file's "platforms" is read as free text and converted.
        var tags = MemberTags.NormalizeAll(TextItems(map.GetValueOrDefault(map.ContainsKey("tags") ? "tags" : "platforms")));
        return new GroupMember(profile, Scalar(map, "machine") ?? "", tags, Scalar(map, "reach") ?? "") { LegacyName = name, AgentId = Scalar(map, "agent_id") };
    }

    private static IEnumerable<string> TextItems(object? node) => node switch
    {
        List<object?> items => items.OfType<string>(),
        string one when one.Length > 0 => [one],
        _ => [],
    };

    private static string? Scalar(Dictionary<string, object?> map, string key) =>
        map.GetValueOrDefault(key) is string s && s.Trim() is { Length: > 0 } t ? t : null;

    // ---- the YAML subset ----

    private sealed record Line(int No, int Indent, string Text);

    private static Dictionary<string, object?> Map(List<Line> lines, ref int i, int indent)
    {
        var map = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        while (i < lines.Count)
        {
            var line = lines[i];
            if (line.Indent < indent) break;
            if (line.Indent > indent) throw new GroupFormatException($"Line {line.No}: unexpected indentation.");
            if (line.Text.StartsWith("- ", StringComparison.Ordinal) || line.Text == "-") break;
            var colon = KeyColon(line.Text);
            if (colon < 0) throw new GroupFormatException($"Line {line.No}: expected 'key: value'.");
            var key = Unquote(line.Text[..colon].Trim());
            var rest = line.Text[(colon + 1)..].Trim();
            i++;
            if (rest.Length == 0)
            {
                // A nested block: deeper lines, or a list written at the key's own indent.
                if (i < lines.Count && lines[i].Indent > indent) map[key] = Block(lines, ref i, lines[i].Indent);
                else if (i < lines.Count && lines[i].Indent == indent && (lines[i].Text.StartsWith("- ", StringComparison.Ordinal) || lines[i].Text == "-"))
                    map[key] = Seq(lines, ref i, indent);
                else map[key] = null;
            }
            else if (rest is "|" or ">" or "|-" or ">-" or "|+" or ">+")
            {
                var fold = rest[0] == '>';
                var parts = new List<string>();
                while (i < lines.Count && lines[i].Indent > indent) { parts.Add(lines[i].Text); i++; }
                map[key] = string.Join(fold ? " " : "\n", parts);
            }
            else map[key] = Value(rest);
        }
        return map;
    }

    private static object Block(List<Line> lines, ref int i, int indent) =>
        lines[i].Text.StartsWith("- ", StringComparison.Ordinal) || lines[i].Text == "-"
            ? Seq(lines, ref i, indent)
            : Map(lines, ref i, indent);

    private static List<object?> Seq(List<Line> lines, ref int i, int indent)
    {
        var items = new List<object?>();
        while (i < lines.Count && lines[i].Indent == indent && (lines[i].Text.StartsWith("- ", StringComparison.Ordinal) || lines[i].Text == "-"))
        {
            var line = lines[i];
            var after = line.Text.Length > 1 ? line.Text[1..] : "";
            var content = after.TrimStart();
            if (content.Length == 0)
            {
                i++;
                items.Add(i < lines.Count && lines[i].Indent > indent ? Block(lines, ref i, lines[i].Indent) : null);
            }
            else if (!content.StartsWith('[') && !content.StartsWith('"') && !content.StartsWith('\'') && KeyColon(content) >= 0)
            {
                // "- name: X": the entry's map starts on the dash's line; its other keys line up under "name".
                var column = indent + 1 + (after.Length - content.Length);
                lines[i] = new Line(line.No, column, content);
                items.Add(Map(lines, ref i, column));
            }
            else
            {
                items.Add(Value(content));
                i++;
            }
        }
        return items;
    }

    private static object? Value(string text)
    {
        if (text.StartsWith('[') && text.EndsWith(']')) return Flow(text[1..^1]);
        return Unquote(text);
    }

    private static List<object?> Flow(string inner)
    {
        var items = new List<object?>();
        var sb = new StringBuilder();
        char? quote = null;
        var depth = 0;
        foreach (var c in inner)
        {
            if (quote is { } q) { sb.Append(c); if (c == q) quote = null; continue; }
            switch (c)
            {
                case '"' or '\'': quote = c; sb.Append(c); break;
                case '(' or '[' or '{': depth++; sb.Append(c); break;
                case ')' or ']' or '}': depth--; sb.Append(c); break;
                case ',' when depth <= 0: Flush(); break;
                default: sb.Append(c); break;
            }
        }
        Flush();
        return items;

        void Flush()
        {
            var item = sb.ToString().Trim();
            sb.Clear();
            if (item.Length > 0) items.Add(Unquote(item));
        }
    }

    private static string Unquote(string s)
    {
        if (s.Length >= 2 && s[0] == '"' && s[^1] == '"') return s[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\");
        if (s.Length >= 2 && s[0] == '\'' && s[^1] == '\'') return s[1..^1].Replace("''", "'");
        return s;
    }

    // The colon that ends a key: followed by a space or the end of the line.
    private static int KeyColon(string text)
    {
        for (var n = 0; n < text.Length; n++)
        {
            var c = text[n];
            if (c == ':' && (n == text.Length - 1 || text[n + 1] == ' ')) return n;
        }
        return -1;
    }

    // A # starts a comment at the line's start or after a space, outside quotes.
    private static string StripComment(string line)
    {
        char? quote = null;
        for (var n = 0; n < line.Length; n++)
        {
            var c = line[n];
            if (quote is { } q) { if (c == q) quote = null; continue; }
            if (c is '"' or '\'' && (n == 0 || line[n - 1] is ' ' or ':' or '[' or ',')) { quote = c; continue; }
            if (c == '#' && (n == 0 || line[n - 1] == ' ')) return line[..n];
        }
        return line;
    }

    private sealed class GroupFormatException(string message) : Exception(message);
}
