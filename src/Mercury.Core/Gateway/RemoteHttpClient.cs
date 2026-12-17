using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace Mercury.Core.Gateway;

/// <summary>REST to a gateway's dashboard API, local or remote. <c>profileHome</c> scopes a local request's ticket;
/// a remote has one credential for every profile and takes the profile in the route's own parameters.</summary>
public interface IRestClient : IDisposable
{
    Task<RestResponse> GetAsync(string path, string? profileHome, string? etag = null, CancellationToken ct = default);
}

/// <summary>
/// REST to a remote gateway in token mode: every request carries <c>X-Hermes-Session-Token</c> and the extra headers
/// registered for it. A 401 or 403 is a refused credential (<see cref="GatewayAuthException"/>), never retried.
/// </summary>
public sealed class RemoteHttpClient : IRestClient
{
    private readonly GatewayTarget.Remote _target;
    private readonly HttpClient _http;

    public RemoteHttpClient(GatewayTarget.Remote target, HttpMessageHandler? handler = null)
    {
        _target = target;
        _http = new HttpClient(handler ?? new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All, AllowAutoRedirect = false })
        {
            BaseAddress = new Uri(target.BaseUrl.GetLeftPart(UriPartial.Path).TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromSeconds(30),
        };
    }

    public async Task<RestResponse> GetAsync(string path, string? profileHome, string? etag = null, CancellationToken ct = default)
    {
        // A path like "//host/x" would retarget the request, token and all, at another origin.
        if (!path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal))
            throw new ArgumentException("REST path must start with a single '/'", nameof(path));
        using var request = new HttpRequestMessage(HttpMethod.Get, path.TrimStart('/'));
        request.Headers.Add("X-Hermes-Session-Token", _target.SessionToken);
        foreach (var (name, value) in _target.Headers ?? new Dictionary<string, string>()) request.Headers.TryAddWithoutValidation(name, value);
        if (etag is not null) request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Parse(etag));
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
            throw new GatewayRpcException($"GET {path.Split('?')[0]}", (int)response.StatusCode, ReasonOf(text) ?? response.ReasonPhrase ?? "http_error");
        return new RestResponse(text.Length == 0 ? null : JsonNode.Parse(text), newTag, false);
    }

    private static string? ReasonOf(string body)
    {
        try { return JsonNode.Parse(body)?["detail"]?.ToString() ?? JsonNode.Parse(body)?["error"]?.ToString(); }
        catch (System.Text.Json.JsonException) { return null; }
    }

    public void Dispose() => _http.Dispose();
}
