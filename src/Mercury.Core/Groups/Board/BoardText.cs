using System.Net;
using System.Text.RegularExpressions;

namespace Mercury.Core.Groups.Board;

/// <summary>
/// Card text between the board's HTML and the plain text people type: a description or comment is edited as plain text (blank line =
/// new paragraph) and stored as the HTML the board holds, escaped, in the same shape the agent-side board tools write.
/// </summary>
public static partial class BoardText
{
    /// <summary>The board's HTML as readable text: paragraphs and list items on their own lines, tags dropped, entities decoded.</summary>
    public static string ToPlain(string html)
    {
        var text = LineBreak().Replace(html, "\n");
        text = ListItem().Replace(text, "\n- ");
        text = BlockEnd().Replace(text, "\n\n");
        text = Tag().Replace(text, "");
        text = WebUtility.HtmlDecode(text).Replace('\u00a0', ' ').Replace("\r\n", "\n", StringComparison.Ordinal);
        text = TrailingSpace().Replace(text, "\n");
        return ManyBlankLines().Replace(text, "\n\n").Trim();
    }

    /// <summary>Typed text as the HTML the board stores: blank lines split paragraphs, single line breaks become <c>&lt;br&gt;</c>, markup is escaped.</summary>
    public static string ToHtml(string text)
    {
        var paragraphs = ParagraphBreak().Split(text.Replace("\r\n", "\n", StringComparison.Ordinal).Trim())
            .Select(p => p.Trim()).Where(p => p.Length > 0);
        return string.Concat(paragraphs.Select(p => "<p>" + string.Join("<br>", p.Split('\n').Select(l => Escape(l.Trim()))) + "</p>"));
    }

    /// <summary>Whether the typed text is still what the board's HTML says (so an untouched description is never rewritten and flattened).</summary>
    public static bool Unchanged(string html, string text) => ToPlain(html) == ToPlain(ToHtml(text));

    private static string Escape(string line) => line.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal);

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex LineBreak();

    [GeneratedRegex(@"<li[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex ListItem();

    [GeneratedRegex(@"</(p|div|h[1-6]|ul|ol|blockquote|pre)>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockEnd();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex Tag();

    [GeneratedRegex(@"[ \t]+\n")]
    private static partial Regex TrailingSpace();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex ManyBlankLines();

    [GeneratedRegex(@"\n[ \t]*\n\s*")]
    private static partial Regex ParagraphBreak();
}
