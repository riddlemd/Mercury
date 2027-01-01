using System.Text.Json.Nodes;
using Mercury.Core.Gateway;

namespace Mercury.Core.Peers;

/// <summary>A dashboard refused a reveal for now (Hermes allows 5 per 30 s): wait and ask again.</summary>
public sealed class PeerRateLimitedException(string message) : Exception(message);

/// <summary>
/// The dashboard routes a peer link needs on one machine (<c>docs/peer-links-protocol.md</c> §3). Profile null means the
/// root (<c>default</c>) profile, whose config and <c>.env</c> hold every bot's peer links.
/// </summary>
public interface IPeerMachineApi
{
    /// <summary><c>GET /api/config</c> of the root profile.</summary>
    Task<JsonObject?> ConfigAsync(CancellationToken ct = default);

    /// <summary>Each <c>.env</c> key the dashboard lists and whether it is set. Never a value.</summary>
    Task<IReadOnlyDictionary<string, bool>> KeysSetAsync(string? profile, CancellationToken ct = default);

    /// <summary>One <c>.env</c> value (<c>POST /api/env/reveal</c>); null when the key isn't there. Throws
    /// <see cref="PeerRateLimitedException"/> when the dashboard asks to wait.</summary>
    Task<string?> RevealAsync(string key, string? profile, CancellationToken ct = default);

    Task SetEnvAsync(string key, string value, string? profile, CancellationToken ct = default);

    /// <summary>Removes a key; false when it wasn't there.</summary>
    Task<bool> DeleteEnvAsync(string key, string? profile, CancellationToken ct = default);

    /// <summary><c>PUT /api/config</c> on the root profile: deep-merged over the file.</summary>
    Task MergeConfigAsync(JsonObject config, CancellationToken ct = default);

    Task<string> RawConfigAsync(CancellationToken ct = default);

    Task SetRawConfigAsync(string yaml, CancellationToken ct = default);

    Task RestartGatewayAsync(CancellationToken ct = default);

    /// <summary><c>POST /api/gateway/start?profile=default</c>: starts the full gateway, replacing the sessions-only stand-in the dashboard's
    /// session relay may have started ("Replacing the dashboard's sessions-only gateway with the full gateway"). Unlike a restart it
    /// doesn't interrupt anything the stand-in runs for others.</summary>
    Task StartGatewayAsync(CancellationToken ct = default);
}

/// <summary>Talks to api_servers directly, as <c>hermes peer</c> does. Reads only: there is no way to send a message here.</summary>
public interface IPeerProbe
{
    /// <summary><c>GET &lt;url&gt;/health</c> (no key) answered 200.</summary>
    Task<bool> HealthAsync(string url, CancellationToken ct);

    /// <summary><c>hermes peer</c>'s Bot Chat lookup, <c>GET &lt;url&gt;[/p/&lt;profile&gt;]/api/sessions?title=Bot Chat&amp;include_hidden=1&amp;limit=1</c>
    /// with the key as bearer. Status 0 = no answer.</summary>
    Task<PeerLookup> LookupAsync(string url, string? profile, string key, CancellationToken ct);
}

/// <summary>An api_server's answer: HTTP status (0 = unreachable) and its <c>code</c> when it sent one.</summary>
public sealed record PeerLookup(int Status, string? Code);

/// <summary><see cref="IPeerMachineApi"/> over a machine's dashboard REST client. <paramref name="homeOf"/> gives a local
/// profile's home for its ticket (null on a remote, which takes the profile from the query).</summary>
public sealed class DashboardPeerApi(IRestClient http, Func<string, string?> homeOf) : IPeerMachineApi
{
    private static string P(string? profile) => string.IsNullOrEmpty(profile) ? PeerNames.RootProfile : profile;

    private static string Q(string? profile) => $"?profile={Uri.EscapeDataString(P(profile))}";

    public async Task<JsonObject?> ConfigAsync(CancellationToken ct = default) =>
        (await http.GetAsync("/api/config" + Q(null), homeOf(P(null)), ct: ct).ConfigureAwait(false)).Body as JsonObject;

    public async Task<IReadOnlyDictionary<string, bool>> KeysSetAsync(string? profile, CancellationToken ct = default)
    {
        var body = (await http.GetAsync("/api/env" + Q(profile), homeOf(P(profile)), ct: ct).ConfigureAwait(false)).Body as JsonObject;
        var keys = new Dictionary<string, bool>();
        foreach (var (name, row) in body ?? [])
            if (row is JsonObject o && o["is_set"] is JsonValue v && v.TryGetValue<bool>(out var set)) keys[name] = set;
        return keys;
    }

    public async Task<string?> RevealAsync(string key, string? profile, CancellationToken ct = default)
    {
        try
        {
            var body = await http.SendAsync(HttpMethod.Post, "/api/env/reveal" + Q(profile), new JsonObject { ["key"] = key, ["profile"] = P(profile) },
                homeOf(P(profile)), ct).ConfigureAwait(false);
            return body?["value"] is JsonValue v && v.TryGetValue<string>(out var value) ? value : null;
        }
        catch (GatewayRpcException e) when (e.Code == 404) { return null; }
        catch (GatewayRpcException e) when (e.Code == 429) { throw new PeerRateLimitedException(e.Reason); }
    }

    public Task SetEnvAsync(string key, string value, string? profile, CancellationToken ct = default) =>
        http.SendAsync(HttpMethod.Put, "/api/env" + Q(profile), new JsonObject { ["key"] = key, ["value"] = value, ["profile"] = P(profile) }, homeOf(P(profile)), ct);

    public async Task<bool> DeleteEnvAsync(string key, string? profile, CancellationToken ct = default)
    {
        try
        {
            await http.SendAsync(HttpMethod.Delete, "/api/env" + Q(profile), new JsonObject { ["key"] = key, ["profile"] = P(profile) }, homeOf(P(profile)), ct).ConfigureAwait(false);
            return true;
        }
        catch (GatewayRpcException e) when (e.Code == 404) { return false; }
    }

    public Task MergeConfigAsync(JsonObject config, CancellationToken ct = default) =>
        http.SendAsync(HttpMethod.Put, "/api/config" + Q(null), new JsonObject { ["config"] = config, ["profile"] = P(null) }, homeOf(P(null)), ct);

    public async Task<string> RawConfigAsync(CancellationToken ct = default)
    {
        var body = (await http.GetAsync("/api/config/raw" + Q(null), homeOf(P(null)), ct: ct).ConfigureAwait(false)).Body;
        return body?["yaml"] is JsonValue v && v.TryGetValue<string>(out var yaml) ? yaml : "";
    }

    public Task SetRawConfigAsync(string yaml, CancellationToken ct = default) =>
        http.SendAsync(HttpMethod.Put, "/api/config/raw" + Q(null), new JsonObject { ["yaml_text"] = yaml, ["profile"] = P(null) }, homeOf(P(null)), ct);

    // The profile is explicit: a dashboard whose own profile isn't the default one refuses a bare start with 409 ("The default gateway
    // already serves profile ... as a multiplexer", hermes_cli/web_routers/ops.py start_gateway), and the default gateway is the one Mercury means.
    public Task RestartGatewayAsync(CancellationToken ct = default) =>
        http.SendAsync(HttpMethod.Post, "/api/gateway/restart?profile=default", null, homeOf(P(null)), ct);

    public Task StartGatewayAsync(CancellationToken ct = default) =>
        http.SendAsync(HttpMethod.Post, "/api/gateway/start?profile=default", null, homeOf(P(null)), ct);
}
