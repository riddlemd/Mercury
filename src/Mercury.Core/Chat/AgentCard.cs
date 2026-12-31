using Mercury.Core.Sessions;

namespace Mercury.Core.Chat;

/// <summary>
/// What the transcript's agent-message card shows: another agent's message to this chat, or its answer to a message we
/// sent. The card is a deliberate, visible thing (the person asked to see these), unlike the gateway's own notices.
/// </summary>
public sealed record AgentCard(bool IsReply, string Sender, string? Handle, string Body, bool NoReplyNeeded)
{
    /// <summary>Bodies longer than this fold behind "Show more"; shorter ones always show whole.</summary>
    public const int CollapseLines = 12;

    /// <summary>Used when a reply names nobody (a runner that printed no outcome line and no profile).</summary>
    public const string UnnamedReplier = "your teammate";

    public string Title => IsReply ? $"Reply from {Sender}" : $"Message from {Sender}";

    public static AgentCard From(Attribution who) => new(false, who.Sender, who.Handle, who.Body, who.NoReplyNeeded);

    /// <summary>One card per answer that carries text. A notice that mixes in other processes, or an answer with nothing to
    /// say (failed, cancelled), stays the quiet line, which is where its reason is shown.</summary>
    public static IReadOnlyList<AgentCard> Replies(NoticeReply? notice) =>
        notice is not { OtherBlocks: 0 } ? []
            : [.. notice.Replies.Where(r => r.Settled && !string.IsNullOrWhiteSpace(r.Text)).Select(r => new AgentCard(true, r.To ?? UnnamedReplier, r.To, r.Text!.Trim(), false))];

    public static bool Collapses(string body) => body.Split('\n').Length > CollapseLines;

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
