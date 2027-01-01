namespace Mercury.Core.Peers;

/// <summary>One direction of a link: can bots on <see cref="From"/> reach bots on <see cref="To"/> (host ids)?</summary>
public enum LinkStatus { Linked, Missing, WrongUrl, KeyMissing, KeyRefused, NotReady, Offline }

/// <summary>A direction between two machines, its status and every reason it isn't linked (the first is the headline).
/// <paramref name="HasEntry"/>: the sender has a <c>bot_peers</c> entry for the target (Unlink applies).</summary>
public sealed record PeerLink(string From, string To, LinkStatus Status, IReadOnlyList<string> Reasons, bool HasEntry)
{
    public string Label => Status switch
    {
        LinkStatus.Linked => "Linked",
        LinkStatus.Missing => "Not linked",
        LinkStatus.WrongUrl => "Wrong address",
        LinkStatus.KeyMissing => "Key missing",
        LinkStatus.KeyRefused => "Key refused",
        LinkStatus.NotReady => "Not ready",
        _ => "Offline",
    };
}

public enum PeerStepKind
{
    /// <summary>Target: write a new <c>API_SERVER_KEY</c> to its root <c>.env</c> (needs a restart).</summary>
    CreateServerKey,

    /// <summary>Target: <c>API_SERVER_HOST=0.0.0.0</c> in its root <c>.env</c> (needs a restart).</summary>
    OpenServer,

    /// <summary>Target: copy its root key into a member profile's <c>.env</c> (read per request: no restart).</summary>
    ShareServerKey,

    /// <summary>Sender: <c>bot_peers.&lt;peer&gt; = {url, note}</c> in its root config.yaml.</summary>
    AddPeer,

    /// <summary>Sender: the target's key as <c>HERMES_PEER_&lt;PEER&gt;_KEY</c> in its root <c>.env</c>.</summary>
    StorePeerKey,

    /// <summary>Target: <c>POST /api/gateway/restart</c>, then wait for its api_server to answer.</summary>
    RestartGateway,
}

/// <summary>One write on one machine. Holds no secret value: keys are read or made when the step runs.</summary>
public sealed record PeerStep(PeerStepKind Kind, string HostId, string Machine, string Text, string? Peer = null, string? PeerHostId = null,
    string? Url = null, string? Profile = null, string? Value = null);

/// <summary>The links of a group's machines and the writes that link every pair both ways.</summary>
public sealed record PeerPlan(IReadOnlyList<PeerMachine> Machines, IReadOnlyList<PeerLink> Links, IReadOnlyList<PeerStep> Steps, IReadOnlyList<string> Blocked)
{
    public static PeerPlan Empty { get; } = new([], [], [], []);

    /// <summary>How many of <see cref="Blocked"/>'s first lines only say a machine is offline (nothing is broken yet).</summary>
    public int OfflineNotes { get; init; }

    /// <summary>The plan without its gateway restarts (the person ticked them off).</summary>
    public PeerPlan WithoutRestarts() => this with { Steps = [.. Steps.Where(s => s.Kind != PeerStepKind.RestartGateway)] };

    public bool AllLinked => Links.Count > 0 && Links.All(l => l.Status == LinkStatus.Linked);

    public PeerLink? Link(string from, string to) => Links.FirstOrDefault(l => l.From == from && l.To == to);

    /// <summary>No link to or from this machine is broken (offline ones aside: they say nothing yet).</summary>
    public bool IsLinked(string hostId) =>
        !Links.Any(l => (l.From == hostId || l.To == hostId) && l.Status is not (LinkStatus.Linked or LinkStatus.Offline));

    public PeerMachine? Machine(string hostId) => Machines.FirstOrDefault(m => m.HostId == hostId);

    /// <summary>What is wrong with the group's connections, one line each: a broken direction (an offline machine says nothing
    /// yet, so it is not one) with its headline reason, then whatever blocks linking. Empty when all is well.</summary>
    public IReadOnlyList<string> Problems()
    {
        string Name(string id) => Machine(id)?.Label ?? id;
        return
        [
            .. Links.Where(l => l.Status is not (LinkStatus.Linked or LinkStatus.Offline))
                .Select(l => $"{Name(l.From)} → {Name(l.To)}: {l.Label}" + (l.Reasons.Count > 0 ? $" ({l.Reasons[0]})" : "")),
            .. Blocked.Skip(OfflineNotes),
        ];
    }
}

