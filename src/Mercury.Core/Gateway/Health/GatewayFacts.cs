namespace Mercury.Core.Gateway.Health;

/// <summary>Whether a machine's gateway has a service supervisor (launchd, systemd, a Windows scheduled task) that brings it back
/// after a restart. <see cref="Unknown"/> when the machine's answer couldn't be read: never treated as "yes".</summary>
public enum GatewaySupervision { Unknown, None, Installed }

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
}
