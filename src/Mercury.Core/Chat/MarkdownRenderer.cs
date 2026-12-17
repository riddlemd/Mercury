using Markdig;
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
        return document.ToHtml(s_pipeline);
    }
}
