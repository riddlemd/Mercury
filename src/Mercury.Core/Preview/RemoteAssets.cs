using System.Text;
using System.Text.RegularExpressions;

namespace Mercury.Core.Preview;

/// <summary>
/// A page another machine's agent wrote, made whole before it is shown here: the stylesheets, images, fonts and media it
/// names by a path relative to itself (or by a full path on that machine) are read through that machine's gateway and
/// written into the page, a stylesheet as a <c>&lt;style&gt;</c> block and the rest as <c>data:</c> addresses, which is all the
/// remote-page policy lets the frame load (<see cref="PreviewFrame.RemoteCsp"/>). Scripts are left alone: a remote page runs
/// none. A web address is left alone too, and a file that can't be read keeps its reference (it shows as missing, as before).
/// </summary>
public static partial class RemoteAssets
{
    /// <summary>At most this many files are read for one page.</summary>
    public const int MaxAssets = 200;

    /// <summary>At most this many characters of <c>data:</c> addresses go into one page (about 22 MB of files).</summary>
    public const long MaxInlinedChars = 30L * 1024 * 1024;

    private const int MaxCssDepth = 3;
    private const int Parallel = 6;

    [GeneratedRegex(@"<(?<name>[a-zA-Z][\w:-]*)(?<attrs>(?:[^>""']|""[^""]*""|'[^']*')*)>", RegexOptions.Singleline)]
    private static partial Regex Tag();

    [GeneratedRegex(@"(?<lead>\s)(?<attr>src|href|poster|srcset|xlink:href)\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)'|(?<v>[^\s>""']+))", RegexOptions.IgnoreCase)]
    private static partial Regex UrlAttribute();

    [GeneratedRegex(@"(?<lead>\s)style\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)')", RegexOptions.IgnoreCase)]
    private static partial Regex StyleAttribute();

    [GeneratedRegex(@"\brel\s*=\s*(?:""[^""]*\bstylesheet\b[^""]*""|'[^']*\bstylesheet\b[^']*'|stylesheet\b)", RegexOptions.IgnoreCase)]
    private static partial Regex StylesheetRel();

