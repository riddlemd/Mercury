using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Mercury.Core.Preview;

/// <summary>A <c>::name{key="value"}</c> directive a reply carries, with its attributes (untrusted model output).</summary>
public sealed record PreviewDirective(string Name, IReadOnlyDictionary<string, string> Attrs, string Source)
{
    public const int MinHeight = 120, MaxHeight = 1200;

    /// <summary>A workspace file: shown live when it is a page, else as a card that opens in the pane.</summary>
    public string? File => Attr("file");

    /// <summary>A web address (Mercury's addition to the reference client's <c>file</c>): a card that opens in the pane.</summary>
    public string? Url => Attr("url") is { } u && (u.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || u.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) ? u : null;

    /// <summary>The starting height of a live frame; measurement of the page itself always wins. Null when absent or not a whole number.</summary>
    public int? Height => int.TryParse(Attr("height"), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var h)
        ? Math.Clamp(h, MinHeight, MaxHeight) : null;

    private string? Attr(string key) => Attrs.TryGetValue(key, out var v) && v.Trim().Length > 0 ? v.Trim() : null;
}

/// <summary>A run of a paragraph: prose, or a directive written in it.</summary>
public sealed record DirectiveSegment(string? Prose, PreviewDirective? Directive);

/// <summary>A reply with each preview directive swapped for a plain-word token.</summary>
public sealed record PreviewExtraction(string Text, IReadOnlyList<PreviewDirective> Directives, string Prefix);

/// <summary>
/// The <c>::preview{file="…"}</c> directive, read the way the reference client reads transcript directives: it is
/// recognised wherever it starts a word (so <c>std::vector</c> is not one), the brace body is capped, attributes are
/// <c>key="value"</c> pairs (single quotes tolerated), and one that is half-written stays the text it is.
/// </summary>
public static partial class PreviewDirectives
{
    /// <summary>The brace body's cap: a signed CDN address alone can run past 500 characters.</summary>
    public const int BodyMax = 2048;

    /// <summary>The only directive Mercury draws; another name stays text.</summary>
    public const string Name = "preview";

    [GeneratedRegex("(?<=^|\\s)::([a-z][a-z0-9-]{0,63})(?:\\{([^{}]{0,2048})\\})?", RegexOptions.CultureInvariant)]
    private static partial Regex Segment();

    [GeneratedRegex("([a-z][\\w-]{0,63})=(?:\"([^\"]*)\"|'([^']*)')", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Attribute();

    [GeneratedRegex(@"\\([!-/:-@\[-`{-~])")]
    private static partial Regex Escape();

    /// <summary>Splits a paragraph's text into prose and directives, in the order written; null when it holds none.</summary>
    public static IReadOnlyList<DirectiveSegment>? Split(string text)
    {
        if (!text.Contains("::", StringComparison.Ordinal) || text.Length > 4800) return null;
        var segments = new List<DirectiveSegment>();
        var cursor = 0;
        foreach (Match m in Segment().Matches(text))
        {
            // A brace the attribute group refused (unclosed, or past the cap) means half a directive: leave it as text.
            if (!m.Groups[2].Success && m.Index + m.Length < text.Length && text[m.Index + m.Length] == '{') continue;
            if (m.Index > cursor) segments.Add(new(text[cursor..m.Index], null));
            segments.Add(new(null, new PreviewDirective(m.Groups[1].Value, ParseAttributes(m.Groups[2].Success ? m.Groups[2].Value : null), m.Value)));
            cursor = m.Index + m.Length;
        }
        if (segments.Count == 0) return null;
        if (cursor < text.Length) segments.Add(new(text[cursor..], null));
        return segments;
    }

    private static Dictionary<string, string> ParseAttributes(string? body)
    {
        var attrs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match m in Attribute().Matches(body ?? ""))
        {
            var value = m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;
            // A model copies the <https://…> autolink form into attributes, and escapes `_` it was told to protect.
            var unwrapped = Regex.Match(value, @"^<(https?://[^<>\s]+)>$");
            attrs[m.Groups[1].Value.ToLowerInvariant()] = Escape().Replace(unwrapped.Success ? unwrapped.Groups[1].Value : value, "$1");
        }
        return attrs;
    }

    private static readonly Regex s_fence = new(@"^[ ]{0,3}(`{3,}|~{3,})", RegexOptions.Compiled);
    private static readonly Regex s_codeSpan = new(@"(`+)(?:.+?)\1(?!`)", RegexOptions.Compiled);

    /// <summary>Lifts each preview directive that names a file or an address out of the reply (code is never read), so markdown
    /// can't mangle its attributes; <see cref="Restore"/> puts the widgets back into the rendered page.</summary>
    public static PreviewExtraction Extract(string markdown)
    {
        var prefix = "mercurypreview";
        while (markdown.Contains(prefix, StringComparison.Ordinal)) prefix += "q";
        if (!markdown.Contains("::preview", StringComparison.Ordinal)) return new(markdown, [], prefix);

        var found = new List<PreviewDirective>();
        var output = new StringBuilder(markdown.Length);
        string? fence = null;
        var lines = markdown.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var open = s_fence.Match(line);
            if (open.Success)
            {
                var marker = open.Groups[1].Value[0];
                if (fence is null) fence = marker.ToString();
                else if (marker.ToString() == fence) fence = null;
            }
            else if (fence is null && line.Contains("::preview", StringComparison.Ordinal))
            {
                line = Lift(line, found, prefix);
            }
            output.Append(line);
            if (i < lines.Length - 1) output.Append('\n');
        }
        return new(output.ToString(), found, prefix);
    }

