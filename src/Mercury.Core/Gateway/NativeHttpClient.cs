using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace Mercury.Core.Gateway;

/// <summary>An answer from the owner's REST API: the body, or <see cref="NotModified"/> when the ETag still held.</summary>
public sealed record RestResponse(JsonNode? Body, string? ETag, bool NotModified);

/// <summary>
/// REST to the local gateway owner. Every request carries a fresh one-use <c>native-http</c> ticket minted for
/// the profile the route reads (the owner refuses a ticket for another profile with <c>profile_scope_mismatch</c>).
/// </summary>
public sealed class NativeHttpClient : IRestClient
{
    private readonly GatewayEndpoint _endpoint;
    private readonly Func<GatewayEndpoint, string, CancellationToken, Task<string>> _mint;
    private readonly HttpClient _http;

    /// <param name="disposeHandler">False when <paramref name="handler"/> is the machine's shared one (<see cref="RestHandlers"/>):
    /// disposing this client then leaves the handler, and every other client on it, working.</param>
    public NativeHttpClient(GatewayEndpoint endpoint, HttpMessageHandler? handler = null,
        Func<GatewayEndpoint, string, CancellationToken, Task<string>>? mint = null, bool disposeHandler = true)
    {
        endpoint.AssertLocal();
        _endpoint = endpoint;
        _mint = mint ?? LocalTicketMinter.MintAsync;
        // The owner is loopback: a system proxy must never sit in between. Creating an agent seeds skills and can
        // take minutes (the reference client allows 300 s), so the client-wide limit is the longest; reads pass less.
        _http = new HttpClient(handler ?? CreateHandler(), handler is null || disposeHandler)
        {
            BaseAddress = new Uri(endpoint.ApiOrigin.TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromSeconds(300),
        };
    }

    /// <summary>The handler this device's clients share: never through a system proxy (the owner is loopback), pooled
    /// connections renewed on <see cref="RestHandlers.PooledConnectionLifetime"/>. Tickets are minted separately
    /// (<see cref="LocalTicketMinter"/>), so the handler carries no credential.</summary>
    public static SocketsHttpHandler CreateHandler() => new()
    {
        UseProxy = false, AutomaticDecompression = DecompressionMethods.All, PooledConnectionLifetime = RestHandlers.PooledConnectionLifetime,
    };

    /// <summary>The endpoint a ticket for <paramref name="profileHome"/> is minted against: same owner, that profile's home.</summary>
    internal GatewayEndpoint ForProfile(string? profileHome) => profileHome is null || profileHome == _endpoint.ProfileId
        ? _endpoint
        : _endpoint with { ProfileId = profileHome, ControlHome = _endpoint.ControlHome ?? _endpoint.ProfileId };

    /// <summary>GET <paramref name="path"/> (a single-slash-rooted path, query allowed) as the profile at <paramref name="profileHome"/>.</summary>
    public async Task<RestResponse> GetAsync(string path, string? profileHome, string? etag = null, CancellationToken ct = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        return await SendCoreAsync(HttpMethod.Get, path, null, profileHome, etag, timeout.Token).ConfigureAwait(false);
    }

    public async Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, string? profileHome, CancellationToken ct = default) =>
        (await SendCoreAsync(method, path, body, profileHome, null, ct).ConfigureAwait(false)).Body;

    private async Task<RestResponse> SendCoreAsync(HttpMethod method, string path, JsonNode? body, string? profileHome, string? etag, CancellationToken ct)
    {
        // A path like "@host/x" or "//host/x" would retarget the request, ticket and all, at another origin.
        if (!path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal))
            throw new ArgumentException("REST path must start with a single '/'", nameof(path));
        var ticket = await _mint(ForProfile(profileHome), Purpose(method, path), ct).ConfigureAwait(false);
        using var request = new HttpRequestMessage(method, path.TrimStart('/'));
        request.Headers.Add("X-Hermes-Gateway-Ticket", ticket);
        if (etag is not null) request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Parse(etag));
        if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        var newTag = response.Headers.ETag?.ToString();
        if (response.StatusCode == HttpStatusCode.NotModified) return new RestResponse(null, newTag ?? etag, true);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new GatewayRpcException($"{method.Method} {path.Split('?')[0]}", (int)response.StatusCode, ReasonOf(text) ?? response.ReasonPhrase ?? "http_error");
        return new RestResponse(text.Length == 0 ? null : JsonNode.Parse(text), newTag, false);
    }

    /// <summary>The grant a request needs (the reference client's <c>nativeGrantPurpose</c>): creating an agent, and
    /// renaming or deleting the one a path names, are registry operations with tickets of their own; every other
    /// route rides <c>native-http</c>. Ordinary grants are refused those operations (<c>profile_scope_mismatch</c>).</summary>
    internal static string Purpose(HttpMethod method, string path)
    {
        var route = path.Split('?')[0].TrimEnd('/');
        if (method == HttpMethod.Post && route == "/api/profiles") return "native-profile-create";
        if ((method == HttpMethod.Patch || method == HttpMethod.Delete) && route.StartsWith("/api/profiles/", StringComparison.Ordinal))
        {
            var suffix = route["/api/profiles/".Length..];
            // PATCH/DELETE of active|import|sessions are routes of profiles by those names, not collections.
            if (!suffix.Contains('/')) return "native-profile-registry";
        }
        return "native-http";
    }

    internal static string? ReasonOf(string body)
    {
        try
        {
            var node = JsonNode.Parse(body);
            return node?["detail"] switch
            {
                JsonValue v => v.ToString(),
                JsonArray a => string.Join("; ", a.Select(e => e?["msg"]?.ToString() ?? e?.ToJsonString())),
                JsonObject o => o["message"]?.ToString() ?? o.ToJsonString(),
                _ => node?["error"]?.ToString(),
            };
        }
        catch (System.Text.Json.JsonException) { return body.Length > 200 ? body[..200] : body; }
    }

    public void Dispose() => _http.Dispose();
}
