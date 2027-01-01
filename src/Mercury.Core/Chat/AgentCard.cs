using Mercury.Core.Sessions;

namespace Mercury.Core.Chat;

/// <summary>
/// What the transcript's agent-message card shows: another agent's message to this chat, or its answer to a message we
/// sent. The card is a deliberate, visible thing (the person asked to see these), unlike the gateway's own notices.
/// </summary>
public sealed record AgentCard(bool IsReply, string Sender, string? Handle, string Body, bool NoReplyNeeded, string? Machine = null, bool ThisMachine = false)
{
    /// <summary>Bodies longer than this fold behind "Show more"; shorter ones always show whole.</summary>
    public const int CollapseLines = 12;

    /// <summary>Used when a reply names nobody (a runner that printed no outcome line and no profile).</summary>
    public const string UnnamedReplier = "your teammate";

    public string Title => IsReply ? $"Reply from {Sender}" : $"Message from {Sender}";

    public static AgentCard From(Attribution who) => new(false, who.Sender, who.Handle, who.Body, who.NoReplyNeeded, who.Machine, who.ThisMachine);

    /// <summary>One card per answer that carries text. A notice that mixes in other processes, or an answer with nothing to
    /// say (failed, cancelled), stays the quiet line, which is where its reason is shown.</summary>
    public static IReadOnlyList<AgentCard> Replies(NoticeReply? notice) =>
        notice is not { OtherBlocks: 0 } ? []
            : [.. notice.Replies.Where(r => r.Settled && !string.IsNullOrWhiteSpace(r.Text)).Select(r => new AgentCard(true, r.To ?? UnnamedReplier, r.To, r.Text!.Trim(), false))];

    public static bool Collapses(string body) => body.Split('\n').Length > CollapseLines;

    /// <summary>The sender of an incoming message. With a machine (the stamp's reach or a <c>Reply to:</c> line) the agent is
    /// looked up on that machine only, shown by its label when a connected machine answers to that name, else by the raw
    /// name. With <paramref name="sameMachineGateway"/> (the machine this chat belongs to, when the message says its sender is on
    /// the same machine) and no named machine, the agent is looked up on that machine and shown by its label. Without either, a handle that lives on several machines is not guessed: the machine reads as unknown and no agent is
    /// picked; otherwise it resolves as <see cref="Resolve"/>.</summary>
    public static SenderView ResolveSender(string? handle, string? name, string? machine, IEnumerable<(string Gateway, ProfileInfo Profile)> known,
        IEnumerable<SenderMachine> machines, string? sameMachineGateway = null)
    {
        var all = known.ToList();
        var key = handle is { Length: > 0 } ? AgentDelivery.Handle(handle) : "";
        var machineList = machines.ToList();
        SenderMachine? host = null;
        if (machine is { Length: > 0 })
        {
            var want = machine.Trim();
            host = machineList.FirstOrDefault(m => m.Names.Any(n => n.Trim().Equals(want, StringComparison.OrdinalIgnoreCase)));
            if (host is null) return new SenderView(null, want, false);
        }
        // "Reply to: <handle> (this machine)": the sender is on the machine this chat belongs to, whatever its handle is on other machines.
        else if (sameMachineGateway is { Length: > 0 })
            host = machineList.FirstOrDefault(m => m.Gateway == sameMachineGateway);
        if (host is not null)
        {
            var here = all.Where(a => a.Gateway == host.Gateway).ToList();
            var hit = key.Length > 0 ? here.FirstOrDefault(a => IsHandle(a.Profile, key)) : default;
            var agent = hit.Profile is not null ? new KnownAgent(hit.Gateway, hit.Profile) : key.Length > 0 ? null : Resolve(null, name, here);
            return new SenderView(agent, host.Label, false);
        }
        if (key.Length > 0 && all.Where(a => IsHandle(a.Profile, key)).Select(a => a.Gateway).Distinct().Count() > 1)
            return new SenderView(null, null, true);
        return new SenderView(Resolve(handle, name, all), null, false);
    }

    // The default profile signs as "hermes" (Hermes's _handle) while its reach names it "default".
    private static bool IsHandle(ProfileInfo profile, string key) =>
        profile.Name.Equals(key, StringComparison.OrdinalIgnoreCase) || (Peers.PeerNames.IsRootProfile(profile.Name) && Peers.PeerNames.IsRootProfile(key));

    /// <summary>The agent a handle (<c>scribe</c>, <c>@scribe@studio</c>) or, failing that, a display name belongs to, from the
    /// rosters of every machine; the first machine that lists it wins.</summary>
    public static KnownAgent? Resolve(string? handle, string? name, IEnumerable<(string Gateway, ProfileInfo Profile)> known)
    {
        var all = known.ToList();
        var key = handle is { Length: > 0 } ? AgentDelivery.Handle(handle) : "";
        var hit = key.Length > 0 ? all.FirstOrDefault(a => a.Profile.Name.Equals(key, StringComparison.OrdinalIgnoreCase)) : default;
        if (hit.Profile is null && name is { Length: > 0 })
            hit = all.FirstOrDefault(a => a.Profile.Label.Trim().Equals(name.Trim(), StringComparison.OrdinalIgnoreCase) || a.Profile.Name.Equals(AgentDelivery.Handle(name), StringComparison.OrdinalIgnoreCase));
        return hit.Profile is null ? null : new KnownAgent(hit.Gateway, hit.Profile);
    }

    /// <summary>"Message from Scribe: first line", for a chat list that would otherwise show the raw relay text; null when the
    /// text is not an agent's message.</summary>
    public static string? Summary(string? text) =>
        text is not null && MessageAttribution.Of(text, messagingChat: false) is { Kind: AttributionKind.Agent } who
            ? AgentDelivery.FirstLine(who.Body) is { Length: > 0 } line ? $"Message from {who.Sender}: {line}" : $"Message from {who.Sender}"
            : null;
}

/// <summary>An agent a card's sender resolved to: the machine that lists it and its profile (colour, glyph, name).</summary>
public sealed record KnownAgent(string Gateway, ProfileInfo Profile);

/// <summary>A connected machine as a sender's machine part may name it: its id, the label Mercury shows, and every name it
/// answers to (the label, This device's host name, the peer name its group members' reach uses).</summary>
public sealed record SenderMachine(string Gateway, string Label, IReadOnlyList<string> Names);

/// <summary>Who sent an incoming agent message: the agent (null when it can't be told), the machine to show beside the name
/// (null when the message didn't say), and whether the machine is unknown while the handle lives on several machines.</summary>
public sealed record SenderView(KnownAgent? Agent, string? Machine, bool MachineUnknown);
