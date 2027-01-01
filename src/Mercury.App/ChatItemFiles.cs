using Mercury.Core.ChatItems;
using Mercury.Core.Preview;
using Mercury.Core.Chat;

namespace Mercury.App;

/// <summary>How a chat's file or link is found and opened from this Mac; the chat items pane and the Library share it.</summary>
internal static class ChatItemFiles
{
    private static readonly string s_home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>The file on this Mac an item names: a <c>file://</c> address, a path relative to the chat's folder, or an absolute/home path.</summary>
    public static string? LocalPath(ChatItem item, string? cwd)
    {
        var value = item.Value;
        if (value.StartsWith("file://", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.IsFile) return uri.LocalPath;
        if ((value.StartsWith("./", StringComparison.Ordinal) || value.StartsWith("../", StringComparison.Ordinal)) && cwd is { Length: > 0 })
            return Path.GetFullPath(Path.Join(cwd, value));
        return new ToolFile(value).Local(s_home);
    }

    /// <summary>The path a remote chat's item names, as its machine reads it: a <c>file://</c> address's path, anything else as
    /// written (its gateway resolves <c>~</c> and a path relative to the chat's folder).</summary>
    public static string RemotePath(ChatItem item) =>
        item.Value.StartsWith("file://", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(item.Value, UriKind.Absolute, out var uri) && uri.IsFile
            ? Uri.UnescapeDataString(uri.AbsolutePath) : item.Value;

    /// <summary>Why a file can't be opened from here, or null: a file on another machine (unless the pane can load it) or gone from this one.</summary>
    public static string? Problem(ChatItem item, string? cwd, string? remoteGateway)
    {
        if (item.Value.StartsWith("data:", StringComparison.Ordinal)) return null;
        var path = LocalPath(item, cwd) ?? item.Value;
        return PreviewTargets.FileProblem(path, remoteGateway, s_home, File.Exists);
    }

    public static async Task OpenLinkAsync(ChatItem item)
    {
        if (Uri.TryCreate(item.Value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https") await Riftway.Shell.OpenExternalAsync(uri.AbsoluteUri);
    }
}

/// <summary>The row icons of a chat's items, as the pane and the Library draw them.</summary>
internal static class ChatItemIcons
{
    public const string File = "<path d=\"M14 3H7a2 2 0 0 0-2 2v14a2 2 0 0 0 2 2h10a2 2 0 0 0 2-2V8z\"/><path d=\"M14 3v5h5\"/>";
    public const string Link = "<circle cx=\"12\" cy=\"12\" r=\"9\"/><path d=\"M3 12h18M12 3a14 14 0 0 1 0 18M12 3a14 14 0 0 0 0 18\"/>";

    public static string Artifact(ChatArtifactKind kind) => kind switch
    {
        ChatArtifactKind.Html => "<rect x=\"3\" y=\"4\" width=\"18\" height=\"16\" rx=\"2\"/><path d=\"M3 9h18\"/>",
        ChatArtifactKind.Svg => "<rect x=\"3\" y=\"3\" width=\"18\" height=\"18\" rx=\"2\"/><circle cx=\"9\" cy=\"9\" r=\"2\"/><path d=\"m21 15-5-5L5 21\"/>",
        _ => "<path d=\"m8 7-5 5 5 5M16 7l5 5-5 5\"/>",
    };
}
