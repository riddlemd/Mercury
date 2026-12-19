using System.Text.RegularExpressions;
using Mercury.Core.Chat;

namespace Mercury.Core.Preview;

/// <summary>What the pane can show: a page, an image, a PDF, or a web address.</summary>
public enum PreviewKind { Html, Image, Pdf, Url }

/// <summary>Where a previewed file lives: the chat it came from, on this Mac or a remote machine.</summary>
/// <param name="Gateway">The machine's id (<see cref="Gateway.GatewayRegistry.LocalId"/> for this Mac).</param>
/// <param name="Profile">The agent the chat belongs to (a remote read is scoped to it).</param>
/// <param name="SessionId">The chat, when it has one: a remote read names it so the gateway resolves the chat's own folder.</param>
/// <param name="Cwd">The chat's working folder, which a relative path in a reply is read against.</param>
public sealed record PreviewOrigin(string Gateway, string Profile, string? SessionId, string? Cwd)
{
    public bool IsLocal => Gateway == Mercury.Core.Gateway.GatewayRegistry.LocalId;

    public static PreviewOrigin Local { get; } = new(Mercury.Core.Gateway.GatewayRegistry.LocalId, "default", null, null);
}

/// <summary>One thing to show: a file's absolute path or a web address.</summary>
/// <param name="Location">The absolute path of a file, or the address of a page.</param>
/// <param name="Label">The name the tab carries (the file's name, or the address's host and path).</param>
/// <param name="Source">The text it was asked for as, so the same link toggles it closed again.</param>
public sealed record PreviewTarget(PreviewKind Kind, string Location, string Label, string Source)
{
    public bool IsFile => Kind != PreviewKind.Url;
}

/// <summary>A request turned into a target, or the reason it can't be shown.</summary>
public sealed record PreviewResolution(PreviewTarget? Target, string? Problem);

/// <summary>
/// What the pane opens and how an address becomes a target, after the reference client: the agent's
/// <c>desktop_preview</c> tool normalizes a bare domain to <c>https://</c> and a <c>localhost</c> address to
/// <c>http://</c>, leaves paths and schemes alone, and the client resolves a relative path against the chat's folder.
/// </summary>
public static partial class PreviewTargets
{
    private static readonly HashSet<string> s_htmlExtensions = new(StringComparer.OrdinalIgnoreCase) { ".html", ".htm", ".xhtml" };