    [GeneratedRegex(@"(<style\b[^>]*>)(.*?)(</style\s*>)", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex StyleBlock();

    [GeneratedRegex(@"@import\s+(?:url\(\s*)?(?<q>[""']?)(?<u>[^""')\s;]+)\k<q>\s*\)?[^;]*;", RegexOptions.IgnoreCase)]
    private static partial Regex CssImport();

    [GeneratedRegex(@"url\(\s*(?<q>[""']?)(?<u>[^""')]+?)\k<q>\s*\)", RegexOptions.IgnoreCase)]
    private static partial Regex CssUrl();

    [GeneratedRegex(@"<(script|textarea|pre)\b.*?</\1\s*>|<!--.*?-->", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex Untouched();

    /// <summary>The page with what it names relative to <paramref name="pagePath"/> written in. <paramref name="fetch"/> reads a path on
    /// the page's machine as a <c>data:</c> address, or null when it can't.</summary>
    public static async Task<string> InlineAsync(string html, string pagePath, Func<string, CancellationToken, Task<string?>> fetch, CancellationToken ct = default)
    {
        var run = new Run(fetch, ct);
        var folder = Folder(pagePath);

        // Script bodies, preformatted text and comments are copied as they are: a tag written inside them isn't one.
        var pieces = new List<(string Text, bool Markup)>();
        var at = 0;
        foreach (Match m in Untouched().Matches(html))
        {
            pieces.Add((html[at..m.Index], true));
            pieces.Add((m.Value, false));
            at = m.Index + m.Length;
        }
        pieces.Add((html[at..], true));

        var output = new StringBuilder(html.Length);
        foreach (var (text, markup) in pieces)
            output.Append(markup ? await MarkupAsync(text, folder, run).ConfigureAwait(false) : text);
        return output.ToString();
    }

    private static async Task<string> MarkupAsync(string markup, string folder, Run run)
    {
        // <style> blocks first (their url()s and @imports), then every tag's own references.
        markup = await ReplaceAsync(StyleBlock(), markup, async m =>
            m.Groups[1].Value + await CssAsync(m.Groups[2].Value, folder, run, 0).ConfigureAwait(false) + m.Groups[3].Value).ConfigureAwait(false);
        return await ReplaceAsync(Tag(), markup, m => TagAsync(m, folder, run)).ConfigureAwait(false);
    }

    private static async Task<string> TagAsync(Match tag, string folder, Run run)
    {
        var name = tag.Groups["name"].Value.ToLowerInvariant();
        var attrs = tag.Groups["attrs"].Value;
        if (name is "script" or "a" or "form" or "iframe" or "base") return tag.Value;

        // A linked stylesheet becomes a <style> block: the remote policy loads no stylesheet by address, even a data: one.
        if (name == "link")
        {
            if (!StylesheetRel().IsMatch(attrs) || UrlAttribute().Match(attrs) is not { Success: true } href
                || !href.Groups["attr"].Value.Equals("href", StringComparison.OrdinalIgnoreCase)
                || Resolve(folder, href.Groups["v"].Value) is not { } sheetPath
                || await run.TextAsync(sheetPath).ConfigureAwait(false) is not { } sheet)
                return tag.Value;
            return $"<style>{await CssAsync(sheet, Folder(sheetPath), run, 1).ConfigureAwait(false)}</style>";
        }

        attrs = await ReplaceAsync(UrlAttribute(), attrs, async m =>
        {
            var value = m.Groups["v"].Value;
            var attr = m.Groups["attr"].Value;
            var inlined = attr.Equals("srcset", StringComparison.OrdinalIgnoreCase)
                ? await SrcsetAsync(value, folder, run).ConfigureAwait(false)
                : Resolve(folder, value) is { } path ? await run.DataUrlAsync(path).ConfigureAwait(false) : null;
            return inlined is null || inlined == value ? m.Value : $"{m.Groups["lead"].Value}{attr}=\"{inlined}\"";
        }).ConfigureAwait(false);
        attrs = await ReplaceAsync(StyleAttribute(), attrs, async m =>
        {
            var css = await CssAsync(System.Net.WebUtility.HtmlDecode(m.Groups["v"].Value), folder, run, 0).ConfigureAwait(false);
            return $"{m.Groups["lead"].Value}style=\"{css.Replace("\"", "&quot;")}\"";
        }).ConfigureAwait(false);
        return $"<{tag.Groups["name"].Value}{attrs}>";
    }

    // "a.png 1x, b.png 2x": each candidate's address read over, its descriptor kept.
    private static async Task<string> SrcsetAsync(string srcset, string folder, Run run)
    {
        var parts = new List<string>();
        foreach (var candidate in srcset.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var space = candidate.IndexOfAny([' ', '\t']);
            var (url, descriptor) = space < 0 ? (candidate, "") : (candidate[..space], candidate[space..]);
            var data = Resolve(folder, url) is { } path ? await run.DataUrlAsync(path).ConfigureAwait(false) : null;
            parts.Add((data ?? url) + descriptor);
        }
        return string.Join(", ", parts);
    }

    private static async Task<string> CssAsync(string css, string folder, Run run, int depth)
    {
        // @import pulls the other sheet in place (a few levels deep at most); url() becomes a data: address.
        css = await ReplaceAsync(CssImport(), css, async m =>
        {
            if (depth >= MaxCssDepth || Resolve(folder, m.Groups["u"].Value) is not { } path || await run.TextAsync(path).ConfigureAwait(false) is not { } sheet)
                return m.Value;
            return await CssAsync(sheet, Folder(path), run, depth + 1).ConfigureAwait(false);
        }).ConfigureAwait(false);
        return await ReplaceAsync(CssUrl(), css, async m =>
        {
            var data = Resolve(folder, m.Groups["u"].Value) is { } path ? await run.DataUrlAsync(path).ConfigureAwait(false) : null;
            return data is null ? m.Value : $"url(\"{data}\")";
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// The path on the page's machine a reference names, or null when it isn't a file there: a web or data address, an
    /// in-page anchor, a protocol-relative address. A relative one joins the page's folder; <c>file://</c> and full paths
    /// stand as they are. Forward slashes throughout: Hermes reads them on Windows too.
    /// </summary>
    public static string? Resolve(string folder, string reference)
    {
        var raw = System.Net.WebUtility.HtmlDecode(reference.Trim());
        if (raw.Length == 0 || raw[0] == '#' || raw.StartsWith("//", StringComparison.Ordinal)) return null;
        var cut = raw.IndexOfAny(['?', '#']);
        if (cut >= 0) raw = raw[..cut];
        if (raw.Length == 0) return null;
        if (raw.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            return Uri.TryCreate(raw, UriKind.Absolute, out var uri) && uri.IsFile ? Normalize(Uri.UnescapeDataString(uri.AbsolutePath).TrimStart('/') is var p && IsDrive(p) ? p : "/" + p) : null;
        // A scheme (http:, data:, mailto:, javascript:...) is not a file; a drive letter ("C:/...") is.
        var colon = raw.IndexOf(':');
        if (colon > 0 && !IsDrive(raw)) return null;
        try { raw = Uri.UnescapeDataString(raw); } catch (UriFormatException) { }
        var path = raw.Replace('\\', '/');
        if (path.StartsWith('/') || IsDrive(path)) return Normalize(path);
        return Normalize(folder.TrimEnd('/') + "/" + path);
    }

    /// <summary>The folder a file on the page's machine sits in, forward-slashed.</summary>
    public static string Folder(string path)
    {
        var p = path.Replace('\\', '/');
        var cut = p.LastIndexOf('/');
        return cut > 0 ? p[..cut] : cut == 0 ? "/" : ".";
    }

    private static bool IsDrive(string p) => p.Length >= 2 && char.IsAsciiLetter(p[0]) && p[1] == ':' && (p.Length == 2 || p[2] is '/' or '\\');

    // "." and ".." folded away, never climbing above the root or the drive.
    private static string Normalize(string path)
    {
        var p = path.Replace('\\', '/');
        var root = IsDrive(p) ? p[..2] + "/" : p.StartsWith('/') ? "/" : "";
        var parts = new List<string>();
        foreach (var part in p[root.Length..].Split('/'))
        {
            if (part is "" or ".") continue;
            if (part == "..") { if (parts.Count > 0 && parts[^1] != "..") parts.RemoveAt(parts.Count - 1); else if (root.Length == 0) parts.Add(part); continue; }
            parts.Add(part);
        }
        return root + string.Join('/', parts);
    }

    // Regex.Replace with an async evaluator: every match's replacement is worked out (reads run side by side), then the text is rebuilt.
    private static async Task<string> ReplaceAsync(Regex regex, string input, Func<Match, Task<string>> evaluate)
    {
        var matches = regex.Matches(input);
        if (matches.Count == 0) return input;
        var replaced = await Task.WhenAll(matches.Select(evaluate)).ConfigureAwait(false);
        var output = new StringBuilder(input.Length);
        var at = 0;
        for (var i = 0; i < matches.Count; i++)
        {
            output.Append(input, at, matches[i].Index - at).Append(replaced[i]);
            at = matches[i].Index + matches[i].Length;
        }
        return output.Append(input, at, input.Length - at).ToString();
    }

    // One page's reads: each path read once, a few at a time, within the page's count and size budget.
    private sealed class Run(Func<string, CancellationToken, Task<string?>> fetch, CancellationToken ct)
    {
        private readonly Dictionary<string, Task<string?>> _reads = new(StringComparer.Ordinal);
        private readonly SemaphoreSlim _gate = new(Parallel);
        private long _chars;

        public Task<string?> DataUrlAsync(string path)
        {
            lock (_reads)
            {
                if (_reads.TryGetValue(path, out var known)) return known;
                if (_reads.Count >= MaxAssets) return Task.FromResult<string?>(null);
                return _reads[path] = ReadAsync(path);
            }
        }

        public async Task<string?> TextAsync(string path)
        {
            if (await DataUrlAsync(path).ConfigureAwait(false) is not { } url) return null;
            var comma = url.IndexOf(',');
            if (comma < 0) return null;
            try
            {
                return url[..comma].EndsWith(";base64", StringComparison.Ordinal)
                    ? Encoding.UTF8.GetString(Convert.FromBase64String(url[(comma + 1)..]))
                    : Uri.UnescapeDataString(url[(comma + 1)..]);
            }
            catch (FormatException) { return null; }
        }

        private async Task<string?> ReadAsync(string path)
        {
            await _gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (Interlocked.Read(ref _chars) >= MaxInlinedChars) return null;
                var url = await fetch(path, ct).ConfigureAwait(false);
                if (url is null || !url.StartsWith("data:", StringComparison.Ordinal)) return null;
                return Interlocked.Add(ref _chars, url.Length) > MaxInlinedChars ? null : url;
            }
            catch (Exception e) when (e is not OperationCanceledException) { return null; }
            finally { _gate.Release(); }
        }
    }
}
