using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Mercury.Core.Chat;

public enum AttachmentKind { Image, Audio, Video, File, Folder, Url }

/// <summary>One attachment as a bubble shows it: a thumbnail for an image, a chip for anything else.</summary>
/// <param name="Path">Where the gateway keeps it (a stored image is read back through <c>/api/media</c>).</param>
/// <param name="PreviewUrl">A data URL the bubble can paint at once (a just-sent image), else null.</param>
public sealed record MessageAttachment(AttachmentKind Kind, string Name, string? Path = null, string? PreviewUrl = null);

/// <summary>A file waiting in the composer. Pasted and dropped files carry their bytes; picked files their path.</summary>
public sealed record ComposerAttachment
{
    public required string Id { get; init; }
    public required AttachmentKind Kind { get; init; }
    public required string Name { get; init; }
    public required string Mime { get; init; }
    public long Size { get; init; }
    public byte[]? Bytes { get; init; }
    public string? LocalPath { get; init; }
    public string? PreviewUrl { get; init; }

    /// <summary>A link or other context reference that leads the text as written (<c>@url:…</c>), staged nowhere.</summary>
    public string? RefText { get; init; }

    /// <summary>Images and clips ride <c>prompt.submit</c>'s <c>attachments</c>; every other file becomes an
    /// <c>@file:</c> reference in the text.</summary>
    public bool IsMedia => Kind is AttachmentKind.Image or AttachmentKind.Audio or AttachmentKind.Video;

    public MessageAttachment Display => new(Kind, Name, LocalPath, PreviewUrl);

    // A picked file's bytes could hold a whole video; only its name, size and path may reach a log.
    public override string ToString() => $"{Kind} {Name} ({Size} bytes)";
}

/// <summary>The gateway's attachment rules (<c>gateway/session_ingress_media.py</c>, <c>tui_gateway/prompt_attachments.py</c>)
/// and the reference client's stored-turn parser (<c>lib/chat-messages/hydration.ts</c>, <c>lib/media-attachments.ts</c>).</summary>
public static partial class Attachments
{
    /// <summary>Images plus clips one message may carry (<c>_ATTACHMENT_LIMIT</c>).</summary>
    public const int MaxMedia = 10;
    public const long MaxImageBytes = 25L << 20;
    public const long MaxClipBytes = 64L << 20;
    public const long MaxFileBytes = 256L << 20;
    /// <summary>Above this, the bubble shows a chip rather than holding the whole image as a data URL.</summary>
    public const long MaxPreviewBytes = 8L << 20;
    /// <summary>A text paste longer than this becomes a <c>pasted_content</c> file chip (<c>composer/large-paste.ts</c>).</summary>
    public const int LargePasteChars = 3000;

    public const string ImageCaption = "What do you see in this image?";
    public const string ClipCaption = "What's in this attachment?";

    private static readonly HashSet<string> AudioExtensions = ["wav", "mp3", "m4a", "aac", "ogg", "oga", "opus", "flac", "weba", "aiff", "aif", "amr"];
    private static readonly HashSet<string> VideoExtensions = ["mp4", "mov", "m4v", "mkv", "avi", "mpeg", "mpg", "3gp", "wmv", "flv", "webm"];

    /// <summary>
    /// A link from the Add URL dialog as a composer chip (the reference client's <c>addContextRefAttachment</c>): its
    /// <c>@url:</c> ref leads the text and the gateway fetches the page as context for the turn. Null for anything
    /// that is not a full http(s) link.
    /// </summary>
    public static ComposerAttachment? FromUrl(string url)
    {
        url = url.Trim();
        if (!ComposerRefs.LooksLikeUrl(url)) return null;
        var refText = $"@url:{ComposerRefs.FormatRefValue(url)}";
        // The same link twice is one chip, as the reference client keys it on the ref.
        return new ComposerAttachment { Id = "url:" + refText, Kind = AttachmentKind.Url, Name = url, Mime = "text/uri-list", RefText = refText };
    }

    /// <summary>A composer attachment from a file's bytes; the problem instead when the gateway would refuse it.</summary>
    public static (ComposerAttachment? Attachment, string? Problem) FromBytes(string name, byte[] bytes, string? localPath = null)
    {
        name = string.IsNullOrWhiteSpace(name) ? "attachment" : Path.GetFileName(name);
        var (kind, mime) = Classify(name, bytes);
        var cap = kind switch { AttachmentKind.Image => MaxImageBytes, AttachmentKind.Audio or AttachmentKind.Video => MaxClipBytes, _ => MaxFileBytes };
        if (bytes.LongLength > cap) return (null, $"{name} is too large ({Megabytes(bytes.LongLength)} MB; the limit is {cap >> 20} MB).");
        var preview = kind == AttachmentKind.Image && bytes.LongLength <= MaxPreviewBytes ? $"data:{mime};base64,{Convert.ToBase64String(bytes)}" : null;
        return (new ComposerAttachment
        {
            Id = Guid.NewGuid().ToString("N"), Kind = kind, Name = name, Mime = mime, Size = bytes.LongLength, Bytes = bytes,
            LocalPath = localPath, PreviewUrl = preview,
        }, null);
    }

