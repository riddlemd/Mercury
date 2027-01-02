using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace Mercury.Core.Gateway;

/// <summary>REST to a gateway's dashboard API, local or remote. <c>profileHome</c> scopes a local request's ticket;
/// a remote has one credential for every profile and takes the profile in the route's own parameters.</summary>
public interface IRestClient : IDisposable
{
    Task<RestResponse> GetAsync(string path, string? profileHome, string? etag = null, CancellationToken ct = default);

    /// <summary>A write (POST/PUT/PATCH/DELETE) with an optional JSON body; the answer's body, if any.</summary>
    Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, string? profileHome, CancellationToken ct = default);

    /// <summary>Copies a file answer (<c>/api/fs/download</c>) into <paramref name="destination"/> as it arrives: no size cap, no
    /// JSON. A client that can't stream throws <see cref="NotSupportedException"/>; the caller reads the file another way.</summary>
    Task DownloadAsync(string path, string? profileHome, Stream destination, CancellationToken ct = default) =>
        throw new NotSupportedException("This connection can't stream a file.");
}

/// <summary>
/// REST to a remote gateway in token mode: every request carries <c>X-Hermes-Session-Token</c> and the extra headers
/// registered for it. A 401 or 403 is a refused credential (<see cref="GatewayAuthException"/>), never retried.
/// </summary>
public sealed class RemoteHttpClient : IRestClient
{
    private readonly GatewayTarget.Remote _target;
    private readonly HttpClient _http;

    /// <param name="disposeHandler">False when <paramref name="handler"/> is the machine's shared one (<see cref="RestHandlers"/>):
    /// disposing this client then leaves the handler, and every other client on it, working.</param>
    public RemoteHttpClient(GatewayTarget.Remote target, HttpMessageHandler? handler = null, bool disposeHandler = true)
    {
        _target = target;
        // Creating an agent can take minutes (skills seed); reads get their own 30 s limit.
        _http = new HttpClient(handler ?? CreateHandler(), handler is null || disposeHandler)
        {
            BaseAddress = new Uri(target.BaseUrl.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromSeconds(300),
        };
    }

    public async Task<RestResponse> GetAsync(string path, string? profileHome, string? etag = null, CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        return await SendCoreAsync(HttpMethod.Get, path, null, etag, timeout.Token).ConfigureAwait(false);
    }

    public async Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, string? profileHome, CancellationToken ct = default) =>
        (await SendCoreAsync(method, path, body, null, ct).ConfigureAwait(false)).Body;

    public async Task DownloadAsync(string path, string? profileHome, Stream destination, CancellationToken ct = default)
    {
        if (!path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal))
            throw new ArgumentException("REST path must start with a single '/'", nameof(path));
        using var request = new HttpRequestMessage(HttpMethod.Get, path.TrimStart('/'));
        request.Headers.Add("X-Hermes-Session-Token", _target.SessionToken);
        foreach (var (name, value) in _target.Headers ?? new Dictionary<string, string>()) request.Headers.TryAddWithoutValidation(name, value);
        // Headers first, then the body as it arrives: a large file never sits whole in memory.
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode || (int)response.StatusCode is >= 300 and < 400)
        {
            var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden && ReasonOf(text) is null)
                throw new GatewayAuthException($"The gateway refused the session token ({(int)response.StatusCode} {response.ReasonPhrase})");
            throw new GatewayRpcException($"GET {path.Split('?')[0]}", (int)response.StatusCode, ReasonOf(text) ?? response.ReasonPhrase ?? "http_error");
        }
        await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await body.CopyToAsync(destination, ct).ConfigureAwait(false);
    }

    private async Task<RestResponse> SendCoreAsync(HttpMethod method, string path, JsonNode? body, string? etag, CancellationToken ct)
    {
        // A path like "//host/x" would retarget the request, token and all, at another origin.
        if (!path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal))
            throw new ArgumentException("REST path must start with a single '/'", nameof(path));
        using var request = new HttpRequestMessage(method, path.TrimStart('/'));
        request.Headers.Add("X-Hermes-Session-Token", _target.SessionToken);
        foreach (var (name, value) in _target.Headers ?? new Dictionary<string, string>()) request.Headers.TryAddWithoutValidation(name, value);
        if (etag is not null) request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Parse(etag));
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        var newTag = response.Headers.ETag?.ToString();
        if (response.StatusCode == HttpStatusCode.NotModified) return new RestResponse(null, newTag ?? etag, true);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new GatewayAuthException($"The gateway refused the session token ({(int)response.StatusCode} {ReasonOf(text) ?? response.ReasonPhrase})");
        // An access proxy's login page answers 200 with HTML; it is a refusal, not data.
        if ((int)response.StatusCode is >= 300 and < 400 || text.TrimStart().StartsWith('<'))
            throw new GatewayAuthException("The gateway answered with a sign-in page instead of data; check its address and headers");
        if (!response.IsSuccessStatusCode)
            throw new GatewayRpcException($"{method.Method} {path.Split('?')[0]}", (int)response.StatusCode, ReasonOf(text) ?? response.ReasonPhrase ?? "http_error");
        return new RestResponse(text.Length == 0 ? null : JsonNode.Parse(text), newTag, false);
    }

    /// <summary>The handler a remote machine's clients share: no redirects (a sign-in redirect is a refusal), pooled
    /// connections renewed on <see cref="RestHandlers.PooledConnectionLifetime"/>.</summary>
    public static SocketsHttpHandler CreateHandler() => new()
    {
        AutomaticDecompression = DecompressionMethods.All, AllowAutoRedirect = false, PooledConnectionLifetime = RestHandlers.PooledConnectionLifetime,
    };

    private static string? ReasonOf(string body) => body.TrimStart().StartsWith('{') ? NativeHttpClient.ReasonOf(body) : null;

    public void Dispose() => _http.Dispose();
}
