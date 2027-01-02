namespace Mercury.Core.Gateway.Health;

/// <summary>Whether a machine's gateway has a service supervisor (launchd, systemd, a Windows scheduled task) that brings it back
/// after a restart. <see cref="Unknown"/> when the machine's answer couldn't be read: never treated as "yes".</summary>
public enum GatewaySupervision { Unknown, None, Installed }

/// <summary>One messaging platform in <c>/api/status</c> <c>gateway_platforms</c>: its <c>state</c> (connected, connecting, retrying,
/// fatal, disconnected, paused, disabled; <c>gateway/status.py</c> platform states) and the error Hermes recorded for it.</summary>
public sealed record PlatformFact(string Name, string State, string? ErrorCode = null, string? ErrorMessage = null, bool NeedsAttention = false);

/// <summary>The job scheduler as <c>/api/cron/jobs</c> shows it: the stalest enabled profile's <c>scheduler_heartbeat_age_s</c>
/// (<c>hermes_cli/web_server_cron.py</c>) and the shortest repeat interval among that profile's enabled jobs.</summary>
public sealed record SchedulerFact(double HeartbeatAgeSeconds, double ShortestIntervalMinutes, int EnabledJobs);

/// <summary>What Mercury knows about one machine's gateway right now, read from the machine's own routes
/// (<see cref="GatewayFactsReader"/>). The defaults describe a healthy gateway so each rule's test names only what differs.</summary>
public sealed record GatewayFacts
{
    public GatewaySupervision Supervision { get; init; } = GatewaySupervision.Installed;

    /// <summary>The service kind Hermes reports (<c>launchd</c>, <c>systemd</c>, <c>windows</c>, <c>s6</c>), when one is installed.</summary>
    public string? ServiceKind { get; init; }

    /// <summary>An agent turn is running on the gateway now (<c>gateway_busy</c>).</summary>
    public bool Busy { get; init; }

    /// <summary>How many agent turns are running (<c>active_agents</c>).</summary>
    public int ActiveAgents { get; init; }

    /// <summary>The gateway process is alive (<c>gateway_running</c>).</summary>
    public bool Running { get; init; } = true;

    /// <summary>The gateway process's id (<c>gateway_pid</c>); null when the machine didn't say.</summary>
    public int? GatewayPid { get; init; }

    /// <summary>The gateway is the stand-in Hermes's session relay starts (<c>gateway run --sessions-only</c>): no platforms, no scheduler.
    /// Read from the argv in the gateway's <c>gateway.pid</c>; no route reports it.</summary>
    public bool SessionsOnly { get; init; }

    public IReadOnlyList<PlatformFact> Platforms { get; init; } = [];

    /// <summary>Why the gateway last exited (<c>gateway_exit_reason</c>), when it recorded one.</summary>
    public string? ExitReason { get; init; }

    /// <summary>Null when the machine has no enabled scheduled job (or none could be read).</summary>
    public SchedulerFact? Scheduler { get; init; }

    /// <summary>Mercury installed a plugin update on this machine and the gateway hasn't been restarted since.</summary>
    public bool PluginRestartPending { get; init; }

    /// <summary>The machine's own name (<c>/api/system/stats</c> <c>hostname</c>); null when it didn't say.</summary>
    public string? Hostname { get; init; }

    /// <summary>The <c>mercury.machine_name</c> setting of the machine's root config, when set.</summary>
    public string? ConfiguredName { get; init; }

    /// <summary>The machine hosts a collab member but calls itself something the group doesn't use. Not read from the machine:
    /// the health service sets it from the groups.</summary>
    public Groups.NameMismatch? NameMismatch { get; init; }

    /// <summary>The Mercury plugin's serve keeper on this machine (<c>mercury/serve.json</c> and <c>serve-status.json</c>); null when unread.</summary>
    public ServeKeeperFacts? ServeKeeper { get; init; }

    /// <summary>The machine's last backend move (<c>/api/gateway/migrate/backends/status</c>); null when its Hermes has no such route or
    /// it didn't answer.</summary>
    public BackendMove? BackendMove { get; init; }

    /// <summary>The gateway itself serves the keeper's address, so the keeper isn't needed (and a keeper that gave up there says nothing
    /// new). Not read from the machine: the health service sets it (<see cref="Health.BackendMove.KeeperNotNeeded"/>).</summary>
    public bool ServeNotNeeded { get; init; }

    /// <summary>What the machine measured about itself (<c>machine.facts</c>): a container or WSL machine has no service supervisor to
    /// install, which the no-service warning says. Null when its Hermes has no such method or it didn't answer.</summary>
    public MachineFacts? Machine { get; init; }
}
