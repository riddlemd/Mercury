using System.Text.Json.Nodes;
using Mercury.Core.Agents;
using Mercury.Core.Gateway;

namespace Mercury.Core.Groups.Store;

/// <summary>A file's change metadata from <c>GET /api/fs/stat</c>: <see cref="Stamp"/> is Hermes's opaque change validator
/// (path, inode, size, mtime and change time hashed), so any rewrite moves it.</summary>
public sealed record FileStat(string Stamp, double MtimeMs, long Size);

/// <summary>One entry of a folder listing.</summary>
public sealed record FileEntry(string Name, string Path, bool IsDirectory);

/// <summary>A file call on a machine failed (refused, unreachable, too large); the message says why in plain words.</summary>
public sealed class MachineFilesException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// The files of one Hermes machine, reached through its dashboard file API with the connection Mercury already has. The
/// group store keeps its folder under <see cref="HomeAsync"/> (the machine's root Hermes home). Paths are the machine's
/// own (backslashes on Windows). Protocol: <c>docs/group-store-protocol.md</c>.
/// </summary>
public interface IMachineFiles
{
    /// <summary>The machine's root Hermes home (the shortest profile path in <c>GET /api/profiles</c>).</summary>
    Task<string> HomeAsync(CancellationToken ct = default);

    /// <summary>The file's metadata, or null when there is no such file.</summary>
    Task<FileStat?> StatAsync(string path, CancellationToken ct = default);

    /// <summary>The whole file as text, or null when there is no such file.</summary>
    Task<string?> ReadTextAsync(string path, CancellationToken ct = default);

    /// <summary>Writes the file whole (Hermes stages a temp file and replaces). The parent folder must exist.</summary>
    Task WriteTextAsync(string path, string content, CancellationToken ct = default);

    /// <summary>Makes the folder and its parents; an existing folder is fine.</summary>
    Task MkdirAsync(string path, CancellationToken ct = default);

    Task DeleteAsync(string path, bool recursive, CancellationToken ct = default);

    /// <summary>The folder's entries, or null when there is no such folder.</summary>
    Task<IReadOnlyList<FileEntry>?> ListAsync(string path, CancellationToken ct = default);

    /// <summary>Every agent on the machine with its own home, asked fresh each time (a rename moves a home); null when the machine
    /// can't say. Nothing is concluded about a member from a null or empty list.</summary>
    Task<IReadOnlyList<MachineAgent>?> AgentsAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<MachineAgent>?>(null);
}

/// <summary>
/// <see cref="IMachineFiles"/> over a machine's <see cref="IRestClient"/> (the remote's token client or this device's ticket
/// client): <c>/api/fs/stat</c>, <c>/api/fs/read-text</c>, <c>/api/fs/write-text</c>, <c>/api/fs/list</c>,
/// <c>/api/files/mkdir</c>, <c>DELETE /api/files</c>, and <c>/api/profiles</c> for the home.
/// </summary>
public sealed class RestMachineFiles(IRestClient http) : IMachineFiles
{
    private string? _home;

    public IRestClient Rest => http;

    private static string Q(string path) => Uri.EscapeDataString(path);

    public async Task<string> HomeAsync(CancellationToken ct = default)
    {
        if (_home is { } known) return known;
        var body = (await Call(() => http.GetAsync("/api/profiles", null, ct: ct), ct).ConfigureAwait(false)).Body;
        var home = RootHome(AgentParse.Directory(body).Agents.Select(a => a.Path));
        return _home = home ?? throw new MachineFilesException("the machine didn't report its Hermes home");
    }

    public async Task<IReadOnlyList<MachineAgent>?> AgentsAsync(CancellationToken ct = default)
    {
        var body = (await Call(() => http.GetAsync("/api/profiles", null, ct: ct), ct).ConfigureAwait(false)).Body;
        return [.. AgentParse.Directory(body).Agents.Where(a => !string.IsNullOrWhiteSpace(a.Name) && !string.IsNullOrWhiteSpace(a.Path)).Select(a => new MachineAgent(a.Name, a.Path!.TrimEnd('/', '\\')))];
    }

