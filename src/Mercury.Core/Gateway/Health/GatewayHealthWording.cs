namespace Mercury.Core.Gateway.Health;

/// <summary>One problem in a warning popover: an optional heading, a sentence or two, and the exact commands that fix it (a machine's run on that machine).</summary>
public sealed record NoticeItem(string? Heading, string Text, IReadOnlyList<string> Commands);

/// <summary>A machine's warning as the header mark and its popover show it.</summary>
/// <param name="CanRestart">The machine has a service supervisor, so Mercury may offer its safe gateway restart.</param>
/// <param name="CanSnooze">The no-service warning is among the problems: it may be hidden for a day.</param>
public sealed record MachineNotice(IssueSeverity Severity, string Title, string Tooltip, IReadOnlyList<NoticeItem> Items, IReadOnlyList<string> Commands,
    string? Raw, bool CanRestart, bool CanSnooze)
{
    public string CopyAll => string.Join("\n", Commands);
}

/// <summary>The words of a machine's gateway warning: plain, one or two sentences per problem, worst first, with the exact commands.</summary>
public static class GatewayHealthWording
{
    private const string Install = "hermes gateway install";
    private const string Start = "hermes gateway start";
    private const string Restart = "hermes gateway restart";

    public static MachineNotice? Notice(string machine, IReadOnlyList<GatewayIssue> issues, bool hasService)
    {
        if (issues.Count == 0) return null;
        // A lone platform failure's title already says what it heads; a heading under it would repeat it. A command an earlier problem
        // already lists (both fixes start with `hermes gateway install`) isn't shown twice.
        var shown = new HashSet<string>();
        var items = issues.Select(i =>
        {
            var item = Item(i, hasService);
            item = item with { Commands = [.. item.Commands.Where(shown.Add)] };
            return issues.Count == 1 && i.Kind == GatewayIssueKind.PlatformFailed ? item with { Heading = null } : item;
        }).ToList();
        var title = Title(machine, issues[0]);
        var tooltip = issues.Count == 1 ? title : $"{title} (and {issues.Count - 1} more)";
        var raws = issues.Select(i => i.Raw).OfType<string>().ToList();
        return new MachineNotice(issues[0].Severity, title, tooltip, items, [.. items.SelectMany(i => i.Commands)],
            raws.Count == 0 ? null : string.Join("\n", raws),
            hasService, issues.Any(i => i.Kind == GatewayIssueKind.NoService));
    }

    private static string Title(string machine, GatewayIssue issue) => issue.Kind switch
    {
        GatewayIssueKind.LimitedMode => $"{machine}'s gateway is running in a limited mode",
        GatewayIssueKind.NotRunning => $"{machine}'s gateway isn't running",
        GatewayIssueKind.SchedulerStopped => $"{machine}'s job scheduler stopped",
        GatewayIssueKind.PlatformFailed => $"{machine}: {TitleName(issue.Subject)} {Happened(issue.State)}",
        GatewayIssueKind.NoService => issue.State switch
        {
            "container" => $"{machine} runs in a container with no service supervisor",
            "wsl" => $"{machine} runs under WSL with no service supervisor",
            _ => $"{machine} won't come back by itself after a restart",
        },
        GatewayIssueKind.NameMismatch => $"{machine}: its name doesn't match the collab group",
        GatewayIssueKind.ServeKeeperGaveUp => $"{machine}: Mercury stopped restarting its connection",
        _ => $"{machine} needs a gateway restart",
    };

    private static NoticeItem Item(GatewayIssue issue, bool hasService)
    {
        IReadOnlyList<string> bring = hasService ? [Start] : [Install, Start];
        return issue.Kind switch
        {
            GatewayIssueKind.LimitedMode => new("Its full gateway isn't running.",
                "A stand-in is serving chats instead, so links to other machines, messaging platforms and scheduled jobs (board checks) are off. Chats from Mercury still work.", bring),
            GatewayIssueKind.NotRunning => new("Its gateway isn't running.",
                "Links to other machines, messaging platforms and scheduled jobs (board checks) are off until it starts.", bring),
            GatewayIssueKind.SchedulerStopped => new("Scheduled jobs have stopped.",
                $"Its job scheduler hasn't run for {issue.Minutes:0} min, so scheduled jobs, including board checks, aren't running.", [Restart]),
            GatewayIssueKind.PlatformFailed => new($"{PlatformName(issue.Subject ?? "")} {Happened(issue.State)}.", Impact(issue.Subject), [Restart]),
            GatewayIssueKind.NoService => issue.State switch
            {
                // Hermes itself says so in a container: run the gateway as the container's main process, with a restart policy.
                "container" => new("It runs in a container, so there is no service to install.",
                    "A container has no service supervisor, so hermes gateway install doesn't work there and Mercury won't restart it for a plugin update. Keep hermes gateway run as the container's main process and give the container a restart policy (docker run --restart unless-stopped) so it comes back by itself.", []),
                "wsl" => new("It runs under WSL, which starts no services by itself.",
                    "WSL has no service supervisor unless systemd is turned on (systemd=true under [boot] in /etc/wsl.conf), and even then a service stops when WSL shuts down. Until its gateway is installed as a service, Mercury won't restart it for a plugin update. Turn systemd on, then install it as a service once.", [Install]),
                _ => new("It isn't set up to come back by itself.",
                    "Its gateway isn't installed as a service. It works now, but the next restart or Hermes update would leave it in a limited mode, so Mercury won't restart it for a plugin update. Install it as a service once.", [Install]),
            },
            GatewayIssueKind.NameMismatch => new("Its agents can't tell they are group members.",
                $"The group calls this machine {issue.Expected}, but it calls itself {issue.Subject}{(issue.State == "setting" ? " (from its setting)" : "")}. Set \"Name in collab groups\" for this machine in Settings › Machines to {issue.Expected}.", []),
            GatewayIssueKind.ServeKeeperGaveUp => new("Mercury stopped restarting its connection.",
                "The Mercury plugin on this machine keeps hermes serve running and gave up after it kept failing. Fix the cause shown under details, then turn \"Keep Mercury's connection running\" off and on for this machine in Settings › Machines to try again.", []),
            _ => new("The Mercury plugin update isn't loaded yet.",
                "A Mercury plugin update is installed, but the running gateway keeps the old version until it restarts.", hasService ? [] : [Install, Start]),
        };
    }

    private static string Impact(string? platform) => platform == "api_server"
        ? "Other machines can't reach it through its API server, so Collab Groups can't link to it."
        : $"Messages from {PlatformName(platform ?? "")} don't reach its agents until it's back.";

    private static string Happened(string? state) => state switch
    {
        "disconnected" => "is disconnected",
        "retrying" => "isn't connected yet",
        "paused" => "is paused",
        _ => "didn't start",
    };

    private static string TitleName(string? platform) => platform == "api_server" ? "the API server" : PlatformName(platform ?? "");

    /// <summary>A platform id in plain words: <c>api_server</c> → "API server".</summary>
    public static string PlatformName(string name) => name switch
    {
        "api_server" => "API server",
        "whatsapp" => "WhatsApp",
        "sms" => "SMS",
        "a2a" => "A2A",
        "" => "A platform",
        _ => char.ToUpperInvariant(name[0]) + name[1..].Replace('_', ' '),
    };
}
