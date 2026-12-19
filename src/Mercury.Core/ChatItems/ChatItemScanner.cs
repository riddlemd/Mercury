using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Mercury.Core.ChatItems;

public enum ChatItemKind { Image, File, Link }

/// <summary>One file, image or link the agent made or found in a chat.</summary>
/// <param name="Id">The file's identity (resolved path) or the address: one row per identity.</param>
/// <param name="Value">The path or address as the chat wrote it, cleaned.</param>
public sealed record ChatItem(string Id, ChatItemKind Kind, string Value, string Label, DateTimeOffset Time);

public enum ScanRole { Assistant, Tool }

/// <summary>What the scanner reads of one transcript row: a piece of assistant text, or a tool's result.</summary>
public sealed record ScanRow(ScanRole Role, string? ToolName, string Text, DateTimeOffset? Time);

/// <summary>
/// The files and links a chat holds, found the way Hermes desktop's item index finds them (<c>app/artifacts/artifact-utils.ts</c>
/// <c>collectArtifactsForSession</c>): from assistant text and tool results, nothing from the user's own messages.
/// </summary>
public static partial class ChatItemScanner
{
    private static readonly Regex s_markdownImage = MarkdownImageRe();
    private static readonly Regex s_markdownLink = MarkdownLinkRe();
    private static readonly Regex s_url = UrlRe();
    private static readonly Regex s_path = PathRe();
    private static readonly Regex s_windowsPath = WindowsPathRe();

    [GeneratedRegex(@"!\[([^\]]*)\]\(([^)\s]+)\)")] private static partial Regex MarkdownImageRe();
    [GeneratedRegex(@"\[([^\]]+)\]\(([^)\s]+)\)")] private static partial Regex MarkdownLinkRe();
    [GeneratedRegex(@"https?://[^\s<>""')`]+")] private static partial Regex UrlRe();
    [GeneratedRegex(@"(^|[\s(""'`])((?:/|~[\\/]|\.\.?[\\/]|\\\\)[^\s""'`<>]+(?:\.[a-z0-9]{1,8})?)", RegexOptions.IgnoreCase)] private static partial Regex PathRe();
    [GeneratedRegex(@"(^|[\s(""'`])([A-Za-z]:[\\/][^\s""'`<>]+(?:\.[a-z0-9]{1,8})?)", RegexOptions.IgnoreCase)] private static partial Regex WindowsPathRe();
    [GeneratedRegex(@"\.(?:png|jpe?g|gif|webp|svg|bmp)(?:\?.*)?$", RegexOptions.IgnoreCase)] private static partial Regex ImageExt();
    [GeneratedRegex(@"\.(?:png|jpe?g|gif|webp|svg|bmp|pdf|txt|json|md|csv|xlsx?|docx?|pptx?|html|zip|tar|gz|avi|flac|m4a|mkv|mp3|ogg|opus|wav|webm|mp4|mov)(?:\?.*)?$", RegexOptions.IgnoreCase)] private static partial Regex FileExt();
    [GeneratedRegex(@"(?:^|_)(?:creat(?:e|ion)|download|export|generat(?:e|ion)|render|save|speech|tts|write)(?:_|$)", RegexOptions.IgnoreCase)] private static partial Regex ProducerTool();
    [GeneratedRegex(@"^(?:artifact_(?:file|image|path|url)|files?_(?:created|modified|written)|generated_(?:file|image|path|url)|media_tag|output_(?:file|path|url)|result_(?:file|path|url)|saved_to|screenshot_path)$", RegexOptions.IgnoreCase)] private static partial Regex StrongKey();
    [GeneratedRegex(@"^(?:artifact(?:s|_(?:file|image|path|url))?|attachment(?:s|_(?:file|image|path|url))?|download(?:s|_(?:file|path|url))?|(?:audio|image|video)(?:_(?:file|path|url))?|file_path|local_path|media(?:_(?:file|path|url))?|path)$", RegexOptions.IgnoreCase)] private static partial Regex ProducerKey();
    [GeneratedRegex(@"Screenshot path:\s*([^\r\n<>]+)", RegexOptions.IgnoreCase)] private static partial Regex ScreenshotPath();
    [GeneratedRegex(@"\b(?:creat(?:e|ed|es|ing)|wr(?:ote|itten)|sav(?:e|ed|es|ing)|generat(?:e|ed|es|ing)|export(?:ed|s|ing)?|render(?:ed|s|ing)?|produc(?:e|ed|es|ing))\b", RegexOptions.IgnoreCase)] private static partial Regex CreationCue();
    [GeneratedRegex(@"^(?:output|stdout|path)$", RegexOptions.IgnoreCase)] private static partial Regex ShellKey();
    [GeneratedRegex(@"/(?:\.cache/pip|library/caches/pip|appdata/local/pip/cache)/")] private static partial Regex PipCache();
    [GeneratedRegex(@"\.whl(?:\.metadata)?$")] private static partial Regex Wheel();
    [GeneratedRegex(@"/packages/.+\.(?:tar\.gz|tar\.bz2|zip|egg)(?:\.metadata)?$")] private static partial Regex PackageDist();
    [GeneratedRegex(@"^(?:file:|/|[~.][\\/]|\.\.[\\/]|[a-z]:[\\/]|\\\\)", RegexOptions.IgnoreCase)] private static partial Regex FilePath();
    [GeneratedRegex(@"^[A-Za-z]:[\\/]")] private static partial Regex DriveLetter();
    [GeneratedRegex(@"^<untrusted_tool_result\b[^>]*>\s*")] private static partial Regex UntrustedOpen();

