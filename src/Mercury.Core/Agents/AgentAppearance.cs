using System.Globalization;
using System.Text.RegularExpressions;

namespace Mercury.Core.Agents;

/// <summary>What an agent's orb shows and what a person may type to change it: one letter or emoji, and a hex colour.</summary>
public static partial class AgentAppearance
{
    /// <summary>The most text elements (what a person sees as one character, an emoji sequence included) a glyph may hold.</summary>
    public const int MaxGlyphLength = 2;

    public const string GlyphTooLong = "The letter can be at most 2 characters (one emoji counts as 1).";
    public const string ColorInvalid = "Use a hex colour such as #3366cc or #36c.";

    [GeneratedRegex("^#(?:[0-9a-fA-F]{3}|[0-9a-fA-F]{6})$")]
    private static partial Regex Hex();

    /// <summary>What an orb shows: the agent's own <paramref name="glyph"/> when it set one, else the first character of
    /// <paramref name="fallbackText"/> in capitals, else "?".</summary>
    public static string Letter(string? glyph, string? fallbackText)
    {
        if (!string.IsNullOrWhiteSpace(glyph)) return glyph.Trim();
        var text = fallbackText ?? string.Empty;
        if (text.Length == 0) return "?";
        return StringInfo.GetNextTextElement(text).ToUpperInvariant();
    }

    /// <summary>The glyph a person typed made storable: trimmed, exactly as typed (case kept). Null glyph with no problem
    /// means clear it; a problem means refuse it.</summary>
    public static (string? Glyph, string? Problem) CheckGlyph(string? typed)
    {
        var text = typed?.Trim() ?? string.Empty;
        if (text.Length == 0) return (null, null);
        return new StringInfo(text).LengthInTextElements > MaxGlyphLength ? (null, GlyphTooLong) : (text, null);
    }

    /// <summary>The colour a person typed made storable: <c>#rgb</c> or <c>#rrggbb</c> in any case, as lower-case <c>#rrggbb</c>.</summary>
    public static (string? Color, string? Problem) CheckColor(string? typed)
    {
        var text = typed?.Trim() ?? string.Empty;
        if (!Hex().IsMatch(text)) return (null, ColorInvalid);
        var digits = text[1..].ToLowerInvariant();
        if (digits.Length == 3) digits = string.Concat(digits.Select(c => $"{c}{c}"));
        return ($"#{digits}", null);
    }

    /// <summary>The colour as a native colour input needs it (<c>#rrggbb</c>), or <paramref name="fallback"/> when it isn't a hex colour.</summary>
    public static string HexOr(string? color, string fallback = "#808080") => CheckColor(color).Color ?? fallback;

    /// <summary>True when <paramref name="color"/> is set and is none of the preset swatches.</summary>
    public static bool IsCustom(string? color, IEnumerable<string> presets) =>
        !string.IsNullOrWhiteSpace(color) && !presets.Contains(color, StringComparer.OrdinalIgnoreCase);

    /// <summary>The glyph the agent's appearance holds, or null.</summary>
    internal static string? Read(System.Text.Json.Nodes.JsonObject? bot) =>
        bot?["glyph"] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;
}
