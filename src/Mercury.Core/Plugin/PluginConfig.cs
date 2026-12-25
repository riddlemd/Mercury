namespace Mercury.Core.Plugin;

/// <summary>
/// Whether an agent's <c>config.yaml</c> turns a plugin on, read straight from the file: listed in <c>plugins.enabled</c> and not in
/// <c>plugins.disabled</c> (Hermes's own rule for a user plugin, <c>gate_manifest</c>). Asking Hermes instead scans its whole plugin
/// catalogue per agent, which takes many seconds on a slow machine. Only the plain shapes Hermes itself writes are read; anything
/// else gives null so the caller asks Hermes.
/// </summary>
public static class PluginConfig
{
    public static bool? IsOn(string? configYaml, string key)
    {
        if (string.IsNullOrEmpty(configYaml)) return null;
        var lines = configYaml.Replace("\r\n", "\n").Split('\n');
        var top = Enumerable.Range(0, lines.Length).Where(i => IsContent(lines[i]) && Indent(lines[i]) == 0).ToList();
        var starts = top.Where(i => KeyOf(lines[i]) == "plugins").ToList();
        if (starts.Count != 1 || ValueOf(lines[starts[0]]).Length > 0) return null;
        var start = starts[0];
        var end = top.FirstOrDefault(i => i > start, lines.Length);
        var block = lines[(start + 1)..end];

        var childIndent = block.Where(IsContent).Select(Indent).DefaultIfEmpty(0).First();
        // A missing allow-list means Hermes hasn't settled it yet (its config migration fills it in): ask Hermes.
        if (!ListOf(block, childIndent, "enabled", out var enabled) || enabled is null) return null;
        if (!ListOf(block, childIndent, "disabled", out var disabled)) return null;
        return enabled.Contains(key) && !(disabled?.Contains(key) ?? false);
    }

    // False when the list is there but not in a shape this reader is sure of; true with null items when it is absent.
    private static bool ListOf(string[] block, int indent, string name, out HashSet<string>? items)
    {
        items = null;
        var at = Array.FindIndex(block, l => IsContent(l) && Indent(l) == indent && KeyOf(l) == name);
        if (at < 0) return true;
        if (Array.FindIndex(block, at + 1, l => IsContent(l) && Indent(l) == indent && KeyOf(l) == name) >= 0) return false;
        var value = ValueOf(block[at]);
        if (value.Length > 0)
        {
            if (value[0] != '[' || value[^1] != ']') return false;
            items = [.. value[1..^1].Split(',').Select(Unquote).Where(v => v.Length > 0)];
            return true;
        }
        items = new HashSet<string>(StringComparer.Ordinal);
        for (var i = at + 1; i < block.Length; i++)
        {
            var line = block[i];
            if (!IsContent(line)) continue;
            var trimmed = line.TrimStart();
            if (Indent(line) < indent || (Indent(line) == indent && !trimmed.StartsWith("- ", StringComparison.Ordinal))) break;
            if (!trimmed.StartsWith("- ", StringComparison.Ordinal)) return false;
            var item = Unquote(StripComment(trimmed[2..]));
            if (item.Length == 0 || item[0] is '*' or '&' or '[' or '{') return false;
            items.Add(item);
        }
        return true;
    }

    private static bool IsContent(string line) => line.Trim().Length > 0 && !line.TrimStart().StartsWith('#');

    private static int Indent(string line) => line.Length - line.TrimStart(' ').Length;

    private static string KeyOf(string line)
    {
        var t = line.Trim();
        var colon = t.IndexOf(':');
        return colon > 0 && !t.StartsWith("- ", StringComparison.Ordinal) ? t[..colon].Trim() : "";
    }

    private static string ValueOf(string line)
    {
        var t = line.Trim();
        var colon = t.IndexOf(':');
        return colon < 0 ? "" : StripComment(t[(colon + 1)..]).Trim();
    }

    private static string StripComment(string value)
    {
        var hash = value.IndexOf(" #", StringComparison.Ordinal);
        return (hash >= 0 ? value[..hash] : value).Trim();
    }

    private static string Unquote(string value)
    {
        var v = value.Trim();
        return v.Length >= 2 && v[0] == v[^1] && v[0] is '"' or '\'' ? v[1..^1].Trim() : v;
    }
}