    /// <summary>A file picked on this Mac. Images and clips are read now (they cross as bytes); other files are read
    /// only if the gateway can't open the path itself.</summary>
    public static async Task<(ComposerAttachment? Attachment, string? Problem)> FromFileAsync(string path, CancellationToken ct = default)
    {
        var name = Path.GetFileName(path);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return (null, $"{name} no longer exists.");
            var byName = KindByExtension(name);
            if (byName is AttachmentKind.Image or AttachmentKind.Audio or AttachmentKind.Video)
                return FromBytes(name, await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false), path);
            return (new ComposerAttachment
            {
                Id = Guid.NewGuid().ToString("N"), Kind = AttachmentKind.File, Name = name, Mime = MimeByExtension(name),
                Size = info.Length, LocalPath = path,
            }, null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return (null, $"Couldn't read {name}: {e.Message}");
        }
    }

    /// <summary>
    /// What an edited or retried turn sends again for the files it already carried (the gateway kept them): images and
    /// clips ride <c>prompt.submit.attachments</c> by their stored path, files, folders and links lead the text as
    /// refs. An attachment with no path (never stored) can't be sent again and is left out.
    /// </summary>
    public static (IReadOnlyList<string> Refs, JsonArray? Media) Resend(IReadOnlyList<MessageAttachment> kept)
    {
        var refs = new List<string>();
        var media = new JsonArray();
        foreach (var a in kept)
        {
            if (a.Path is not { Length: > 0 } path) continue;
            if (a.Kind is AttachmentKind.Image or AttachmentKind.Audio or AttachmentKind.Video)
                media.Add(new JsonObject { ["path"] = path, ["mime"] = MimeByExtension(path) });
            else
            {
                var kind = a.Kind switch { AttachmentKind.Folder => "folder", AttachmentKind.Url => "url", _ => "file" };
                refs.Add($"@{kind}:{(path.Any(char.IsWhiteSpace) ? $"\"{path}\"" : path)}");
            }
        }
        return (refs, media.Count > 0 ? media : null);
    }

    /// <summary>The text <c>prompt.submit</c> carries: the <c>@file:</c> refs, a blank line, then what was typed;
    /// with neither, the reference client's default caption (<c>use-prompt-actions/submit.ts</c>).</summary>
    public static string ComposeText(string typed, IReadOnlyList<string> refs, IEnumerable<AttachmentKind> kinds)
    {
        var joined = string.Join("\n\n", new[] { string.Join("\n", refs.Where(r => r.Length > 0)), typed }.Where(s => s.Length > 0));
        if (joined.Length > 0) return joined;
        var all = kinds.ToList();
        return all.Any(k => k is AttachmentKind.Audio or AttachmentKind.Video) ? ClipCaption
            : all.Contains(AttachmentKind.Image) ? ImageCaption : "";
    }

    /// <summary>
    /// A stored (or gateway-echoed) user turn split into what was typed and the attachments its bubble shows: clip
    /// hint lines, the trailing image hints with their <c>[screenshot]</c> placeholders, then the leading ref block.
    /// </summary>
    public static (string Text, IReadOnlyList<MessageAttachment> Attachments) Split(string text)
    {
        var (afterClips, clips) = LiftClips(text);
        var (afterImages, images) = LiftImages(afterClips);
        var visible = DropAttachedContext(afterImages);
        var (prose, files) = LiftLeadingRefs(visible);
        if (clips.Count + images.Count + files.Count == 0) return (visible == text.Trim() ? text : visible, []);
        var all = new List<MessageAttachment>(files);
        all.AddRange(images);
        all.AddRange(clips);
        // A media-only turn's default caption is the gateway's, not something the person typed.
        if (prose == ClipCaption && clips.Count > 0 || prose == ImageCaption && images.Count > 0) prose = "";
        return (prose, all);
    }

    private static (string, List<MessageAttachment>) LiftClips(string text)
    {
        var found = new List<MessageAttachment>();
        if (!ClipMarker().IsMatch(text)) return (text, found);
        var kept = new List<string>();
        var inFrames = false;
        var lines = text.Split('\n');
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (ClipPath(trimmed) is var (kind, path))
            {
                found.Add(new MessageAttachment(kind, Path.GetFileName(path), path));
                continue;
            }
            if (VideoFramesLine().IsMatch(trimmed)) { inFrames = true; continue; }
            if (trimmed == "[audio omitted: not kept in saved history]") continue;
            if (inFrames && ScreenshotLine().IsMatch(trimmed)) continue;
            inFrames = false;
            kept.Add(line);
        }
        return found.Count == 0 && kept.Count == lines.Length ? (text, found) : (string.Join('\n', kept).Trim(), found);
    }

    private static (AttachmentKind, string)? ClipPath(string line)
    {
        if (ClipHintLine().Match(line) is { Success: true } hint)
            return (hint.Groups[1].Value == "Audio" ? AttachmentKind.Audio : AttachmentKind.Video, hint.Groups[2].Value.Trim());
        if (ClipNoteLine().Match(line) is { Success: true } note)
            return (note.Groups[1].Value.StartsWith("an audio", StringComparison.Ordinal) ? AttachmentKind.Audio : AttachmentKind.Video, note.Groups[2].Value.Trim());
        if (InboundClipNoteLine().Match(line) is { Success: true } inbound)
            return (inbound.Groups[1].Value.StartsWith("an audio", StringComparison.Ordinal) ? AttachmentKind.Audio : AttachmentKind.Video, inbound.Groups[2].Value.Trim());
        return null;
    }

    private static (string, List<MessageAttachment>) LiftImages(string text)
    {
        var found = new List<MessageAttachment>();
        if (ImageSuffix().Match(text) is not { Success: true } suffix) return (text, found);
        var paths = ImageHintLine().Matches(suffix.Groups[1].Value).Select(m => m.Groups[1].Value).ToList();
        var placeholders = ScreenshotToken().Matches(suffix.Groups[2].Value).Count;
        // A caption that merely quotes the hint format isn't the gateway's suffix.
        if (paths.Count != placeholders) return (text, found);
        found.AddRange(paths.Select(p => new MessageAttachment(AttachmentKind.Image, Path.GetFileName(p), p)));
        return (text[..suffix.Index], found);
    }

    /// <summary>The gateway inlines each attached file after the prose (<c>--- Attached Context ---</c>) and may add
    /// <c>--- Context Warnings ---</c>; neither is what the person typed. A ref only the context names (an older
    /// gateway dropped it from the prose) moves to the top, where it becomes a chip.</summary>
    private static string DropAttachedContext(string text)
    {
        if (AttachedContextMarker().Match(text) is not { Success: true } marker) return ContextWarnings().Replace(text, "").Trim();
        var visible = ContextWarnings().Replace(text[..marker.Index], "").Trim();
        var missing = ContextRef().Matches(text[(marker.Index + marker.Length)..]).Select(m => m.Value).Distinct()
            .Where(r => !visible.Contains(r, StringComparison.Ordinal)).ToList();
        return missing.Count == 0 ? visible : string.Join("\n", missing) + (visible.Length > 0 ? "\n\n" + visible : "");
    }

    private static (string, List<MessageAttachment>) LiftLeadingRefs(string text)
    {
        var found = new List<MessageAttachment>();
        var lines = text.TrimStart().Split('\n').ToList();
        while (lines.Count > 0 && RefLine().Match(lines[0].TrimEnd()) is { Success: true } line)
        {
            lines.RemoveAt(0);
            var value = Unquote(line.Groups[2].Value);
            var kind = line.Groups[1].Value switch
            {
                "image" => AttachmentKind.Image,
                "folder" => AttachmentKind.Folder,
                "url" => AttachmentKind.Url,
                _ => KindByExtension(value) is var k and (AttachmentKind.Audio or AttachmentKind.Video) ? k : AttachmentKind.File,
            };
            var name = kind == AttachmentKind.Url ? value : Path.GetFileName(value.TrimEnd('/'));
            found.Add(new MessageAttachment(kind, name.Length > 0 ? name : value, value));
        }
        return (string.Join('\n', lines).Trim(), found);
    }

    private static string Unquote(string raw) =>
        raw.Length >= 2 && raw[0] == raw[^1] && raw[0] is '"' or '\'' or '`' ? raw[1..^1] : raw;

    /// <summary>What the bytes are: an image by its magic bytes (as the gateway decides), a clip by extension.</summary>
    private static (AttachmentKind, string) Classify(string name, ReadOnlySpan<byte> bytes)
    {
        if (SniffImage(bytes) is { } image) return (AttachmentKind.Image, image);
        return KindByExtension(name) switch
        {
            AttachmentKind.Audio => (AttachmentKind.Audio, MimeByExtension(name)),
            AttachmentKind.Video => (AttachmentKind.Video, MimeByExtension(name)),
            _ => (AttachmentKind.File, MimeByExtension(name)),
        };
    }

    /// <summary>png, jpeg, gif or webp: the only image types <c>prompt.submit</c> admits.</summary>
    public static string? SniffImage(ReadOnlySpan<byte> b)
    {
        if (b.Length >= 8 && b[..8].SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A])) return "image/png";
        if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return "image/jpeg";
        if (b.Length >= 6 && (b[..6].SequenceEqual("GIF87a"u8) || b[..6].SequenceEqual("GIF89a"u8))) return "image/gif";
        if (b.Length >= 12 && b[..4].SequenceEqual("RIFF"u8) && b[8..12].SequenceEqual("WEBP"u8)) return "image/webp";
        return null;
    }

    public static AttachmentKind KindByExtension(string name)
    {
        var ext = Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
        if (ext is "png" or "jpg" or "jpeg" or "gif" or "webp") return AttachmentKind.Image;
        if (AudioExtensions.Contains(ext)) return AttachmentKind.Audio;
        if (VideoExtensions.Contains(ext)) return AttachmentKind.Video;
        return AttachmentKind.File;
    }

    public static string MimeByExtension(string name)
    {
        var ext = Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
        return ext switch
        {
            "png" => "image/png", "jpg" or "jpeg" => "image/jpeg", "gif" => "image/gif", "webp" => "image/webp",
            "txt" or "log" or "md" or "csv" => "text/plain", "json" => "application/json", "pdf" => "application/pdf",
            "mp3" => "audio/mpeg", "m4a" => "audio/mp4", "wav" => "audio/wav", "ogg" or "oga" or "opus" => "audio/ogg",
            "mp4" or "m4v" => "video/mp4", "mov" => "video/quicktime", "webm" => "video/webm",
            _ when AudioExtensions.Contains(ext) => $"audio/{ext}",
            _ when VideoExtensions.Contains(ext) => $"video/{ext}",
            _ => "application/octet-stream",
        };
    }

    public static string DataUrl(string mime, byte[] bytes) => $"data:{mime};base64,{Convert.ToBase64String(bytes)}";

    /// <summary>"pasted_content_2026-12-17_14-03-22.txt", as the reference client names a large paste.</summary>
    public static string PasteName(DateTimeOffset at) => $"pasted_content_{at:yyyy-MM-dd_HH-mm-ss}.txt";

    public static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        _ => $"{bytes / (1024.0 * 1024):0.#} MB",
    };

    private static string Megabytes(long bytes) => (bytes / (1024.0 * 1024)).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture);

    [GeneratedRegex(@" attached at: |\[Video frames from |\[The user (?:attached|sent) (?:an audio|a video)")]
    private static partial Regex ClipMarker();

    [GeneratedRegex(@"^\[(Audio|Video) attached at: (.+?)(?: \| [^\]|]*)?\]$")]
    private static partial Regex ClipHintLine();

    [GeneratedRegex(@"^\[The user attached (an audio file|a video) at: (.+)\]$")]
    private static partial Regex ClipNoteLine();

    [GeneratedRegex(@"^\[The user sent (an audio file|a video) attachment: '.*?'\. It is saved at: (.+?)\. Its content is not inlined here\..*\]$")]
    private static partial Regex InboundClipNoteLine();

    [GeneratedRegex(@"^\[Video frames from .+\]$")]
    private static partial Regex VideoFramesLine();

    [GeneratedRegex(@"^\[screenshot(?: detail=\w+)?\]$")]
    private static partial Regex ScreenshotLine();

    [GeneratedRegex(@"\n\n((?:\[Image attached(?: at)?: [^\n]+\]\n)+)((?:\[screenshot\](?:\n|\z))+)\z")]
    private static partial Regex ImageSuffix();

    [GeneratedRegex(@"^\[Image attached(?: at)?: (.+)\]$", RegexOptions.Multiline)]
    private static partial Regex ImageHintLine();

    [GeneratedRegex(@"\[screenshot\]")]
    private static partial Regex ScreenshotToken();

    [GeneratedRegex("^@(file|folder|url|image):(\"[^\"\\n]+\"|'[^'\\n]+'|`[^`\\n]+`|\\S+)$")]
    private static partial Regex RefLine();

    [GeneratedRegex(@"(?:^|\n)--- Attached Context ---\s*\n")]
    private static partial Regex AttachedContextMarker();

    [GeneratedRegex(@"(?:^|\n)--- Context Warnings ---[\s\S]*\z")]
    private static partial Regex ContextWarnings();

    [GeneratedRegex("@(file|folder|url|image|tool|terminal):(?:\"[^\"\\n]+\"|'[^'\\n]+'|`[^`\\n]+`|\\S+)")]
    private static partial Regex ContextRef();
}

/// <summary>A file couldn't be staged on the gateway; nothing was sent and the files go back to the composer.</summary>
public sealed class AttachmentException(string message) : Exception(message);