    /// <summary>Whether the text is a path to a file (rather than an address).</summary>
    public static bool IsFilePath(string value) => FilePath().IsMatch(value);

    private static bool IsWindowsPath(string value) => DriveLetter().IsMatch(value) || value.StartsWith(@"\\", StringComparison.Ordinal);

    /// <summary>The items in these rows, first sighting wins, newest first.</summary>
    public static IReadOnlyList<ChatItem> Collect(IEnumerable<ScanRow> rows, DateTimeOffset fallbackTime, int max = 400)
    {
        var found = new Dictionary<string, ChatItem>();
        var order = new List<ChatItem>();
        foreach (var row in rows)
        {
            var time = row.Time ?? fallbackTime;
            CollectFromRow(row, (candidate, explicitly) =>
            {
                var value = NormalizeValue(DecodeMediaHref(candidate));
                if (value.Length == 0 || !LooksLikeArtifact(value, explicitly)) return;
                var key = Identity(value);
                if (!found.TryAdd(key, new ChatItem(key, KindOf(value), value, LabelOf(value), time))) return;
                order.Add(found[key]);
            });
        }
        // Stable: items with the same time keep the order they were found in.
        return [.. order.Select((item, i) => (item, i)).OrderByDescending(p => p.item.Time).ThenBy(p => p.i).Select(p => p.item).Take(max)];
    }

    // ---- classification ----

    private static bool IsPythonPackageDownload(string value)
    {
        var path = PathForFiltering(value);
        return PipCache().IsMatch(path) || Wheel().IsMatch(path) || (IsHttp(value) && PackageDist().IsMatch(path));
    }

    private static bool IsHttp(string value) => value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    private static string PathForFiltering(string value)
    {
        if (IsHttp(value) || value.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            if (Uri.TryCreate(value, UriKind.Absolute, out var uri))
                return Uri.UnescapeDataString(uri.AbsolutePath).ToLowerInvariant();
        return value.Replace('\\', '/').ToLowerInvariant();
    }

    internal static bool LooksLikeArtifact(string value, bool explicitly = false)
    {
        if (!explicitly && IsPythonPackageDownload(value)) return false;
        if (IsHttp(value) || value.StartsWith("data:image/", StringComparison.Ordinal)) return true;
        if (!LooksLikePathOrUrl(value)) return false;
        // An explicit delivery is listed even with an unknown extension; a bare extensionless path scraped from prose is not.
        if (explicitly) return true;
        return ImageExt().IsMatch(value) || FileExt().IsMatch(value);
    }

    private static bool LooksLikePathOrUrl(string value) => IsHttp(value) || value.StartsWith("data:image/", StringComparison.Ordinal) || IsFilePath(value);

    internal static ChatItemKind KindOf(string value) =>
        value.StartsWith("data:image/", StringComparison.Ordinal) || ImageExt().IsMatch(value) ? ChatItemKind.Image
        : IsFilePath(value) ? ChatItemKind.File : ChatItemKind.Link;

    internal static string LabelOf(string value)
    {
        if (Regex.IsMatch(value, @"^[a-z][a-z0-9+.-]+:", RegexOptions.IgnoreCase) && Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            var last = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault();
            return string.IsNullOrEmpty(last) ? value : Uri.UnescapeDataString(last);
        }
        return value.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).LastOrDefault() is { Length: > 0 } tail ? tail : value;
    }

