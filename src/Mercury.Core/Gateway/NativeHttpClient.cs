using System.Net;
using System.Net.Http.Headers;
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
    private readonly Func<GatewayEndpoint, CancellationToken, Task<string>> _mint;
    private readonly HttpClient _http;

    public NativeHttpClient(GatewayEndpoint endpoint, HttpMessageHandler? handler = null,
        Func<GatewayEndpoint, CancellationToken, Task<string>>? mint = null)
    {
        endpoint.AssertLocal();
        _endpoint = endpoint;
        _mint = mint ?? ((e, ct) => LocalTicketMinter.MintAsync(e, "native-http", ct));
        // The owner is loopback: a system proxy must never sit in between.
        _http = new HttpClient(handler ?? new SocketsHttpHandler { UseProxy = false, AutomaticDecompression = DecompressionMethods.All })
        {
            BaseAddress = new Uri(endpoint.ApiOrigin.TrimEnd('/') + "/"),
            Timeout = TimeSpan.FromSeconds(30),
        };
    }

    /// <summary>The endpoint a ticket for <paramref name="profileHome"/> is minted against: same owner, that profile's home.</summary>
    internal GatewayEndpoint ForProfile(string? profileHome) => profileHome is null || profileHome == _endpoint.ProfileId
        ? _endpoint
        : _endpoint with { ProfileId = profileHome, ControlHome = _endpoint.ControlHome ?? _endpoint.ProfileId };

    /// <summary>GET <paramref name="path"/> (a single-slash-rooted path, query allowed) as the profile at <paramref name="profileHome"/>.</summary>
    public async Task<RestResponse> GetAsync(string path, string? profileHome, string? etag = null, CancellationToken ct = default)
    {
        // A path like "@host/x" or "//host/x" would retarget the request, ticket and all, at another origin.
        if (!path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal))
            throw new ArgumentException("REST path must start with a single '/'", nameof(path));
        var ticket = await _mint(ForProfile(profileHome), ct).ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Get, path.TrimStart('/'));
        request.Headers.Add("X-Hermes-Gateway-Ticket", ticket);
        if (etag is not null) request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Parse(etag));
        using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        var newTag = response.Headers.ETag?.ToString();
        if (response.StatusCode == HttpStatusCode.NotModified) return new RestResponse(null, newTag ?? etag, true);
        var text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new GatewayRpcException($"GET {path.Split('?')[0]}", (int)response.StatusCode, ReasonOf(text) ?? response.ReasonPhrase ?? "http_error");
        return new RestResponse(text.Length == 0 ? null : JsonNode.Parse(text), newTag, false);
    }

    private static string? ReasonOf(string body)
    {
        try { return JsonNode.Parse(body)?["detail"]?.ToString(); }
        catch (System.Text.Json.JsonException) { return body.Length > 200 ? body[..200] : body; }
    }

    public void Dispose() => _http.Dispose();
}
