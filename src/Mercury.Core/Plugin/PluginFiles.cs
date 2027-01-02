using System.Security.Cryptography;
using System.Text;
using Mercury.Core.Gateway;
using Mercury.Core.Groups.Store;

namespace Mercury.Core.Plugin;

/// <summary>A plugin file that couldn't be written and read back as the bundled copy in every try.</summary>
public sealed class PluginWriteException(string file, string why) : Exception($"couldn't write {file}: {why}")
{
    public string File => file;
}

/// <summary>How the plugin's files are written and compared: the order they are written in, whether a copy on a machine is the
/// bundled one (by content hash, line endings aside), and which write failures are worth trying again.</summary>
public static class PluginFiles
{
    /// <summary>The files in the order an install writes them: <c>plugin.yaml</c> last, so a copy names the new version only once
    /// the rest of it is in place.</summary>
    public static IEnumerable<PluginFile> InWriteOrder(IEnumerable<PluginFile> files) =>
        files.OrderBy(f => f.Name == "plugin.yaml" ? 1 : 0);

    /// <summary>The SHA-256 of a file's text with its line endings as LF (Hermes on Windows writes CRLF; the content is the same).</summary>
    public static string Hash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(RestMachineFiles.Lf(text))));

    /// <summary>One hash over every file, name and content, in the bundled order: two copies with the same digest are the same install.</summary>
    public static string Digest(IEnumerable<(string Name, string? Text)> files)
    {
        var all = new StringBuilder();
        foreach (var (name, text) in files) all.Append(name).Append('\0').Append(text is null ? "-" : Hash(text)).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(all.ToString())));
    }

    /// <summary>Whether the text read back is the bundled file (a missing file never is).</summary>
    public static bool Same(string bundled, string? installed) => installed is not null && Hash(bundled) == Hash(installed);

    /// <summary>The bundled files whose copy on the machine is missing or different, in the bundled order; empty when the digests match.</summary>
    public static IReadOnlyList<string> Differing(IReadOnlyList<PluginFile> bundled, IReadOnlyDictionary<string, string?> installed)
    {
        var theirs = bundled.Select(f => (f.Name, installed.GetValueOrDefault(f.Name)));
        if (Digest(bundled.Select(f => (f.Name, (string?)f.Text))) == Digest(theirs)) return [];
        return [.. bundled.Where(f => !Same(f.Text, installed.GetValueOrDefault(f.Name))).Select(f => f.Name)];
    }

    /// <summary>A failure a second try may not meet: a dropped or refused connection, a timeout, the machine's own server error.
    /// A refusal that names a reason (a path Hermes won't write, bad input) fails the same way every time.</summary>
    public static bool Transient(Exception e)
    {
        for (Exception? x = e; x is not null; x = x.InnerException)
        {
            switch (x)
            {
                case HttpRequestException or TimeoutException or IOException or GatewayConnectException or GatewayDisconnectedException:
                case OperationCanceledException:
                    return true;
                case GatewayRpcException r:
                    return r.Code is null or >= 500 || r.Reason is "request_timeout";
            }
        }
        return false;
    }

    /// <summary>The error and what lay under it, for the peer log: "MachineFilesException: An error occurred while sending the
    /// request. &lt;- HttpRequestException: … &lt;- SocketException: …".</summary>
    public static string Describe(Exception e)
    {
        var parts = new List<string>();
        for (Exception? x = e; x is not null && parts.Count < 5; x = x.InnerException) parts.Add($"{x.GetType().Name}: {x.Message}");
        return string.Join(" <- ", parts);
    }
}
