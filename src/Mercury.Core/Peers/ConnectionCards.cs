using Mercury.Core.Gateway.Health;

namespace Mercury.Core.Peers;

public enum CardTone { Ok, Warn, Bad, Muted }

/// <summary>How one direction reads in a row: working, a link this row can fix, or blocked by something else.</summary>
public enum MarkKind { Works, Fixable, Waiting }

/// <summary>The button a line offers; the page maps each to an existing action.</summary>
public enum FixKind { None, SetUp, RestartGateway, ShowFix, AddLink }

/// <summary>What the gateway health check knows about one machine (a machine without an entry reads as healthy).</summary>
public sealed record MachineHealth(IReadOnlyList<GatewayIssue> Issues, bool CanRestart);

/// <summary>The "can the others reach this machine" line of a card.</summary>
public sealed record CardSelf(bool Ok, string Text, FixKind Fix);

/// <summary>One other machine as a card lists it: whether this machine sends to it, whether it sends here, and why not.</summary>
public sealed record CardRow(string HostId, string Label, MarkKind Sends, MarkKind Receives, string? Reason, FixKind Fix, string? FixLabel, bool CanTest, bool CanUnlink);

public sealed record ConnectionCard(string HostId, string Label, CardTone Tone, string Pill, string Summary, CardSelf Self, IReadOnlyList<CardRow> Rows, bool OpenByDefault)
{
    /// <summary>The person's own choice wins; without one, a card with a problem is open and a healthy one folded.</summary>
    public bool IsOpen(bool? choice) => choice ?? OpenByDefault;
}

/// <summary>
/// The per-machine view of the group's links: one card per machine with its own reachability line and one row per other machine,
/// worked out from the pair/direction plan and what was read from each machine. Pure; the page only draws it.
/// </summary>
public static class ConnectionCards
{
    private static readonly MachineHealth Healthy = new([], false);

    /// <summary>The key a card's open/closed choice is saved under.</summary>
    public static string ChoiceKey(string groupKey, string hostId) => $"{groupKey}/{hostId}";

    public static IReadOnlyList<ConnectionCard> Build(PeerPlan plan, IReadOnlyDictionary<string, MachinePeerState> states,
        IReadOnlyDictionary<string, MachineHealth>? health = null) =>
        [.. plan.Machines.Select(self => new Builder(plan, states, health).Card(self))];

    /// <summary>One direction as a row sees it. <paramref name="Blame"/> is the machine the wait is on (none: this row's own link to fix);
    /// <paramref name="Rank"/> orders what two directions say about the same machine (lower is the more basic cause).</summary>
    private sealed record Dir(MarkKind Mark, string? Text, string? Blame, int Rank, bool Server, LinkStatus? Own);

    private sealed class Builder(PeerPlan plan, IReadOnlyDictionary<string, MachinePeerState> states, IReadOnlyDictionary<string, MachineHealth>? health)
    {
        private MachinePeerState StateOf(PeerMachine m) => states.TryGetValue(m.HostId, out var s) ? s : MachinePeerState.Offline(m.HostId);

        private MachineHealth HealthOf(PeerMachine m) => health is not null && health.TryGetValue(m.HostId, out var h) ? h : Healthy;

        // A gateway that is stopped or only the stand-in sends nothing, whatever its config says.
        private string? SendBlock(PeerMachine m)
        {
            var issues = HealthOf(m).Issues;
            if (issues.Any(i => i.Kind == GatewayIssueKind.NotRunning)) return $"{m.Label}'s gateway isn't running";
            return issues.Any(i => i.Kind == GatewayIssueKind.LimitedMode) ? $"{m.Label} is in limited mode" : null;
        }

        private bool ApiServerFailed(PeerMachine m) => HealthOf(m).Issues.Any(i => i.Kind == GatewayIssueKind.PlatformFailed && i.Subject == "api_server");

        private bool ServerDown(PeerMachine m) => SendBlock(m) is not null || ApiServerFailed(m);

        public ConnectionCard Card(PeerMachine self)
        {
            var rows = plan.Machines.Where(o => o.HostId != self.HostId).Select(o => Row(self, o)).ToList();
            var (tone, pill, line) = Self(self);
            if (tone == CardTone.Ok && rows.Any(r => r.Sends == MarkKind.Fixable || r.Receives == MarkKind.Fixable)) (tone, pill) = (CardTone.Warn, "Needs links");
            var summary = rows.Count == 0 ? "" : $"{rows.Count(r => r.Sends == MarkKind.Works)} of {rows.Count} send · {rows.Count(r => r.Receives == MarkKind.Works)} of {rows.Count} receive";
            return new ConnectionCard(self.HostId, self.Label, tone, pill, summary, line, rows, tone != CardTone.Ok);
        }