/// <summary>
/// Pure rules: given the group's machines and what was read from each, the status of every direction and the ordered writes
/// that link them all (target preparation first, then each sender's entry and key, then restarts). Never touches a machine.
/// </summary>
public static class PeerPlanner
{
    public static PeerPlan Plan(IReadOnlyList<PeerMachine> machines, IReadOnlyDictionary<string, MachinePeerState> states,
        IReadOnlySet<(string From, string To)>? refused = null, PeerSettings? settings = null)
    {
        settings ??= new PeerSettings();
        MachinePeerState StateOf(PeerMachine m) => states.TryGetValue(m.HostId, out var s) ? s : MachinePeerState.Offline(m.HostId);
        var links = new List<PeerLink>();
        var blocked = new List<string>();
        var prep = new List<PeerStep>();
        var senders = new List<PeerStep>();
        var restarts = new List<PeerStep>();
        var prepared = new Dictionary<string, (bool Blocked, bool NewKey)>();

        var offline = machines.Count(m => !StateOf(m).Online);
        foreach (var m in machines.Where(m => !StateOf(m).Online))
            blocked.Add(StateOf(m).Problem is { } why ? $"{m.Label}: {why}" : $"{m.Label} is offline: link it when it's back");

        foreach (var from in machines)
        {
            foreach (var to in machines)
            {
                if (from.HostId == to.HostId) continue;
                var (a, b) = (StateOf(from), StateOf(to));
                var entry = a.Peers.TryGetValue(to.PeerName, out var e) ? e : null;
                if (!a.Online || !b.Online)
                {
                    var down = !a.Online ? (from, a) : (to, b);
                    links.Add(new PeerLink(from.HostId, to.HostId, LinkStatus.Offline, [OfflineReason(down.Item1, down.Item2)], entry is not null));
                    continue;
                }
                var problems = new List<(LinkStatus Kind, string Text)>();
                if (entry is null) problems.Add((LinkStatus.Missing, $"{from.Label} has no link to {to.Label}"));
                else if (b.Address is { } address && PeerNames.Normalize(entry.Url) != PeerNames.Normalize(address))
                    problems.Add((LinkStatus.WrongUrl, $"{from.Label} points '{to.PeerName}' at {entry.Url}, but {to.Label} answers at {address}"));
                var keyVar = PeerNames.KeyVar(to.PeerName);
                if (!a.Has(keyVar)) problems.Add((LinkStatus.KeyMissing, $"{from.Label} has no key for {to.Label}"));
                else if (refused?.Contains((from.HostId, to.HostId)) == true) problems.Add((LinkStatus.KeyRefused, $"{to.Label} refused the key {from.Label} holds"));
                problems.AddRange(TargetProblems(to, b).Select(t => (LinkStatus.NotReady, t)));

                var status = problems.Count == 0 ? LinkStatus.Linked : problems.Min(p => p.Kind);
                links.Add(new PeerLink(from.HostId, to.HostId, status, [.. problems.Select(p => p.Text)], entry is not null));
                // A linked direction has no problem on either side, so nothing below adds a step for it.

                if (!prepared.TryGetValue(to.HostId, out var target))
                    prepared[to.HostId] = target = Prepare(to, b, prep, restarts, blocked, settings);
                if (target.Blocked) continue;
                var stale = entry is null || problems.Any(p => p.Kind == LinkStatus.WrongUrl);
                if (stale)
                    senders.Add(new PeerStep(PeerStepKind.AddPeer, from.HostId, from.Label,
                        $"Add peer '{to.PeerName}' at {b.Address} (bot_peers in config.yaml)", to.PeerName, to.HostId, b.Address));
                if (stale || target.NewKey || problems.Any(p => p.Kind is LinkStatus.KeyMissing or LinkStatus.KeyRefused))
                    senders.Add(new PeerStep(PeerStepKind.StorePeerKey, from.HostId, from.Label,
                        $"Store {to.Label}'s API server key as {keyVar} (.env)", to.PeerName, to.HostId));
            }
        }
        return new PeerPlan(machines, links, [.. prep, .. senders, .. restarts], blocked) { OfflineNotes = offline };
    }

