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
        var document = Markdown.Parse(markdown, s_pipeline);
        foreach (var link in document.Descendants<LinkInline>())
        {
            if (link.IsImage) continue;
            var url = link.Url ?? "";
            // Only web and mail links stay clickable; anything else (javascript:, file:) renders as plain text.
            if (!(url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                  || url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase)))
                link.Url = "";
            link.GetAttributes().AddClass("ext-link");
        }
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
        return writer.ToString();
    }

    /// <summary>The copy button every code block carries (the reference client's "Copy code").</summary>
    public const string CopyButton =
        """<button type="button" class="code-copy" aria-label="Copy code" title="Copy code"><svg viewBox="0 0 24 24"><rect x="9" y="9" width="13" height="13" rx="2"/><path d="M5 15H4a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2h9a2 2 0 0 1 2 2v1"/></svg></button>""";

    /// <summary>Whether a fence's language asks for a diagram.</summary>
    public static bool IsDiagram(string? info) => string.Equals(info?.Trim(), "mermaid", StringComparison.OrdinalIgnoreCase);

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