        private (CardTone, string, CardSelf) Self(PeerMachine m)
        {
            var state = StateOf(m);
            var issues = HealthOf(m).Issues;
            var canRestart = HealthOf(m).CanRestart;
            if (!state.Online) return (CardTone.Muted, "Offline", new(false, state.Problem ?? "Mercury isn't connected to it", FixKind.None));
            if (issues.Any(i => i.Kind == GatewayIssueKind.NotRunning))
                return (CardTone.Bad, "Gateway not running", new(false, $"{m.Label}'s gateway isn't running, so no other machine can reach it.", FixKind.ShowFix));
            if (issues.Any(i => i.Kind == GatewayIssueKind.LimitedMode))
                return (CardTone.Bad, "Limited mode", new(false, "Only serve's stand-in is running, so there's no API server.", FixKind.ShowFix));
            if (issues.FirstOrDefault(i => i.Kind == GatewayIssueKind.PlatformFailed && i.Subject == "api_server") is { } failed)
                return (CardTone.Bad, "API server down", new(false, "API server isn't running" + (failed.Raw is { } raw ? $": {raw}" : ""), canRestart ? FixKind.RestartGateway : FixKind.ShowFix));
            var problems = PeerPlanner.TargetProblems(m, state).ToList();
            if (problems.Count == 0) return (CardTone.Ok, "Ready", new(true, "API server answers · key set · agents have keys", FixKind.None));
            var text = problems[0] + (problems.Count > 1 ? $" (+{problems.Count - 1} more)" : "");
            // A set-up API server that stays silent is for the gateway to restart; every other problem is a step of the plan on this machine as the target.
            var silent = state.Has(PeerNames.ServerKey) && state.Bind is not (ApiBind.Unset or ApiBind.Loopback) && state.Reachable == false;
            var fix = silent ? (canRestart ? FixKind.RestartGateway : FixKind.None) : plan.Steps.Any(s => s.HostId == m.HostId && s.Kind is not (PeerStepKind.AddPeer or PeerStepKind.StorePeerKey)) ? FixKind.SetUp : FixKind.None;
            return (CardTone.Bad, "Others can't reach it", new(false, text, fix));
        }

        private CardRow Row(PeerMachine self, PeerMachine other)
        {
            var (sends, receives) = (Direction(self, other), Direction(other, self));
            var link = plan.Link(self.HostId, other.HostId);
            var own = new[] { sends, receives }.Select(d => d.Own).OfType<LinkStatus>().ToList();
            var fixable = own.Count > 0;
            var fixLabel = !fixable ? null : own.Contains(LinkStatus.Missing) ? "Add link" : "Fix link";
            return new CardRow(other.HostId, other.Label, sends.Mark, receives.Mark, Reason(sends, receives), fixable ? FixKind.AddLink : FixKind.None, fixLabel,
                link is { } l && l.Status != LinkStatus.Offline, link is { HasEntry: true } e && e.Status != LinkStatus.Offline);
        }

        private Dir Direction(PeerMachine from, PeerMachine to)
        {
            if (plan.Link(from.HostId, to.HostId) is not { } link) return new(MarkKind.Waiting, null, null, 0, false, null);
            if (link.Status == LinkStatus.Offline)
            {
                var down = StateOf(from).Online ? to : from;
                return new(MarkKind.Waiting, $"waits for {down.Label}", down.HostId, 2, false, null);
            }
            if (SendBlock(from) is { } blocked) return new(MarkKind.Waiting, blocked, from.HostId, 0, false, null);
            if (ServerDown(to) || link.Status == LinkStatus.NotReady) return new(MarkKind.Waiting, $"waits for {to.Label}'s API server", to.HostId, 1, true, null);
            if (link.Status == LinkStatus.Linked) return new(MarkKind.Works, null, null, 0, false, null);
            // The sender's own entry or key is wrong: a fix button only when the plan has a step for this pair.
            var step = plan.Steps.Any(s => s.HostId == from.HostId && s.PeerHostId == to.HostId);
            return new(step ? MarkKind.Fixable : MarkKind.Waiting, link.Reasons.FirstOrDefault(), null, 3, false, step ? link.Status : null);
        }

        // Both directions often wait on the same machine: say it once, with the more basic cause.
        private static string? Reason(Dir sends, Dir receives)
        {
            var all = new[] { sends, receives }.Where(d => d.Text is not null).ToList();
            var parts = all.Where(d => d.Blame is null).Select(d => d.Text!).ToList();
            var blamed = all.Where(d => d.Blame is not null).GroupBy(d => d.Blame).Select(g => g.OrderBy(d => d.Rank).First()).ToList();
            if (blamed.Count == 2 && blamed.All(d => d.Server)) parts.Add("waits for both API servers");
            else parts.AddRange(blamed.Select(d => d.Text!));
            return parts.Count == 0 ? null : string.Join(" · ", parts);
        }
    }
}
