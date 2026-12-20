namespace Mercury.Core.Peers;

/// <summary>
/// Removes one peer from a config.yaml's <c>bot_peers</c> section as text, keeping every other line as it was. The dashboard's
/// merging save can add and change a peer but never drop one (<c>docs/peer-links-protocol.md</c> §3), so Unlink rewrites the
/// raw file. Only the block form Hermes itself writes is edited; anything else returns null so nothing is guessed.
/// </summary>
public static class PeerConfigText
{
    /// <summary>The text without <paramref name="name"/>'s entry (an emptied section becomes <c>bot_peers: {}</c>); the same
    /// text when there is no such entry; null when the section is in a form this won't rewrite (flow style with entries).</summary>
    public static string? RemovePeer(string yaml, string name)
    {
        var newline = yaml.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = yaml.Split(newline).ToList();
        var head = lines.FindIndex(l => l.StartsWith("bot_peers:", StringComparison.Ordinal));
        if (head < 0) return yaml;
        var rest = StripComment(lines[head]["bot_peers:".Length..]).Trim();
        if (rest.Length > 0) return rest == "{}" ? yaml : null;

        // The section: every following line that is blank, a comment or indented.
        var end = head + 1;
        while (end < lines.Count && (lines[end].Trim().Length == 0 || lines[end].StartsWith(' ') || lines[end].StartsWith('\t'))) end++;
        // A final newline leaves an empty last element: it is the file's end, not part of the section.
        while (end > head + 1 && lines[end - 1].Trim().Length == 0) end--;

        int? childIndent = null;
        int? at = null;
        for (var i = head + 1; i < end; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
            var indent = lines[i].Length - trimmed.Length;
            childIndent ??= indent;
            if (indent == childIndent && KeyOf(trimmed) == name) { at = i; break; }
        }
        if (at is not { } start || childIndent is not { } child) return yaml;

        // The entry: its key line and every line indented deeper (blank lines inside it included).
        var stop = start + 1;
        while (stop < end)
        {
            var trimmed = lines[stop].TrimStart();
            if (trimmed.Length > 0 && lines[stop].Length - trimmed.Length <= child) break;
            stop++;
        }
        lines.RemoveRange(start, stop - start);
        end -= stop - start;

        var anyLeft = lines.Skip(head + 1).Take(end - head - 1).Any(l => l.Trim().Length > 0 && !l.TrimStart().StartsWith('#'));
        if (!anyLeft)
        {
            // Only comments or blanks remain: an empty mapping, written as Hermes writes one.
            lines.RemoveRange(head + 1, end - head - 1);
            lines[head] = "bot_peers: {}";
        }
        return string.Join(newline, lines);
    }

    private static string? KeyOf(string trimmed)
    {
        var colon = trimmed.IndexOf(':');
        if (colon <= 0) return null;
        var key = trimmed[..colon].Trim();
        if (key.Length >= 2 && (key[0] == '\'' || key[0] == '"') && key[^1] == key[0]) key = key[1..^1];
        return key;
    }

    private static string StripComment(string value)
    {
        var hash = value.IndexOf(" #", StringComparison.Ordinal);
        return hash >= 0 ? value[..hash] : value;
    }
}
