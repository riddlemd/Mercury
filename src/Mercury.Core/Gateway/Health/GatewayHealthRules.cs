namespace Mercury.Core.Gateway.Health;

public enum GatewayIssueKind { NotRunning, LimitedMode, SchedulerStopped, PlatformFailed, NoService, PluginRestartPending, NameMismatch, ServeKeeperGaveUp }

/// <summary>Red: broken now. Amber: a risk, or one part failed.</summary>
public enum IssueSeverity { Amber, Red }

/// <summary>One thing wrong with a machine's gateway. <see cref="Subject"/> is the platform name for a platform; <see cref="Raw"/> is
/// Hermes's own text, shown only under details; <see cref="Minutes"/> is how long the job scheduler has been quiet, and <see cref="State"/> the platform's state.</summary>
public sealed record GatewayIssue(GatewayIssueKind Kind, IssueSeverity Severity, string? Subject = null, string? Raw = null, double? Minutes = null, string? State = null, string? Expected = null);

/// <summary>
/// What is wrong with a machine's gateway, from <see cref="GatewayFacts"/>. Red means broken now (the gateway is the limited stand-in or
/// isn't running, the job scheduler stopped, every platform failed); amber means a risk or one part failed (a platform, no service supervisor,
/// a plugin update waiting for a restart). A stand-in or stopped gateway explains its own missing platforms and scheduler, so those are not
/// listed again beside it.
/// </summary>
public static class GatewayHealthRules
{
    /// <summary>The scheduler's heartbeat must be older than this to count as stopped: three of the shortest job's intervals, and at least
    /// five minutes (a ticker beats about once a minute, and a slow tick must not warn).</summary>
    public static double StallSeconds(double shortestIntervalMinutes) => Math.Max(300, 3 * shortestIntervalMinutes * 60);

    private static readonly HashSet<string> Healthy = ["connected", "running", "ok"];

    public static IReadOnlyList<GatewayIssue> Evaluate(GatewayFacts facts)
    {
        var issues = new List<GatewayIssue>();
        var configured = facts.Platforms.Count > 0 || facts.Scheduler is { EnabledJobs: > 0 };
        var down = !facts.Running && configured;
        var limited = facts.Running && facts.SessionsOnly;
        if (down) issues.Add(new(GatewayIssueKind.NotRunning, IssueSeverity.Red, Raw: facts.ExitReason is { } why ? $"Exit reason: {why}" : null));
        if (limited) issues.Add(new(GatewayIssueKind.LimitedMode, IssueSeverity.Red));
        if (!down && !limited)
        {
            // Only reached with a failed platform to colour: when none is up the whole messaging side is down.
            var noneUp = !facts.Platforms.Any(IsUp);
            foreach (var p in facts.Platforms.Where(IsFailed).OrderBy(p => p.Name, StringComparer.Ordinal))
                issues.Add(new(GatewayIssueKind.PlatformFailed, noneUp ? IssueSeverity.Red : IssueSeverity.Amber, p.Name, Describe(p), State: p.State));
            if (facts.Scheduler is { EnabledJobs: > 0 } s && s.HeartbeatAgeSeconds > StallSeconds(s.ShortestIntervalMinutes))
                issues.Add(new(GatewayIssueKind.SchedulerStopped, IssueSeverity.Red, Raw: $"Job scheduler heartbeat is {s.HeartbeatAgeSeconds:0} s old", Minutes: Math.Floor(s.HeartbeatAgeSeconds / 60)));
        }
        // A container or WSL machine has no service manager Hermes can install into (hermes gateway install refuses in a container, and
        // WSL has none unless systemd is turned on): the warning stays, but says why, with State naming the environment.
        if ((facts.Running || down) && facts.Supervision == GatewaySupervision.None)
            issues.Add(new(GatewayIssueKind.NoService, IssueSeverity.Amber, State: facts.Machine switch { { Container: true } => "container", { Wsl: true } => "wsl", _ => null }));
        if (facts.PluginRestartPending) issues.Add(new(GatewayIssueKind.PluginRestartPending, IssueSeverity.Amber));
        if (facts.NameMismatch is { } mismatch)
            issues.Add(new(GatewayIssueKind.NameMismatch, IssueSeverity.Amber, mismatch.Name, State: mismatch.Source, Expected: string.Join(", ", mismatch.Members)));
        // Amber: serve may still be up right now; what stopped is the plugin bringing it back.
        if (facts.ServeKeeper is { GaveUp: true } keeper && !facts.ServeNotNeeded) issues.Add(new(GatewayIssueKind.ServeKeeperGaveUp, IssueSeverity.Amber, Raw: keeper.Status?.LastError));
        return [.. issues.OrderByDescending(i => i.Severity)];
    }

    /// <summary>The platform is serving.</summary>
    public static bool IsUp(PlatformFact p) => Healthy.Contains(p.State);

    // A platform Hermes parked or lost; "retrying" is the gateway's own recovery, so it counts only once it carries an error.
    public static bool IsFailed(PlatformFact p) => p.State switch
    {
        "fatal" or "disconnected" or "paused" => true,
        "retrying" => p.NeedsAttention || p.ErrorMessage is not null,
        _ => false,
    };

    private static string Describe(PlatformFact p) =>
        $"{p.Name} ({p.State})" + (p.ErrorCode is null && p.ErrorMessage is null ? "" : ": " + string.Join(" — ", new[] { p.ErrorCode, p.ErrorMessage }.OfType<string>()));
}