    internal static string NormalizeValue(string value)
    {
        var trimmed = value.Trim();
        for (var i = 0; i < 3; i++)
        {
            if (trimmed.Length >= 2 && trimmed[0] == trimmed[^1] && trimmed[0] is '"' or '\'' or '`')
            { trimmed = trimmed[1..^1].Trim(); continue; }
            break;
        }
        return Regex.Replace(Regex.Replace(trimmed, @"[`*]+$", ""), @"[),.;]+$", "");
    }

    /// <summary>The path a <c>[label](#media:&lt;encoded path&gt;)</c> link carries, else the text itself.</summary>
    internal static string DecodeMediaHref(string value)
    {
        if (!value.StartsWith("#media:", StringComparison.Ordinal)) return value;
        try { return Uri.UnescapeDataString(value["#media:".Length..]); } catch (UriFormatException) { return value; }
    }

    /// <summary>The file a record names, however it is spelled: <c>file://</c>, doubled slashes and <c>.</c>/<c>..</c> segments
    /// resolve; Windows paths compare without case or slash direction. Web links and <c>~</c>/relative paths stay as written.</summary>
    public static string Identity(string value)
    {
        string? path = value;
        if (value.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            path = Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.IsFile ? FileUrlPath(uri) : null;
            if (path is null) return value;
        }
        var windows = IsWindowsPath(path);
        if (!windows && !path.StartsWith('/')) return path;
        var parts = new List<string>();
        var normalized = windows ? path.Replace('\\', '/') : path;
        var segments = normalized.Split('/');
        var root = segments[0];
        foreach (var part in segments.Skip(1))
        {
            if (part == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); }
            else if (part.Length > 0 && part != ".") parts.Add(part);
        }
        var resolved = (path.StartsWith(@"\\", StringComparison.Ordinal) ? "/" : "") + root + "/" + string.Join('/', parts);
        return windows ? resolved.ToLowerInvariant() : resolved;
    }

    private static string FileUrlPath(Uri uri)
    {
        var local = uri.LocalPath;
        return OperatingSystem.IsWindows() ? local : (uri.Host.Length > 0 ? @"\\" + uri.Host + local.Replace('/', '\\') : local);
    }

    // ---- reading the rows ----

    private static bool CreatedAt(string text, int index)
    {
        if (index <= 0) return false;
        var start = text.LastIndexOf('\n', index - 1) + 1;
        return CreationCue().IsMatch(text.AsSpan(start, index - start).ToString());
    }

    private static void CollectMediaValues(string text, Action<string, bool> push)
    {
        foreach (var value in MediaTags.Values(text)) push(MediaTags.Unquote(value), true);
    }

    private static void CollectMarkdownLinks(string text, Action<string, bool> push, bool produced)
    {
        foreach (Match match in s_markdownLink.Matches(text))
        {
            var start = match.Index;
            if (start > 0 && text[start - 1] == '!') continue;
            var href = match.Groups[2].Value;
            var value = DecodeMediaHref(href);
            var delivered = value != href || IsHttp(value);
            if (LooksLikeArtifact(value) && (delivered || produced || CreatedAt(text, start))) push(value, false);
        }
    }

    /// <param name="produced">The text is a producer tool's own report, so every path in it is that tool's output.</param>
    private static void CollectFromText(string text, Action<string, bool> push, bool produced = false)
    {
        CollectMediaValues(text, push);
        foreach (Match m in s_markdownImage.Matches(text)) push(m.Groups[2].Value, false);
        CollectMarkdownLinks(text, push, produced);
        foreach (Match m in s_url.Matches(text))
            if (LooksLikeArtifact(m.Value)) push(m.Value, false);
        foreach (var re in new[] { s_path, s_windowsPath })
            foreach (Match m in re.Matches(text))
                // Group 1 is the separator before the path; the cue check starts at the path itself.
                if (produced || CreatedAt(text, m.Index + m.Groups[1].Length)) push(m.Groups[2].Value, false);
    }

    private static void CollectFromRow(ScanRow row, Action<string, bool> push)
    {
        if (row.Role == ScanRole.Assistant)
        {
            if (row.Text.Length > 0) CollectFromText(row.Text, push);
            return;
        }
        var name = (row.ToolName ?? "").Trim().ToLowerInvariant();
        var producer = ProducerTool().IsMatch(name) || name.StartsWith("bfl_flux3_", StringComparison.Ordinal);
        var terminal = name == "terminal";
        var text = row.Text;
        var payloads = ToolPayloads(text);

        // A terminal result that parses is read field by field below: its raw JSON would put key names in front of every path as if they were prose.
        if (text.Length > 0 && (producer || (terminal && payloads.Count == 0))) CollectFromText(text, push, producer);

        if (name == "browser_vision" && text.Length > 0)
            foreach (Match m in ScreenshotPath().Matches(text)) push(m.Groups[1].Value, false);

        foreach (var payload in payloads)
            WalkStrings(payload, "tool_result", (value, keyPath) =>
            {
                // Bare array indices are dropped so `outputs.0.output` matches by its real segments.
                var segments = keyPath.Split('.').Where(s => s.Length > 0 && !s.All(char.IsAsciiDigit)).ToArray();
                var shellOutput = terminal && segments.Any(s => ShellKey().IsMatch(s));
                var explicitKey = segments.Any(s => StrongKey().IsMatch(s) || (producer && ProducerKey().IsMatch(s)));
                if (!shellOutput && !explicitKey) return;
                if (shellOutput)
                {
                    // A shell result is free text; a result field that is one path (`path`) is the command's own report of its output.
                    var single = NormalizeValue(value);
                    if (segments[^1].Equals("path", StringComparison.OrdinalIgnoreCase) && IsFilePath(single)) push(single, false);
                    else if (value.Length > 0) CollectFromText(value, push);
                    return;
                }
                CollectMediaValues(value, push);
                var normalized = NormalizeValue(DecodeMediaHref(value));
                if (normalized.Length > 0 && LooksLikeArtifact(normalized)) push(normalized, false);
            });
    }

    private static List<JsonNode> ToolPayloads(string text)
    {
        var payloads = new List<JsonNode>();
        foreach (var candidate in new[] { text, Untrusted(text) })
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            try { if (JsonNode.Parse(candidate) is { } node) payloads.Add(node); } catch (System.Text.Json.JsonException) { }
        }
        return payloads;
    }

    private static string? Untrusted(string text)
    {
        var trimmed = text.Trim();
        var open = UntrustedOpen().Match(trimmed);
        if (!open.Success) return null;
        var close = trimmed.LastIndexOf("</untrusted_tool_result>", StringComparison.Ordinal);
        if (close <= open.Length) return null;
        var wrapped = trimmed[open.Length..close].Trim();
        var start = wrapped.IndexOf("\n\n", StringComparison.Ordinal);
        return (start == -1 ? wrapped : wrapped[(start + 2)..]).Trim();
    }

    private static void WalkStrings(JsonNode? node, string path, Action<string, string> visit)
    {
        switch (node)
        {
            case JsonValue v when v.TryGetValue<string>(out var s): visit(s, path); break;
            case JsonArray a: for (var i = 0; i < a.Count; i++) WalkStrings(a[i], $"{path}.{i}", visit); break;
            case JsonObject o: foreach (var (k, child) in o) WalkStrings(child, path.Length > 0 ? $"{path}.{k}" : k, visit); break;
        }
    }
}
