using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Mercury.Core.Chat;

/// <summary>One run of terminal text with the style the escape codes before it set.</summary>
public sealed record AnsiSegment(string Text, bool Bold, string? Color);

/// <summary>
/// Terminal output with ANSI escape codes, read as the reference client does (<c>lib/ansi.ts</c>): colour and bold
/// codes style the text, every other escape sequence is dropped so it never shows as raw <c>[32m</c> noise.
/// </summary>
public static partial class Ansi
{
    private static readonly Dictionary<int, string> s_colors = new()
    {
        [30] = "black", [31] = "red", [32] = "green", [33] = "yellow", [34] = "blue", [35] = "magenta", [36] = "cyan", [37] = "white",
        [90] = "bright-black", [91] = "bright-red", [92] = "bright-green", [93] = "bright-yellow", [94] = "bright-blue",
        [95] = "bright-magenta", [96] = "bright-cyan", [97] = "bright-white",
    };

    // CSI = ESC '[' params final; only SGR (final 'm') styles text, the rest are consumed so they don't leak.
    [GeneratedRegex(@"\x1b\[([\d;]*)([\x40-\x7e])")]
    private static partial Regex Csi();

    // Other escapes carry no text worth keeping: OSC strings (a window title, up to BEL or ST) first, then charset
    // picks (ESC ( B, which tput's reset emits), then single-character escapes.
    [GeneratedRegex(@"\x1b\][^\x07\x1b]*(?:\x07|\x1b\\)|\x1b[()][0-9A-Za-z]|\x1b[@-Z\\-_]")]
    private static partial Regex OtherEscape();

    public static bool HasCodes(string text) => text.Contains("\x1b[", StringComparison.Ordinal);

    public static IReadOnlyList<AnsiSegment> Parse(string input)
    {
        var segments = new List<AnsiSegment>();
        if (string.IsNullOrEmpty(input)) return segments;
        var cleaned = OtherEscape().Replace(input, "");
        var bold = false;
        string? color = null;
        void Push(string text)
        {
            if (text.Length == 0) return;
            if (segments.Count > 0 && segments[^1].Bold == bold && segments[^1].Color == color)
                segments[^1] = segments[^1] with { Text = segments[^1].Text + text };
            else segments.Add(new AnsiSegment(text, bold, color));
        }
        var cursor = 0;
        foreach (Match match in Csi().Matches(cleaned))
        {
            if (match.Index > cursor) Push(cleaned[cursor..match.Index]);
            cursor = match.Index + match.Length;
            if (match.Groups[2].Value != "m") continue;
            var codes = match.Groups[1].Value.Split(';').Select(p => p.Length == 0 ? 0 : int.TryParse(p, out var n) ? n : -1).ToArray();
            for (var i = 0; i < codes.Length; i++)
            {
                switch (codes[i])
                {
                    case 0: bold = false; color = null; break;
                    case 1: bold = true; break;
                    case 22: bold = false; break;
                    case 39: color = null; break;
                    // 256-colour and true-colour pick a colour this view doesn't paint; skip their arguments.
                    case 38: i += i + 1 < codes.Length && codes[i + 1] == 5 ? 2 : i + 1 < codes.Length && codes[i + 1] == 2 ? 4 : 0; break;
                    case var code when s_colors.TryGetValue(code, out var named): color = named; break;
                }
            }
        }
        if (cursor < cleaned.Length) Push(cleaned[cursor..]);
        return segments;
    }

    /// <summary>
    /// What a shell tool's card shows: its output text as the terminal printed it (the reference client's
    /// <c>toolDetailText</c>), or null for any other tool or a result with no output field.
    /// </summary>
    public static string? TerminalOutput(string toolName, string? result)
    {
        if (toolName is not ("terminal" or "execute_code") || string.IsNullOrWhiteSpace(result)) return null;
        JsonObject? record;
        try { record = JsonNode.Parse(result) as JsonObject; }
        catch (System.Text.Json.JsonException) { return HasCodes(result) ? result : null; }
        if (record is null) return null;
        var output = new[] { "output", "stdout", "stderr" }.Select(k => record[k]).OfType<JsonValue>()
            .Select(v => v.TryGetValue<string>(out var s) ? s : null).FirstOrDefault(s => !string.IsNullOrEmpty(s));
        var lines = record["lines"] is JsonArray array ? string.Join('\n', array.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null).OfType<string>()) : "";
        var text = new StringBuilder();
        if (!string.IsNullOrEmpty(output)) text.Append(output);
        if (lines.Length > 0) text.Append(text.Length > 0 ? "\n" : "").Append(lines);
        return text.Length > 0 ? text.ToString() : null;
    }
}
