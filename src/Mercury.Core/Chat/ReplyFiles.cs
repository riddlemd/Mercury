using System.Text;
using System.Text.RegularExpressions;

namespace Mercury.Core.Chat;

/// <summary>
/// Files a reply names: a <c>MEDIA:/path</c> line (the gateway's way to hand over a file, drawn as a card), a Markdown
/// link to a path, and a full path written in the text. Each becomes something the page can open on this Mac.
/// </summary>
public static partial class ReplyFiles
{
    /// <summary>The scheme a <c>MEDIA:</c> line is rewritten to before parsing, so Markdown can't mangle its path.</summary>
    public const string MediaScheme = "mercury-media:";

    private static readonly HashSet<string> s_imageExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".heic", ".svg", ".tiff", ".tif", ".avif" };

    /// <summary>Whether the path names an image, by its extension.</summary>
    public static bool IsImage(string path) => s_imageExtensions.Contains(Path.GetExtension(path));

    // A MEDIA line takes the rest of the line as its path, spaces and all (the reference client's reading).
    [GeneratedRegex(@"^(?<lead>[ \t]*)MEDIA:[ \t]*(?<path>\S.*?)[ \t]*$")]
    private static partial Regex MediaLine();

    /// <summary>
    /// Rewrites each <c>MEDIA:</c> line outside a code fence to an autolink in <see cref="MediaScheme"/>, the path
    /// encoded so emphasis, spaces and brackets survive the parse.
    /// </summary>
    public static string RewriteMedia(string markdown)
    {
        if (!markdown.Contains("MEDIA:", StringComparison.Ordinal)) return markdown;
        var lines = markdown.Split('\n');
        string? fence = null;
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (trimmed.StartsWith("```", StringComparison.Ordinal) || trimmed.StartsWith("~~~", StringComparison.Ordinal))
            {
                var marker = trimmed[..3];
                if (fence is null) fence = marker;
                else if (marker == fence) fence = null;
                continue;
            }
            if (fence is not null) continue;
            var match = MediaLine().Match(lines[i].TrimEnd('\r'));
            if (!match.Success) continue;
            var path = Unwrap(match.Groups["path"].Value);
            lines[i] = $"{match.Groups["lead"].Value}<{MediaScheme}{Encode(path)}>";
        }
        return string.Join('\n', lines);
    }

    /// <summary>The path a <see cref="MediaScheme"/> link carries; null for anything else.</summary>
    public static string? MediaPath(string? url) =>
        url is not null && url.StartsWith(MediaScheme, StringComparison.Ordinal) ? Decode(url[MediaScheme.Length..]) : null;

    /// <summary>
    /// The path a Markdown link points at when it is a file rather than a web page: an absolute path, a <c>~/</c>
    /// path or a <c>file://</c> URL, percent-escapes decoded. Null for anything else.
    /// </summary>
    public static string? LinkPath(string? url)
    {
        if (string.IsNullOrEmpty(url)) return null;
        if (url.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            return Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.IsFile ? uri.LocalPath : null;
        if (!(url.StartsWith('/') && !url.StartsWith("//", StringComparison.Ordinal)) && !url.StartsWith("~/", StringComparison.Ordinal)) return null;
        try { return Uri.UnescapeDataString(url); }
        catch (UriFormatException) { return url; }
    }

    // A full path in running text: ~/… or one of the usual top-level folders, up to whitespace or a bracket.
    [GeneratedRegex(@"(?<![\w/.~:-])(?:~|/(?:Users|home|private|tmp|var|opt|Volumes|Applications|Library|etc|mnt|srv|root))(?:/[^\s<>()\[\]{}""'`|*]+)+")]
    private static partial Regex BarePath();

    /// <summary>The full paths written in a run of text, as (start, length) spans; sentence punctuation after a path
    /// is not part of it.</summary>
    public static IReadOnlyList<(int Start, int Length)> FindPaths(string text)
    {
        if (text.IndexOf('/') < 0) return [];
        var spans = new List<(int, int)>();
        foreach (Match m in BarePath().Matches(text))
        {
            var length = m.Length;
            while (length > 0 && ".,;:!?".Contains(text[m.Index + length - 1])) length--;
            if (length > 1) spans.Add((m.Index, length));
        }
        return spans;
    }

    // A MEDIA path may be quoted or wrapped in backticks or angle brackets by the model; the file is what is inside.
    private static string Unwrap(string path)
    {
        foreach (var (open, close) in new[] { ('`', '`'), ('"', '"'), ('\'', '\''), ('<', '>') })
            if (path.Length > 1 && path[0] == open && path[^1] == close) return path[1..^1].Trim();
        return path;
    }

    private static string Encode(string path) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(path)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string? Decode(string encoded)
    {
        var b64 = encoded.Replace('-', '+').Replace('_', '/');
        b64 += new string('=', (4 - b64.Length % 4) % 4);
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(b64)); }
        catch (FormatException) { return null; }
    }

    /// <summary>
    /// Why a file a chat names can't be opened here, or null when it can: the path isn't a full one, or the file is gone.
    /// A chat on another machine has nothing to check here: its file is fetched from that machine when it is opened, and
    /// that machine says then if it is gone (<see cref="RemoteFile.Problem"/>).
    /// </summary>
    public static string? Problem(string path, string? remoteGateway, string home, Func<string, bool> exists)
    {
        if (remoteGateway is not null) return null;
        var local = new ToolFile(path).Local(home);
        if (local is null) return "Not a full path";
        return exists(local) ? null : "Not on this Mac any more";
    }
}
