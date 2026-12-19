using System.Text;

namespace Mercury.Core.Preview;

/// <summary>What the pane has to draw for a tab: a page's text, a data URL for an image or PDF, or why there is nothing.</summary>
public sealed record PreviewContent(string? Html, string? DataUrl, string? Problem)
{
    /// <summary>The largest file the pane takes. Lower than the reference client's 16 MB: the bytes cross the page bridge as one string.</summary>
    public const long MaxBytes = 8 * 1024 * 1024;

    public static PreviewContent Failed(string problem) => new(null, null, problem);

    /// <summary>A local file read on this Mac.</summary>
    public static PreviewContent FromFile(PreviewKind kind, string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return Failed("This file isn't on this Mac any more");
            if (info.Length > MaxBytes) return Failed($"Too big to preview ({info.Length / 1024 / 1024} MB; the limit is {MaxBytes / 1024 / 1024} MB)");
            return FromBytes(kind, path, File.ReadAllBytes(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Failed($"Couldn't read this file: {e.Message}");
        }
    }

    /// <summary>A file's bytes, by what the pane shows them as.</summary>
    public static PreviewContent FromBytes(PreviewKind kind, string path, byte[] bytes)
    {
        switch (kind)
        {
            case PreviewKind.Html:
                return new(Encoding.UTF8.GetString(bytes), null, null);
            case PreviewKind.Image:
                var mime = Chat.Attachments.SniffImage(bytes) ?? (Path.GetExtension(path).Equals(".svg", StringComparison.OrdinalIgnoreCase) && LooksLikeSvg(bytes) ? "image/svg+xml" : null);
                return mime is null ? Failed("Not an image the pane can draw") : new(null, Chat.Attachments.DataUrl(mime, bytes), null);
            case PreviewKind.Pdf:
                return bytes.Length >= 5 && Encoding.ASCII.GetString(bytes, 0, 5) == "%PDF-"
                    ? new(null, Chat.Attachments.DataUrl("application/pdf", bytes), null)
                    : Failed("Not a PDF");
            default:
                return Failed("Nothing to draw");
        }
    }

    private static bool LooksLikeSvg(byte[] bytes) =>
        Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, 1024)).Contains("<svg", StringComparison.OrdinalIgnoreCase);

    /// <summary>The data URL in a gateway's <c>/api/fs/read-data-url</c> answer: the reference client accepts a bare string or <c>{dataUrl}</c>.</summary>
    public static string? DataUrlOf(System.Text.Json.Nodes.JsonNode? body) => body switch
    {
        System.Text.Json.Nodes.JsonValue v when v.TryGetValue<string>(out var s) => s,
        System.Text.Json.Nodes.JsonObject o when o["dataUrl"] is System.Text.Json.Nodes.JsonValue d && d.TryGetValue<string>(out var u) => u,
        _ => null,
    };

    /// <summary>A file a remote machine's gateway handed over as a <c>data:</c> URL (its <c>/api/fs/read-data-url</c>).</summary>
    public static PreviewContent FromDataUrl(PreviewKind kind, string path, string? dataUrl)
    {
        if (string.IsNullOrEmpty(dataUrl) || !dataUrl.StartsWith("data:", StringComparison.Ordinal)) return Failed("The machine sent nothing back");
        var comma = dataUrl.IndexOf(',');
        if (comma < 0 || !dataUrl[..comma].EndsWith(";base64", StringComparison.Ordinal)) return Failed("The machine's answer wasn't readable");
        try
        {
            var bytes = Convert.FromBase64String(dataUrl[(comma + 1)..]);
            return bytes.Length > MaxBytes ? Failed($"Too big to preview ({bytes.Length / 1024 / 1024} MB; the limit is {MaxBytes / 1024 / 1024} MB)") : FromBytes(kind, path, bytes);
        }
        catch (FormatException) { return Failed("The machine's answer wasn't readable"); }
    }
}
