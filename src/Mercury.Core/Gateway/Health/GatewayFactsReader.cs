using System.Text.Json;
using System.Text.Json.Nodes;
using Mercury.Core.Groups;
using Mercury.Core.Groups.Store;

namespace Mercury.Core.Gateway.Health;

/// <summary>
/// Reads <see cref="GatewayFacts"/> from a machine with GETs only:
/// <list type="bullet">
/// <item><c>/api/status</c> (<c>hermes_cli/web_routers/status.py</c>): <c>gateway_running</c>, <c>gateway_pid</c>, <c>gateway_exit_reason</c>, <c>gateway_platforms</c>
/// (state and error per platform), <c>gateway_busy</c>, <c>active_agents</c>.</item>
/// <item><c>/api/gateway/migrate/plan</c> (<c>hermes_cli/gateway_migrate.py</c> <c>_installed_services</c>): the default profile's installed
/// launchd plist, systemd unit or Windows task. No route reports the running gateway's own supervisor (<c>identify</c> is on its local control
/// socket only), so "a service is installed" stands for it: <c>hermes gateway restart</c> goes through an installed service.</item>
/// <item><c>gateway.pid</c> in the machine's Hermes home, through the file API: its <c>argv</c> carries <c>--sessions-only</c> for the stand-in
/// the dashboard's session relay starts (<c>gateway/run_sessions_only.py</c> <c>running_gateway_is_sessions_only</c>); no route reports it.</item>
/// <item><c>/api/cron/jobs</c> (all profiles): each job's <c>scheduler_heartbeat_age_s</c> (<c>hermes_cli/web_server_cron.py</c>).</item>
/// <item><c>mercury/serve.json</c> and <c>mercury/serve-status.json</c>: the Mercury plugin's serve keeper (docs/serve-keeper.md).</item>
/// <item><c>/api/gateway/migrate/backends/status</c>: whether <c>hermes gateway migrate --backends</c> moved the old serve's address to the
/// gateway's Webapp listener (<see cref="BackendMove"/>). A Hermes without the route (404) isn't asked again by this reader.</item>
/// <item>The <c>machine.facts</c> socket method, when a connection is given: whether the machine is a container or WSL. Hardware doesn't
/// change under a connection, so it is asked once per reader; a Hermes without the method (-32601) isn't asked again.</item>
/// </list>
/// Each part beyond the status fails on its own: the facts it feeds are then unknown, never invented.
/// </summary>
public sealed class GatewayFactsReader(IRestClient rest, Func<string?> homeOf, IMachineFiles? files = null, Func<IGatewayRpc?>? rpc = null)
{
    private MachineFacts? _machine;
    private bool _noMachineFacts;
    private bool _noBackendMove;

