using Markdig;
using Markdig.Renderers;
using Markdig.Renderers.Html;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Mercury.Core.Chat;

/// <summary>
/// Markdown to HTML for message text. Raw HTML in a message is shown as text, never rendered: transcripts carry
/// whatever the model or a tool produced. Links get a marker class the page uses to open them in the system browser.
/// </summary>
public static class MarkdownRenderer
{
    private static readonly MarkdownPipeline s_pipeline = new MarkdownPipelineBuilder()
        .DisableHtml()
        .UseEmphasisExtras()
        .UsePipeTables()
        .UseTaskLists()
        .UseAutoLinks()
        .UseListExtras()
        .UseSoftlineBreakAsHardlineBreak()
        .Build();

    public static string ToHtml(string markdown)
    {
        // Formulas leave the text before markdown runs (it would eat their `_` and `*`) and return as page-typeset elements.
        // A ::preview directive leaves the text the same way: its attributes are data, and markdown would mangle them.
        var previews = Preview.PreviewDirectives.Extract(markdown);
        var math = MathText.Extract(previews.Text);
        var document = Markdown.Parse(ReplyFiles.RewriteMedia(math.Text), s_pipeline);
        foreach (var auto in document.Descendants<AutolinkInline>().ToList())
            if (ReplyFiles.MediaPath(auto.Url) is { } handed) auto.ReplaceBy(new HtmlInline(FileCard(handed)));
        foreach (var link in document.Descendants<LinkInline>().ToList())
        {
            if (link.IsImage) continue;
            var url = link.Url ?? "";
            if (ReplyFiles.LinkPath(url) is { } path)
            {
                link.Url = "";
                link.GetAttributes().AddClass("file-ref");
                link.GetAttributes().AddProperty("data-path", path);
                link.GetAttributes().AddProperty("title", path);
                continue;
            }
            // Only web and mail links stay clickable; anything else (javascript:, data:) renders as plain text.
            if (!(url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                  || url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)))
                link.Url = "";
            link.GetAttributes().AddClass("ext-link");
            if (LinkChips.Classify(url) is { } chip) MarkChip(link, chip);
        }
        LinkBarePaths(document);
        foreach (var image in document.Descendants<LinkInline>().Where(l => l.IsImage))
            image.Url = ""; // remote images would load without asking; show the alt text instead
        foreach (var code in document.Descendants<FencedCodeBlock>())
            if (!string.IsNullOrWhiteSpace(code.Info)) code.GetAttributes().AddProperty("data-lang", code.Info.Trim());
        using var writer = new StringWriter();
        var renderer = new HtmlRenderer(writer);
        s_pipeline.Setup(renderer);
        renderer.ObjectRenderers.Replace<CodeBlockRenderer>(new WrappedCodeBlockRenderer());
        renderer.Render(document);
        writer.Flush();
        return Preview.PreviewDirectives.Restore(MathText.Restore(writer.ToString(), math), previews, Preview.PreviewDirectives.WidgetHtml);
    }

    // A GitHub pull request / issue or Linear issue link: the page draws it as a chip and, where the gateway can say,
    // adds its state. A label that only restates the target becomes the chip's own words; any other label stays.
    private static void MarkChip(LinkInline link, LinkChip chip)
    {
        var attrs = link.GetAttributes();
        attrs.AddClass("link-chip");
        attrs.AddProperty("data-chip", chip.KindName);
        attrs.AddProperty("data-chip-key", chip.Key);
        if (chip.Kind == ChipKind.Linear)
        {
            attrs.AddProperty("data-workspace", chip.Workspace);
            attrs.AddProperty("data-identifier", chip.Identifier);
        }
        else
        {
            attrs.AddProperty("data-owner", chip.Owner);
            attrs.AddProperty("data-repo", chip.Repo);
            attrs.AddProperty("data-number", chip.Number.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        if (link.Descendants().Any(d => d is not LiteralInline)) return; // emphasis or code in the label: the author's words
        if (!LinkChips.IsRestated(string.Concat(link.Descendants<LiteralInline>().Select(l => l.Content.ToString())), chip)) return;
        link.Clear();
        link.AppendChild(new LiteralInline(chip.Label));
    }

    /// <summary>The copy button every code block carries (the reference client's "Copy code").</summary>
    public const string CopyButton =
        """<button type="button" class="code-copy" aria-label="Copy code" title="Copy code"><svg viewBox="0 0 24 24"><rect x="9" y="9" width="13" height="13" rx="2"/><path d="M5 15H4a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2h9a2 2 0 0 1 2 2v1"/></svg></button>""";

    /// <summary>Whether a fence's language asks for a diagram.</summary>
    public static bool IsDiagram(string? info) => string.Equals(info?.Trim(), "mermaid", StringComparison.OrdinalIgnoreCase);

    private static readonly string s_home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    // The file a MEDIA line hands over, as a card the page opens (click), reveals (the magnifier or ⌘-click) and, for
    // an image, fills with a thumbnail. Raw HTML in messages stays disabled: this markup is built here, escaped.
    private static string FileCard(string path)
    {
        var name = Path.GetFileName(path.TrimEnd('/'));
        var dir = Path.GetDirectoryName(path) ?? "";
        if (dir.StartsWith(s_home + "/", StringComparison.Ordinal) || dir == s_home) dir = "~" + dir[s_home.Length..];
        var kind = ReplyFiles.IsImage(path) ? "image" : "file";
        string E(string s) => System.Net.WebUtility.HtmlEncode(s);
        return $"""<span class="file-card" data-path="{E(path)}" data-kind="{kind}" role="button" tabindex="0" title="Open {E(path)}"><svg class="file-icon" viewBox="0 0 24 24"><path d="M14 3H7a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h10a2 2 0 0 0 2-2V8z"/><path d="M14 3v5h5"/></svg><span class="file-card-text"><span class="file-card-name">{E(name)}</span><span class="file-card-dir">{E(dir)}</span></span><button type="button" class="icon-action file-card-reveal" aria-label="Show in Finder" title="Show in Finder"><svg viewBox="0 0 24 24"><circle cx="11" cy="11" r="7"/><path d="m20 20-3.5-3.5"/></svg></button></span>""";
    }

    // A full path written in the text becomes a file link; text inside links and code (separate nodes) is left alone.
    private static void LinkBarePaths(MarkdownDocument document)
    {
        // The parser splits text at characters that might open emphasis (~, _, *), so "~/a_b.txt" can arrive as
        // several pieces; rejoin neighbours first or a path is cut where it is split.
        foreach (var container in document.Descendants<LeafBlock>().Select(b => b.Inline).OfType<ContainerInline>()
                     .Concat(document.Descendants<ContainerInline>()).Distinct().ToList())
        {
            var child = container.FirstChild;
            while (child is not null)
            {
                if (child is LiteralInline left && left.NextSibling is LiteralInline right)
                {
                    left.Content = new Markdig.Helpers.StringSlice(left.Content.ToString() + right.Content.ToString());
                    right.Remove();
                    continue;
                }
                child = child.NextSibling;
            }
        }
        foreach (var literal in document.Descendants<LiteralInline>().ToList())
        {
            if (literal.FirstParentOfType<LinkInline>() is not null) continue;
            var text = literal.Content.ToString();
            var spans = ReplyFiles.FindPaths(text);
            if (spans.Count == 0) continue;
            var at = 0;
            foreach (var (start, length) in spans)
            {
                if (start > at) literal.InsertBefore(new LiteralInline(text[at..start]));
                var path = text.Substring(start, length);
                var link = new LinkInline("", "");
                link.AppendChild(new LiteralInline(path));
                link.GetAttributes().AddClass("file-ref");
                link.GetAttributes().AddProperty("data-path", path);
                link.GetAttributes().AddProperty("title", path);
                literal.InsertBefore(link);
                at = start + length;
            }
            if (at < text.Length) literal.InsertBefore(new LiteralInline(text[at..]));
            literal.Remove();
        }
    }

    // Each code block sits in a wrapper the page decorates: the copy button, and for a mermaid fence the diagram,
    // which the page draws beside the source (the source stays for streaming, a failed parse, and copying).
    private sealed class WrappedCodeBlockRenderer : CodeBlockRenderer
    {
        protected override void Write(HtmlRenderer renderer, CodeBlock obj)
        {
            renderer.EnsureLine();
            renderer.Write(obj is FencedCodeBlock fenced && IsDiagram(fenced.Info) ? "<div class=\"code-block\" data-diagram>" : "<div class=\"code-block\">");
            renderer.Write(CopyButton);
            base.Write(renderer, obj);
            renderer.EnsureLine();
            renderer.WriteLine("</div>");
        }
    }
}
