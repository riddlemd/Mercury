using System.Text.RegularExpressions;

namespace Mercury.Core.ChatItems;

/// <summary>The <c>MEDIA:</c> tags in a text, read as Hermes desktop reads them (<c>lib/chat-messages/parts.ts</c> <c>mediaTagValues</c>).</summary>
internal static partial class MediaTags
{
    // The gateway's MEDIA_DELIVERY_EXTS (gateway/platforms/base.py), longest first so `tar` never shadows a longer one.
    private static readonly string[] s_exts =
    [
        "png", "jpg", "jpeg", "gif", "webp", "bmp", "tiff", "svg", "mp4", "mov", "avi", "mkv", "webm", "3gp", "mp3", "m2a", "wav", "ogg", "opus", "m4a", "flac",
        "pdf", "docx", "doc", "odt", "rtf", "txt", "md", "epub", "xlsx", "xls", "ods", "csv", "tsv", "json", "xml", "yaml", "yml", "kmz", "kml", "geojson", "gpx",
        "pptx", "ppt", "odp", "key", "zip", "tar", "gz", "tgz", "bz2", "xz", "7z", "rar", "apk", "ipa", "html", "htm",
    ];

    private const string TrailingPunctuation = ".,;:!?";

    private static readonly string s_anchored =
        @"(?:~/|/|[A-Za-z]:[/\\])\S+?(?:[^\S\n]+\S+?)*?\.(?:" + string.Join('|', s_exts.OrderByDescending(e => e.Length)) + @")(?=[\s`""'*_,;:)\]}]|MEDIA:|\z)";

    private static readonly Regex s_tag = new(
        @"[`""']?MEDIA:\s*(?<inline>`[^`\n]+`|""[^""\n]+""|'[^'\n]+'|" + s_anchored + @"|[^\s`""]+)[`""']?", RegexOptions.Compiled);

    private static bool Plausible(string value) => value.Contains('/') || value.Contains('\\') || Regex.IsMatch(value, @"\.[^.]");

    public static string Unquote(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == trimmed[^1] && trimmed[0] is '"' or '\'' or '`') return trimmed[1..^1];
        return Regex.Replace(trimmed, @"[`""'*_]{1,3}$", "");
    }

    // A trailing backtick or double quote left on a bare value is formatting residue; an apostrophe is not (`john's.md`).
    private static string UnquotePath(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length >= 2 && trimmed[0] == trimmed[^1] && trimmed[0] is '"' or '\'' or '`') return trimmed[1..^1];
        return trimmed.Length > 0 && trimmed[^1] is '`' or '"' ? trimmed[..^1] : trimmed;
    }

    private static (string Path, string Punctuation) SplitTrailing(string value)
    {
        var end = value.Length;
        while (end > 0 && TrailingPunctuation.Contains(value[end - 1]))
        {
            if (!Plausible(value[..(end - 1)])) break;
            end--;
        }
        return (value[..end], value[end..]);
    }

    /// <summary>Raw <c>MEDIA:</c> values in the text, quotes intact; bare captures shed trailing sentence punctuation and
    /// captures that can't name a file are dropped.</summary>
    public static IEnumerable<string> Values(string text)
    {
        if (!text.Contains("MEDIA:", StringComparison.Ordinal)) yield break;
        foreach (Match match in s_tag.Matches(text))
        {
            var value = match.Groups["inline"].Value;
            var (path, punctuation) = SplitTrailing(UnquotePath(value));
            if (!Plausible(path)) continue;
            yield return punctuation.Length > 0 ? value[..^punctuation.Length] : value;
        }
    }
}