    /// <summary>What a file opens as in the pane; null for a file the pane doesn't show (a click then opens it in its app).</summary>
    public static PreviewKind? Classify(string path)
    {
        var extension = Path.GetExtension(path.TrimEnd('/'));
        if (s_htmlExtensions.Contains(extension)) return PreviewKind.Html;
        if (ReplyFiles.IsImage(path)) return PreviewKind.Image;
        if (extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase)) return PreviewKind.Pdf;
        return null;
    }

    // The tool's own rules: a loopback host gets http://, a dotted name gets https://.
    [GeneratedRegex(@"^(localhost|127\.0\.0\.1|0\.0\.0\.0|\[::1\])(:\d+)?(/|$)", RegexOptions.IgnoreCase)]
    private static partial Regex Loopback();

    [GeneratedRegex(@"^[\w.-]+\.[a-z]{2,}(:\d+)?(/.*)?$", RegexOptions.IgnoreCase)]
    private static partial Regex Domain();

    /// <summary>
    /// Turns what an agent, a link or a directive named into a target. A file that exists under <paramref name="cwd"/>
    /// wins over a domain guess (<c>report.html</c> is a file, not a site).
    /// </summary>
    public static PreviewResolution Resolve(string? raw, string? cwd, string home, Func<string, bool>? exists = null, Func<string, bool>? isDirectory = null)
    {
        exists ??= File.Exists;
        isDirectory ??= Directory.Exists;
        var value = (raw ?? "").Trim().Trim('`').Trim();
        if (value.Length == 0) return new(null, "Nothing to preview");

        if (!value.Contains("://", StringComparison.Ordinal))
        {
            var inChat = cwd is not null ? System.IO.Path.GetFullPath(System.IO.Path.Join(cwd, value)) : null;
            if (inChat is not null && exists(inChat)) return FromPath(inChat, value, isDirectory);
            // A page, image or PDF name is a file even when the chat's folder can't say so (a remote machine's folder isn't ours to look in).
            if (Loopback().IsMatch(value)) value = "http://" + value;
            else if (Domain().IsMatch(value) && Classify(value.Split('/')[0].Split(':')[0]) is null) value = "https://" + value;
        }

        if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host)) return new(null, $"Not a web address: {value}");
            return new(new PreviewTarget(PreviewKind.Url, uri.AbsoluteUri, HostPath(uri), raw?.Trim() ?? value), null);
        }
        if (value.Contains("://", StringComparison.Ordinal) && !value.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            return new(null, "Only web addresses and files can be previewed");
        if (value.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var file) || !file.IsFile) return new(null, $"Not a file address: {value}");
            return FromPath(file.LocalPath, value, isDirectory);
        }
        string? path = value == "~" ? home
            : value.StartsWith("~/", StringComparison.Ordinal) ? System.IO.Path.Join(home, value[2..])
            : System.IO.Path.IsPathRooted(value) ? value
            : cwd is not null ? System.IO.Path.GetFullPath(System.IO.Path.Join(cwd, value))
            : null;
        return path is null ? new(null, $"Can't tell where {value} is: the chat has no folder") : FromPath(path, value, isDirectory);
    }

    private static PreviewResolution FromPath(string path, string source, Func<string, bool> isDirectory)
    {
        if (isDirectory(path)) return new(null, "A folder can't be previewed; pass a file or a web address");
        return Classify(path) is { } kind
            ? new(new PreviewTarget(kind, path, System.IO.Path.GetFileName(path), source), null)
            : new(null, $"{System.IO.Path.GetFileName(path)} can't be previewed here (pages, images, PDFs and web addresses only)");
    }

    // A page's tab reads as its host and path, the way a browser names a tab it hasn't a title for.
    private static string HostPath(Uri uri)
    {
        var host = uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host;
        var path = uri.AbsolutePath.TrimEnd('/');
        var port = uri.IsDefaultPort ? "" : $":{uri.Port}";
        return host + port + path;
    }

    /// <summary>Whether an address names this computer: a remote machine's own loopback is not ours.</summary>
    public static bool IsLoopback(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme is "http" or "https")
        && (uri.IsLoopback || uri.Host is "0.0.0.0" or "localhost");

    /// <summary>
    /// Why the pane can't load this target for a chat that runs on <paramref name="origin"/>, or null. A remote chat's
    /// <c>localhost</c> address names that machine, which this Mac can't reach (the reference client forwards it over
    /// the machine's SSH link; Mercury has no forward).
    /// </summary>
    public static string? ReachProblem(PreviewTarget target, PreviewOrigin origin, string machineLabel) =>
        target.Kind == PreviewKind.Url && !origin.IsLocal && IsLoopback(target.Location)
            ? $"{target.Label} is on {machineLabel}'s own network; this Mac can't reach it"
            : null;

    /// <summary>
    /// What the pane says under a web page, since a frame can't tell the app why it stayed blank: some sites refuse to be
    /// framed, and Chromium denies a page in the app a request to this computer's own network (loopback) unless the
    /// permission is granted, which a window with no prompt can't do.
    /// </summary>
    public static string FrameHint(PreviewTarget target) => IsLoopback(target.Location)
        ? "This page is on this Mac's own network; if it stays blank, Chromium refused it here."
        : "Some sites won't show inside another page.";

    /// <summary>What a click on a file link does: show it in the pane, or open it in its app.</summary>
    public static bool OpensInPane(string path) => Classify(path) is not null;

    /// <summary>
    /// Why a file a reply names can't be opened, or null. A file the pane shows isn't opened on this Mac, so a remote
    /// chat's page or image loads through its gateway instead of being refused; anything else keeps
    /// <see cref="ReplyFiles.Problem"/>'s answer.
    /// </summary>
    public static string? FileProblem(string path, string? remoteGateway, string home, Func<string, bool> exists) =>
        remoteGateway is not null && OpensInPane(path) ? null : ReplyFiles.Problem(path, remoteGateway, home, exists);
}
