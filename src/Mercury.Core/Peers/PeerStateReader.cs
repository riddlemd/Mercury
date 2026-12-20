using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace Mercury.Core.Peers;

/// <summary>Reads what Mercury needs about one machine's peer links: entries, key presence, its api_server's address.</summary>
public static class PeerStateReader
{
    internal static readonly TimeSpan RateLimitWait = TimeSpan.FromSeconds(7);
    internal const int RateLimitTries = 6;

    /// <summary>
    /// <paramref name="fallbackHost"/> is the address to use when the api_server listens on every interface or nothing says:
    /// the host of Mercury's own connection URL for a remote, this Mac's tailnet address for This device. Only the listener's
    /// own host and port are ever revealed (non-secret); keys are known by presence only.
    /// </summary>
    public static async Task<MachinePeerState> ReadAsync(PeerMachine machine, IPeerMachineApi? api, bool online, string? fallbackHost, IPeerProbe probe,
        Func<TimeSpan, CancellationToken, Task>? delay = null, CancellationToken ct = default)
    {
        if (!online || api is null) return MachinePeerState.Offline(machine.HostId);
        try
        {
            var config = await api.ConfigAsync(ct).ConfigureAwait(false);
            var keys = await api.KeysSetAsync(null, ct).ConfigureAwait(false);
            var set = keys.Where(k => k.Value).Select(k => k.Key).ToHashSet();
            var profileKeys = new Dictionary<string, bool>();
            foreach (var profile in machine.Profiles.Where(p => !PeerNames.IsRootProfile(p)).Distinct(StringComparer.OrdinalIgnoreCase))
                profileKeys[profile] = (await api.KeysSetAsync(profile, ct).ConfigureAwait(false)).TryGetValue(PeerNames.ServerKey, out var has) && has;

            var hostValue = set.Contains(PeerNames.ServerHost) ? await RevealAsync(api, PeerNames.ServerHost, null, delay, machine.Label, ct).ConfigureAwait(false) : null;
            var portValue = set.Contains(PeerNames.ServerPort) ? await RevealAsync(api, PeerNames.ServerPort, null, delay, machine.Label, ct).ConfigureAwait(false) : null;
            var bind = PeerNames.ClassifyBind(hostValue);
            var port = int.TryParse(portValue?.Trim(), out var p) && p is > 0 and < 65536 ? p : ConfigPort(config) ?? PeerNames.DefaultPort;
            var host = bind == ApiBind.Specific ? hostValue!.Trim() : fallbackHost;
            var address = string.IsNullOrWhiteSpace(host) ? null : PeerNames.ApiUrl(host, port);
            bool? reachable = address is null ? null : await probe.HealthAsync(address, ct).ConfigureAwait(false);
            return new MachinePeerState(machine.HostId, true, Peers(config), set, profileKeys, address, bind, reachable);
        }
        catch (Exception e) when (IsTransient(e))
        {
            return MachinePeerState.Offline(machine.HostId, $"couldn't read its settings ({e.Message})");
        }
    }

    /// <summary>The failures a dashboard call can end in (a refusal, a drop, a timeout, a rate limit that didn't clear).</summary>
    internal static bool IsTransient(Exception e) => e is Gateway.GatewayRpcException or Gateway.GatewayAuthException or Gateway.GatewayDisconnectedException
        or Gateway.GatewayConnectException or HttpRequestException or TimeoutException or TaskCanceledException or PeerRateLimitedException
        or System.Text.Json.JsonException;

    /// <summary>A reveal, waiting <see cref="RateLimitWait"/> between tries while the dashboard rate-limits; the last refusal is thrown.</summary>
    internal static async Task<string?> RevealAsync(IPeerMachineApi api, string key, string? profile, Func<TimeSpan, CancellationToken, Task>? delay, string machine, CancellationToken ct)
    {
        delay ??= Task.Delay;
        for (var attempt = 1; ; attempt++)
        {
            try { return await api.RevealAsync(key, profile, ct).ConfigureAwait(false); }
            catch (PeerRateLimitedException) when (attempt < RateLimitTries) { await delay(RateLimitWait, ct).ConfigureAwait(false); }
            catch (PeerRateLimitedException) { throw new PeerRateLimitedException($"{machine} is limiting key reads; try again in a minute"); }
        }
    }

    private static Dictionary<string, PeerEntry> Peers(JsonObject? config)
    {
        var peers = new Dictionary<string, PeerEntry>();
        if (config?["bot_peers"] is not JsonObject section) return peers;
        foreach (var (name, entry) in section)
            if (entry?["url"] is JsonValue v && v.TryGetValue<string>(out var url))
                peers[name] = new PeerEntry(url, entry["note"] is JsonValue n && n.TryGetValue<string>(out var note) ? note : null);
        return peers;
    }

    private static int? ConfigPort(JsonObject? config)
    {
        var api = config?["platforms"]?["api_server"];
        foreach (var node in new[] { api?["extra"]?["port"], api?["port"] })
        {
            if (node is not JsonValue v) continue;
            if (v.TryGetValue<int>(out var n) && n is > 0 and < 65536) return n;
            if (v.TryGetValue<string>(out var s) && int.TryParse(s, out n) && n is > 0 and < 65536) return n;
        }
        return null;
    }
}

/// <summary>
/// <see cref="IPeerProbe"/> over HTTP: no proxy, no redirects (a bearer must never follow one to another origin), short limits.
/// The key rides only the lookup's Authorization header and is never logged.
/// </summary>
public sealed class HttpPeerProbe : IPeerProbe, IDisposable
{
    private readonly HttpClient _http;

    public HttpPeerProbe(HttpMessageHandler? handler = null)
    {
        _http = new HttpClient(handler ?? new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(8) };
    }

    public async Task<bool> HealthAsync(string url, CancellationToken ct)
    {
        try
        {
            using var response = await _http.GetAsync(url.TrimEnd('/') + "/health", ct).ConfigureAwait(false);
            return response.StatusCode == HttpStatusCode.OK;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidOperationException or UriFormatException) { return false; }
    }

    public async Task<PeerLookup> LookupAsync(string url, string? profile, string key, CancellationToken ct)
    {
        var path = (profile is null ? "" : $"/p/{Uri.EscapeDataString(profile)}") + "/api/sessions?limit=1&title=Bot%20Chat&include_hidden=1";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url.TrimEnd('/') + path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            request.Headers.UserAgent.ParseAdd("hermes-peer-dm");
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            string? code = null;
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                try { code = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false))?["code"]?.GetValue<string>(); }
                catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException) { }
            }
            return new PeerLookup((int)response.StatusCode, code);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or InvalidOperationException or UriFormatException) { return new PeerLookup(0, null); }
    }

    public void Dispose() => _http.Dispose();
}
