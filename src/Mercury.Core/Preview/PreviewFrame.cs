using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mercury.Core.Preview;

/// <summary>
/// How a document is framed so it can run without touching the app. A page shown in the pane or in a reply lives in an
/// iframe with an opaque origin (<c>sandbox</c> without <c>allow-same-origin</c>): its scripts run, but it can't reach the
/// app's page, its bridge, its storage or its cookies.
/// </summary>
public static partial class PreviewFrame
{
    public const string SizeMessage = "mercury-preview-size";

    /// <summary>The CSP a page from another machine is held to: no network, only what it carries inline, and no script
    /// except Mercury's own (the one carrying the <paramref name="nonce"/>, when there is one).</summary>
    public static string RemoteCsp(string? nonce = null) =>
        "default-src 'none'; base-uri 'none'; form-action 'none'; img-src data:; media-src data:; font-src data:; style-src 'unsafe-inline'"
        + (nonce is null ? "" : $"; script-src 'nonce-{nonce}'");

    /// <summary>
    /// The <c>sandbox</c> attribute for a target. A local page runs its scripts in an opaque origin; a page another
    /// machine's agent wrote runs with none (the reference client strips its scripts). A web address keeps its own origin
    /// (many sites need it) unless that origin is the app's own, which would hand it the app. A PDF is data for the
    /// viewer, which refuses a sandboxed frame.
    /// </summary>
    public static string? Sandbox(PreviewTarget target, bool remote, string? appOrigin) => target.Kind switch
    {
        PreviewKind.Html => remote ? "" : "allow-scripts",
        PreviewKind.Url => SameOrigin(target.Location, appOrigin) ? "allow-scripts allow-forms" : "allow-scripts allow-forms allow-same-origin",
        _ => null,
    };

    private static bool SameOrigin(string url, string? appOrigin)
    {
        if (appOrigin is null) return true; // unknown: treat it as ours, the safe answer
        return Uri.TryCreate(url, UriKind.Absolute, out var a) && Uri.TryCreate(appOrigin, UriKind.Absolute, out var b)
            && string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase) && a.Port == b.Port;
    }

    /// <summary>A page from another machine, with the CSP first so nothing it carries can load or run.</summary>
    public static string WithRemoteCsp(string html, string? nonce = null) =>
        $"<meta http-equiv=\"Content-Security-Policy\" content=\"{RemoteCsp(nonce)}\">{html}";

    /// <summary>A theme token's value, kept to what a CSS value needs: nothing that could close the style block.</summary>
    private static string Safe(string value) => Regex.Replace(value, @"[<>{};\\]", "");

    /// <summary>The style that makes a widget read as part of the app: its colours, scheme and font, no margin, a
    /// transparent background. The page's own styles come after it and win.</summary>
    public static string ThemePrelude(IReadOnlyDictionary<string, string> vars, string font, string scheme)
    {
        var tokens = string.Join(';', vars.Where(v => Regex.IsMatch(v.Key, @"^--[a-z-]{1,40}$")).Select(v => $"{v.Key}:{Safe(v.Value)}"));
        var fontRule = Safe(font).Length > 0 ? $"font-family:{Safe(font)};" : "";
        var colorScheme = scheme == "light" ? "light" : "dark";
        return $"<style>:root{{color-scheme:{colorScheme};{tokens}}}html,body{{margin:0;padding:0;background:transparent;color:var(--foreground,inherit);{fontRule}}}</style>";
    }

    /// <summary>Reports the page's height to the app: a sandboxed frame can say how tall it is and nothing else.</summary>
    public static string MeasureScript(string token, string? nonce = null) =>
        Open(nonce) + "(function(){var t=" + JsonSerializer.Serialize(token) + ";var last=0;function post(){var d=document.documentElement,b=document.body;"
        + "var h=Math.max(d?d.scrollHeight:0,b?b.scrollHeight:0);if(Math.abs(h-last)>1){last=h;parent.postMessage({type:" + JsonSerializer.Serialize(SizeMessage)
        + ",token:t,height:h},\"*\")}}if(typeof ResizeObserver===\"function\"){var ro=new ResizeObserver(post);ro.observe(document.documentElement);"
        + "if(document.body)ro.observe(document.body)}addEventListener(\"load\",post);post()})()</script>";

    /// <summary>The reference client's <c>window.hermes.send</c> lets a widget type a hidden prompt into the chat. Mercury
    /// has no such channel, so the widget gets the explicit refusal the reference client gives when nothing took the prompt
    /// (rather than a missing function that throws).</summary>
    public static string HermesStub(string? nonce = null) =>
        Open(nonce) + "window.hermes={send:function(){return Promise.resolve({ok:false,error:\"undelivered\"})},maxLength:500}</script>";

    private static string Open(string? nonce) => nonce is null ? "<script>" : $"<script nonce=\"{nonce}\">";

    /// <summary>The page as a reply shows it: the theme first (so the page's own styles win), then the measuring script
    /// before <c>&lt;/body&gt;</c> when there is one, else at the end.</summary>
    public static string InlineChrome(string html, string token, string prelude, string? nonce = null)
    {
        var scripts = MeasureScript(token, nonce) + HermesStub(nonce);
        var close = Regex.Match(html, @"</body\s*>", RegexOptions.IgnoreCase | RegexOptions.RightToLeft);
        return prelude + (close.Success ? html.Insert(close.Index, scripts) : html + scripts);
    }

    /// <summary>The driver the agent acts through: the page-side engine (<c>wwwroot/js/preview-drive.js</c>'s <c>frameEngine</c>) run
    /// with this frame's token, before <c>&lt;/body&gt;</c> when there is one, else at the end. The engine answers only messages
    /// from its parent carrying the token and gives the page nothing it didn't have: it lives in the sandboxed frame, whose opaque
    /// origin still keeps it away from the app. An engine that could close the script block is refused (the page is left as it was).</summary>
    public static string WithDriver(string html, string engineSource, string token)
    {
        if (engineSource.Contains("</script", StringComparison.OrdinalIgnoreCase) || engineSource.Length == 0) return html;
        var script = "<script>(" + engineSource + ")(" + JsonSerializer.Serialize(token) + ")</script>";
        var close = Regex.Match(html, @"</body\s*>", RegexOptions.IgnoreCase | RegexOptions.RightToLeft);
        return close.Success ? html.Insert(close.Index, script) : html + script;
    }

    /// <summary>The height a frame's report asks for, clamped to the band; null for a report that isn't ours, carries another
    /// frame's token, or isn't a sane number (anything inside the sandbox can post a message).</summary>
    public static int? HeightFromReport(string? type, string? token, string expectedToken, double height)
    {
        if (type != SizeMessage || token != expectedToken) return null;
        if (!double.IsFinite(height) || height <= 0) return null;
        return (int)Math.Clamp(Math.Round(height), PreviewDirective.MinHeight, PreviewDirective.MaxHeight);
    }
}