    /// <summary>The root home among the profiles' paths: the shortest (every profile lives under it).</summary>
    public static string? RootHome(IEnumerable<string?> paths) =>
        paths.Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p!.TrimEnd('/', '\\')).OrderBy(p => p.Length).ThenBy(p => p, StringComparer.Ordinal).FirstOrDefault();

    public async Task<FileStat?> StatAsync(string path, CancellationToken ct = default)
    {
        var body = await Missing(() => http.GetAsync($"/api/fs/stat?path={Q(path)}", null, ct: ct), ct).ConfigureAwait(false);
        if (body is null) return null;
        var stamp = body["stamp"]?.ToString();
        if (string.IsNullOrEmpty(stamp)) throw new MachineFilesException("the machine answered a stat without a stamp");
        return new FileStat(stamp, Number(body["mtimeMs"]), (long)Number(body["size"]));
    }

    public async Task<string?> ReadTextAsync(string path, CancellationToken ct = default)
    {
        var body = await Missing(() => http.GetAsync($"/api/fs/read-text?path={Q(path)}", null, ct: ct), ct).ConfigureAwait(false);
        if (body is null) return null;
        // read-text answers at most 512 KiB of a file; a cut copy must never be written back.
        if (body["truncated"] is JsonValue t && t.GetValueKind() == System.Text.Json.JsonValueKind.True)
            throw new MachineFilesException($"{FileName(path)} is too large to read whole");
        return Lf(body["text"]?.ToString() ?? "");
    }

    // Mercury's files are LF everywhere. A Windows Hermes saves text in Python's text mode, turning every \n into \r\n (and a
    // \r\n into \r\r\n), and reads bytes back as they are: so LF goes out and CRLF is folded on the way in, or a file written
    // and read back would never compare equal and would be rewritten on every refresh.
    public Task WriteTextAsync(string path, string content, CancellationToken ct = default) =>
        Call(() => http.SendAsync(HttpMethod.Post, "/api/fs/write-text", new JsonObject { ["path"] = path, ["content"] = Lf(content) }, null, ct), ct);

    /// <summary>The text with every CRLF (and a stray CR before it) as a bare LF.</summary>
    public static string Lf(string text) => text.Contains('\r') ? System.Text.RegularExpressions.Regex.Replace(text, "\r+\n", "\n") : text;

    public Task MkdirAsync(string path, CancellationToken ct = default) =>
        Call(() => http.SendAsync(HttpMethod.Post, "/api/files/mkdir", new JsonObject { ["path"] = path }, null, ct), ct);

    public Task DeleteAsync(string path, bool recursive, CancellationToken ct = default) =>
        Call(() => http.SendAsync(HttpMethod.Delete, "/api/files", new JsonObject { ["path"] = path, ["recursive"] = recursive }, null, ct), ct);

    public async Task<IReadOnlyList<FileEntry>?> ListAsync(string path, CancellationToken ct = default)
    {
        var body = (await Call(() => http.GetAsync($"/api/fs/list?path={Q(path)}", null, ct: ct), ct).ConfigureAwait(false)).Body;
        // A missing folder is an empty listing with error ENOENT (or ENOTDIR), not a 404.
        if (body?["error"]?.ToString() is "ENOENT" or "ENOTDIR") return null;
        if (body?["error"]?.ToString() is { Length: > 0 } error) throw new MachineFilesException($"couldn't list {FileName(path)}: {error}");
        return
        [
            .. (body?["entries"] as JsonArray ?? []).OfType<JsonObject>()
                .Select(e => new FileEntry(e["name"]?.ToString() ?? "", e["path"]?.ToString() ?? "", e["isDirectory"] is JsonValue d && d.GetValueKind() == System.Text.Json.JsonValueKind.True))
                .Where(e => e.Name.Length > 0),
        ];
    }

    private static double Number(JsonNode? node) => node is JsonValue v && v.TryGetValue<double>(out var d) ? d : 0;

    private static string FileName(string path) => path[(path.LastIndexOfAny(['/', '\\']) + 1)..];

    // A 404 is "no such file"; every other refusal is a failure with the gateway's reason.
    private static async Task<JsonNode?> Missing(Func<Task<RestResponse>> call, CancellationToken ct)
    {
        try { return (await call().ConfigureAwait(false)).Body ?? new JsonObject(); }
        catch (GatewayRpcException e) when (e.Code == 404) { return null; }
        catch (Exception e) when (Failure(e, ct) is { } failure) { throw failure; }
    }

    private static async Task<T> Call<T>(Func<Task<T>> call, CancellationToken ct)
    {
        try { return await call().ConfigureAwait(false); }
        catch (Exception e) when (Failure(e, ct) is { } failure) { throw failure; }
    }

    private static Task Call(Func<Task<JsonNode?>> call, CancellationToken ct) => Call<JsonNode?>(call, ct);

    // Every transport, auth, parse and timeout failure becomes the per-machine exception callers catch, so one machine's
    // error can't abort a pass over all of them; a cancel the caller asked for (not an HTTP timeout) stays a cancel.
    private static MachineFilesException? Failure(Exception e, CancellationToken ct) => e switch
    {
        GatewayRpcException r => new(r.Reason, e),
        OperationCanceledException when ct.IsCancellationRequested => null,
        OperationCanceledException => new("the machine didn't answer in time", e),
        HttpRequestException or GatewayConnectException or GatewayDisconnectedException or System.Text.Json.JsonException => new(e.Message, e),
        _ => null,
    };
}
