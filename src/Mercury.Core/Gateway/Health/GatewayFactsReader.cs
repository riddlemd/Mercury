using System.Text.Json.Nodes;

namespace Mercury.Core.Gateway.Health;

/// <summary>
/// Reads <see cref="GatewayFacts"/> from a machine with GETs only. Busy state comes from <c>/api/status</c>
/// (<c>hermes_cli/web_routers/status.py</c>: <c>gateway_busy</c>, <c>active_agents</c>). The service supervisor comes from
/// <c>/api/gateway/migrate/plan</c> (<c>hermes_cli/gateway_migrate.py</c> <c>_installed_services</c>): the default profile's installed
/// launchd plist, systemd unit or Windows task. No route reports the running gateway's own supervisor (<c>identify</c> is on its
/// local control socket only), so "a service is installed" stands for it: <c>hermes gateway restart</c> goes through an installed service.
/// </summary>
public sealed class GatewayFactsReader(IRestClient rest, Func<string?> homeOf)
{
    public async Task<GatewayFacts> ReadAsync(CancellationToken ct = default)
    {
        var status = (await rest.GetAsync("/api/status", homeOf(), ct: ct).ConfigureAwait(false)).Body;
        JsonNode? plan = null;
        try { plan = (await rest.GetAsync("/api/gateway/migrate/plan", homeOf(), ct: ct).ConfigureAwait(false)).Body; }
        // An older Hermes has no such route; "unknown" then means Mercury asks instead of restarting.
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { }
        return Parse(status, plan);
    }

    public static GatewayFacts Parse(JsonNode? status, JsonNode? plan)
    {
        var (supervision, kind) = SupervisionOf(plan);
        return new GatewayFacts
        {
            Supervision = supervision,
            ServiceKind = kind,
            Busy = status?["gateway_busy"] is JsonValue b && b.TryGetValue<bool>(out var busy) && busy,
            ActiveAgents = status?["active_agents"] is JsonValue a && a.TryGetValue<int>(out var agents) ? agents : 0,
        };
    }

    private static (GatewaySupervision, string?) SupervisionOf(JsonNode? plan)
    {
        if (plan?["profiles"] is not JsonArray profiles) return (GatewaySupervision.Unknown, null);
        var host = profiles.OfType<JsonObject>().FirstOrDefault(p => p["profile"]?.ToString() == "default");
        if (host is null) return (GatewaySupervision.Unknown, null);
        var kind = (host["services"] as JsonArray)?.OfType<JsonObject>().Select(s => s["kind"]?.ToString()).FirstOrDefault(k => !string.IsNullOrEmpty(k));
        return kind is null ? (GatewaySupervision.None, null) : (GatewaySupervision.Installed, kind);
    }
}
