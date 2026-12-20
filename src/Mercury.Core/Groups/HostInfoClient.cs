using Mercury.Core.Gateway;

namespace Mercury.Core.Groups;

/// <summary>Reads what a machine's gateway reports about its system (<c>GET /api/system/stats</c>: <c>os</c>, <c>arch</c>,
/// <c>platform</c>; Hermes <c>hermes_cli/web_routers/status.py</c>) so the member dialog can suggest tags. A GET only;
/// a gateway without the route, or one that can't be reached, simply gives no suggestions.</summary>
public sealed class HostInfoClient(IRestClient http)
{
    public async Task<HostSystem?> ReadAsync(CancellationToken ct = default)
    {
        try
        {
            var answer = await http.GetAsync("/api/system/stats", null, ct: ct).ConfigureAwait(false);
            return HostSystem.FromStats(answer.Body);
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is GatewayRpcException or GatewayConnectException or HttpRequestException or TaskCanceledException)
        {
            return null;
        }
    }
}