    private static string OfflineReason(PeerMachine m, MachinePeerState s) => s.Problem is { } why ? $"{m.Label}: {why}" : $"{m.Label} is offline";

    internal static IEnumerable<string> TargetProblems(PeerMachine to, MachinePeerState b)
    {
        if (b.Address is null) yield return $"{to.Label}'s address is unknown";
        var hasKey = b.Has(PeerNames.ServerKey);
        if (!hasKey) yield return $"{to.Label} has no API server key";
        if (b.Bind is ApiBind.Unset or ApiBind.Loopback) yield return $"{to.Label}'s API server listens only on that machine";
        else if (hasKey && b.Reachable == false) yield return $"{to.Label}'s API server doesn't answer at {b.Address}";
        foreach (var profile in to.Profiles.Where(p => !PeerNames.IsRootProfile(p)))
            if (!(b.ProfileKeys.TryGetValue(profile, out var set) && set)) yield return $"{to.Label}'s agent '{profile}' has no API key of its own";
    }

    // The target's own writes, once per target: a key and an open bind when missing (both need a restart), its key copied to
    // member profiles that have none. A target nothing can point at, or that is set up but silent, is blocked instead.
    private static (bool Blocked, bool NewKey) Prepare(PeerMachine to, MachinePeerState b, List<PeerStep> prep, List<PeerStep> restarts, List<string> blocked, PeerSettings settings)
    {
        if (b.Address is null)
        {
            blocked.Add($"Can't tell {to.Label}'s address, so no machine can be pointed at it");
            return (true, false);
        }
        var newKey = !b.Has(PeerNames.ServerKey);
        var open = b.Bind is ApiBind.Unset or ApiBind.Loopback;
        if (!newKey && !open && b.Reachable == false)
        {
            blocked.Add($"{to.Label}'s API server doesn't answer at {b.Address} although it is set to listen; check that machine (gateway running, firewall)");
            return (true, false);
        }
        // Opened to the tailnet only, a machine binds its own Tailscale address (the host Mercury reaches it at); that must be one.
        var bindHost = "0.0.0.0";
        if (open && settings.Bind == PeerBindMode.Tailscale)
        {
            if (PeerNames.TailnetHost(b.Address) is not { } tailnet)
            {
                blocked.Add($"{to.Label} can't be opened to Tailscale only: Mercury reaches it at {b.Address}, which isn't a Tailscale address (100.64.0.0/10). Set peer links to all networks in Settings › Collab Groups, or open its API server yourself.");
                return (true, false);
            }
            bindHost = tailnet;
        }
        if (newKey) prep.Add(new PeerStep(PeerStepKind.CreateServerKey, to.HostId, to.Label, "Create an API server key (API_SERVER_KEY in .env)"));
        if (open) prep.Add(new PeerStep(PeerStepKind.OpenServer, to.HostId, to.Label,
            settings.Bind == PeerBindMode.Tailscale
                ? $"Let machines on the tailnet reach its API server (API_SERVER_HOST={bindHost} in .env)"
                : "Let other machines reach its API server (API_SERVER_HOST=0.0.0.0 in .env)", Value: bindHost));
        foreach (var profile in to.Profiles.Where(p => !PeerNames.IsRootProfile(p)))
            if (!(b.ProfileKeys.TryGetValue(profile, out var set) && set))
                prep.Add(new PeerStep(PeerStepKind.ShareServerKey, to.HostId, to.Label,
                    $"Give agent '{profile}' the API server key (API_SERVER_KEY in its .env)", Profile: profile));
        if (newKey || open)
            restarts.Add(new PeerStep(PeerStepKind.RestartGateway, to.HostId, to.Label, $"Restart the gateway (running chats on {to.Label} are interrupted)", Url: b.Address));
        return (false, newKey);
    }
}