    private static string Lift(string line, List<PreviewDirective> found, string prefix)
    {
        var code = s_codeSpan.Matches(line).Select(m => (m.Index, End: m.Index + m.Length)).ToList();
        return Segment().Replace(line, m =>
        {
            if (code.Any(c => m.Index >= c.Index && m.Index < c.End)) return m.Value;
            if (m.Groups[1].Value != Name || !m.Groups[2].Success) return m.Value;
            var directive = new PreviewDirective(Name, ParseAttributes(m.Groups[2].Value), m.Value);
            if (directive.File is null && directive.Url is null) return m.Value;
            found.Add(directive);
            return $"{prefix}{found.Count - 1}z";
        });
    }

    /// <summary>Puts the directives' widgets back where their tokens stand in rendered HTML.</summary>
    public static string Restore(string html, PreviewExtraction extraction, Func<PreviewDirective, string> render)
    {
        if (extraction.Directives.Count == 0) return html;
        return Regex.Replace(html, Regex.Escape(extraction.Prefix) + @"(\d+)z", m =>
            int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) is var n && n < extraction.Directives.Count
                ? render(extraction.Directives[n]) : m.Value);
    }

    /// <summary>
    /// The markup a directive leaves in the reply: a bar with the name and an "Open in pane" button, and for a page a
    /// slot the page fills with a sandboxed frame once the reply has stopped streaming (a half-written file renders as
    /// garbage that never corrects itself). The page does this; Blazor only owns the bar.
    /// </summary>
    public static string WidgetHtml(PreviewDirective directive)
    {
        static string E(string s) => WebUtility.HtmlEncode(s);
        var file = directive.File;
        var url = directive.Url;
        var live = file is not null && PreviewTargets.Classify(file) == PreviewKind.Html;
        var target = file ?? url!;
        var name = file is not null ? System.IO.Path.GetFileName(file.TrimEnd('/')) : url!;
        var pane = file is null || PreviewTargets.OpensInPane(file);
        var attrs = new StringBuilder($"data-target=\"{E(target)}\" data-kind=\"{(live ? "frame" : file is not null ? "file" : "url")}\"");
        if (directive.Height is { } h) attrs.Append($" data-height=\"{h}\"");
        var slot = live ? "<span class=\"pd-frame\"></span>" : "";
        var paneButton = pane ? "<button type=\"button\" class=\"pd-pane\" title=\"Open in the preview pane\">Open in pane</button>" : "";
        var external = file is not null ? "Show in Finder" : "Open in browser";
        return $"<span class=\"preview-directive\" {attrs}>{slot}<span class=\"pd-bar\"><svg class=\"file-icon\" viewBox=\"0 0 24 24\"><path d=\"M14 3H7a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h10a2 2 0 0 0 2-2V8z\"/><path d=\"M14 3v5h5\"/></svg><span class=\"pd-name\" title=\"{E(target)}\">{E(name)}</span>{paneButton}<button type=\"button\" class=\"pd-external\">{external}</button></span></span>";
    }
}