    public async Task<GatewayFacts> ReadAsync(CancellationToken ct = default)
    {
        var status = (await rest.GetAsync("/api/status", homeOf(), ct: ct).ConfigureAwait(false)).Body;
        var plan = await QuietAsync(async () => (await rest.GetAsync("/api/gateway/migrate/plan", homeOf(), ct: ct).ConfigureAwait(false)).Body, ct).ConfigureAwait(false);
        var jobs = await QuietAsync(async () => (await rest.GetAsync("/api/cron/jobs", homeOf(), ct: ct).ConfigureAwait(false)).Body, ct).ConfigureAwait(false);
        var pid = files is null ? null : await QuietAsync(async () => await files.ReadTextAsync(StorePaths.Join(await files.HomeAsync(ct).ConfigureAwait(false), "gateway.pid"), ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        // The name the collab plugin matches against its groups: the hostname and the root config's setting.
        var stats = await QuietAsync(async () => (await rest.GetAsync("/api/system/stats", homeOf(), ct: ct).ConfigureAwait(false)).Body, ct).ConfigureAwait(false);
        var config = await QuietAsync(async () => (await rest.GetAsync("/api/config?profile=default", homeOf(), ct: ct).ConfigureAwait(false)).Body, ct).ConfigureAwait(false);
        var keeper = files is null ? null : await QuietAsync<ServeKeeperFacts>(async () => await ServeKeeperFiles.ReadAsync(files, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        return Parse(status, plan, jobs, pid, stats, config) with
        {
            ServeKeeper = keeper, BackendMove = await BackendMoveAsync(ct).ConfigureAwait(false), Machine = await MachineAsync(ct).ConfigureAwait(false),
        };
    }

    private async Task<BackendMove?> BackendMoveAsync(CancellationToken ct)
    {
        if (_noBackendMove) return null;
        try { return BackendMove.Parse((await rest.GetAsync(BackendMove.StatusRoute, homeOf(), ct: ct).ConfigureAwait(false)).Body); }
        catch (GatewayRpcException e) when (e.Code == 404)
        {
            // Older than the route (Hermes before the backend move): there is nothing to detect, now or on later passes.
            _noBackendMove = true;
            return null;
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { return null; }
    }

    private async Task<MachineFacts?> MachineAsync(CancellationToken ct)
    {
        if (_machine is not null || _noMachineFacts || rpc?.Invoke() is not { } channel) return _machine;
        var (facts, unsupported) = await MachineFacts.AskAsync(channel, ct).ConfigureAwait(false);
        (_machine, _noMachineFacts) = (facts, unsupported);
        return facts;
    }

    // An older Hermes has no such route, or a file is missing: that fact stays unknown (a restart then asks instead of going ahead).
    private static async Task<T?> QuietAsync<T>(Func<Task<T?>> read, CancellationToken ct)
    {
        try { return await read().ConfigureAwait(false); }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { return default; }
    }

    public static GatewayFacts Parse(JsonNode? status, JsonNode? plan, JsonNode? jobs = null, string? pidFile = null, JsonNode? stats = null, JsonNode? config = null)
    {
        var (supervision, kind) = SupervisionOf(plan);
        var running = Bool(status?["gateway_running"]);
        return new GatewayFacts
        {
            Supervision = supervision,
            ServiceKind = kind,
            Busy = Bool(status?["gateway_busy"]),
            ActiveAgents = status?["active_agents"] is JsonValue a && a.TryGetValue<int>(out var agents) ? agents : 0,
            Running = running,
            GatewayPid = status?["gateway_pid"] is JsonValue pid && pid.TryGetValue<int>(out var id) ? id : null,
            // A stopped gateway's old pid record says nothing about what runs now.
            SessionsOnly = running && SessionsOnlyIn(pidFile),
            Platforms = PlatformsOf(status),
            ExitReason = Text(status?["gateway_exit_reason"]),
            Scheduler = Scheduler(jobs),
            Hostname = HostSystem.FromStats(stats).Hostname,
            ConfiguredName = CollabMachineName.Configured(config),
        };
    }

    private static bool Bool(JsonNode? node) => node is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;

    private static (GatewaySupervision, string?) SupervisionOf(JsonNode? plan)
    {
        if (plan?["profiles"] is not JsonArray profiles) return (GatewaySupervision.Unknown, null);
        var host = profiles.OfType<JsonObject>().FirstOrDefault(p => p["profile"]?.ToString() == "default");
        if (host is null) return (GatewaySupervision.Unknown, null);
        var kind = (host["services"] as JsonArray)?.OfType<JsonObject>().Select(s => s["kind"]?.ToString()).FirstOrDefault(k => !string.IsNullOrEmpty(k));
        return kind is null ? (GatewaySupervision.None, null) : (GatewaySupervision.Installed, kind);
    }

    private static IReadOnlyList<PlatformFact> PlatformsOf(JsonNode? status) =>
    [
        .. (status?["gateway_platforms"] as JsonObject ?? []).Where(p => p.Value is JsonObject)
            .Select(p => new PlatformFact(p.Key, Text(p.Value!["state"]) ?? "", Text(p.Value["error_code"]), Text(p.Value["error_message"]), Bool(p.Value["needs_attention"])))
            .OrderBy(p => p.Name, StringComparer.Ordinal),
    ];

    private static bool SessionsOnlyIn(string? pidFile)
    {
        if (string.IsNullOrWhiteSpace(pidFile)) return false;
        try { return JsonNode.Parse(pidFile)?["argv"] is JsonArray argv && argv.Any(a => a?.ToString() == "--sessions-only"); }
        catch (JsonException) { return false; }
    }

    /// <summary>A job that repeats on a cron expression has no interval Mercury can read; an hour keeps the stall threshold at three.</summary>
    private const double CronIntervalMinutes = 60;

    /// <summary>The stalest profile with enabled, repeating jobs: its heartbeat age, its shortest interval, how many jobs it has.</summary>
    public static SchedulerFact? Scheduler(JsonNode? jobs)
    {
        if (jobs is not JsonArray list) return null;
        var rows = new List<(string Profile, double Age, double Interval)>();
        foreach (var job in list.OfType<JsonObject>())
        {
            if (!Bool(job["enabled"]) || Text(job["state"]) == "paused") continue;
            if (job["scheduler_heartbeat_age_s"] is not JsonValue age || !age.TryGetValue<double>(out var seconds)) continue;
            var interval = IntervalOf(job["schedule"]);
            if (interval is null) continue;
            rows.Add((Text(job["profile"]) ?? "", seconds, interval.Value));
        }
        return rows.GroupBy(r => r.Profile)
            .Select(g => new SchedulerFact(g.Min(r => r.Age), g.Min(r => r.Interval), g.Count()))
            .OrderByDescending(s => s.HeartbeatAgeSeconds - GatewayHealthRules.StallSeconds(s.ShortestIntervalMinutes))
            .FirstOrDefault();
    }

    private static double? IntervalOf(JsonNode? schedule) => Text(schedule?["kind"]) switch
    {
        "interval" => schedule?["minutes"] is JsonValue m && m.TryGetValue<double>(out var minutes) && minutes > 0 ? minutes : null,
        "cron" => CronIntervalMinutes,
        _ => null, // a one-time run never repeats, so its profile's ticker says nothing about being stopped
    };
}
