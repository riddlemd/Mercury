using System.Security.Cryptography;
using System.Text;

namespace Mercury.Core.Chat;

/// <summary>What one read of a file on another machine gave back: its <c>data:</c> URL, or the HTTP status and the gateway's
/// reason when it refused (no status: the link dropped or the machine isn't connected).</summary>
public sealed record RemoteRead(string? DataUrl, int? Status = null, string? Reason = null)
{
    public bool Ok => DataUrl is not null;
}

/// <summary>
/// Rules for a file a chat on another machine names (a <c>MEDIA:</c> card, a file link, an Overview item): the words for
/// a refusal, which files get a thumbnail, and where the local copy that opens it is kept. Pure: the fetching is the app's.
/// </summary>
public static class RemoteFile
{
    /// <summary>The largest image read over for a thumbnail (as a local one: <c>FileThumb</c>).</summary>
    public const int ThumbMaxBytes = 8 * 1024 * 1024;

    private static readonly HashSet<string> s_images = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".svg", ".avif", ".ico" };

    /// <summary>Whether a path names an image, by its extension: only those are read over for a thumbnail.</summary>
    public static bool IsImage(string path) => s_images.Contains(Path.GetExtension(Strip(path)));

    /// <summary>Why the machine didn't hand the file over, in plain words naming it.</summary>
    public static string Problem(RemoteRead read, string machine) => read.Status switch
    {
        404 => $"Not on {machine} any more",
        413 => $"Too large to bring over from {machine}",
        403 => $"{machine} won't hand that file over",
        null when read.Reason is null => $"{machine} isn't connected",
        _ => $"Couldn't get it from {machine}" + (read.Reason is { Length: > 0 } r ? $": {r}" : ""),
    };

    /// <summary>
    /// Where the local copy of a remote file is kept: one folder per machine, a short hash of the remote path (two files
    /// with one name don't collide, and the same file lands in the same place each time), then the file's own name so the
    /// app that opens it sees the right extension.
    /// </summary>
    public static string CachePath(string root, string machineId, string remotePath)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(remotePath)))[..12].ToLowerInvariant();
        return Path.Combine(root, Safe(machineId), hash, Safe(FileName(remotePath)));
    }

    /// <summary>The file name a remote path ends in, whichever machine's separators it uses.</summary>
    public static string FileName(string remotePath)
    {
        var path = Strip(remotePath).TrimEnd('/', '\\');
        var cut = path.LastIndexOfAny(['/', '\\']);
        var name = cut >= 0 ? path[(cut + 1)..] : path;
        return name.Length > 0 ? name : "file";
    }

    // A file:// address names its path; the rest of the rules read the path itself.
    private static string Strip(string path) =>
        path.StartsWith("file://", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(path, UriKind.Absolute, out var uri) ? uri.LocalPath : path;

    // Kept to what every file system takes: no separators, no reserved characters, never empty, never "." or "..".
    private static string Safe(string name)
    {
        var invalid = Path.GetInvalidFileNameChars().Concat(['/', '\\', ':', '*', '?', '"', '<', '>', '|']).ToHashSet();
        var cleaned = new string([.. name.Select(c => invalid.Contains(c) || char.IsControl(c) ? '_' : c)]).Trim().TrimEnd('.');
        return cleaned is "" or "." or ".." ? "file" : cleaned;
    }
}
