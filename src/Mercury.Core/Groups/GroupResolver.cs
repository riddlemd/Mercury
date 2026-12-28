using Mercury.Core.Sessions;

namespace Mercury.Core.Groups;

public enum MemberState
{
    /// <summary>The member's machine is none Mercury knows (no gateway with that label, not this Mac).</summary>
    NotConnected,

    /// <summary>The machine is known but not connected right now.</summary>
    Offline,

    /// <summary>The machine answers but has no agent with the member's profile name, or (the member check found) its profile holds
    /// another agent and its id is nowhere on the machine: shown as "agent not found", with a Re-link action.</summary>
    AgentMissing,

    /// <summary>The machine is connected but gated: the Mercury plugin is missing, old or off there, so the member gets no rules
    /// and Mercury sends it nothing.</summary>
    PluginMissing,

    Idle,
    Working,
}

/// <summary>What the resolver needs to know about one agent on a machine.</summary>
public sealed record AgentFacts(string Name, string Label, string Color, bool Working, BotChatInfo? BotChat, string? Glyph = null);

/// <summary>What the resolver needs to know about one machine Mercury is connected to (or trying to).</summary>
public sealed record HostFacts(string Id, string Label, bool IsLocal, bool Connected, IReadOnlyList<AgentFacts> Agents)
{
    /// <summary>The machine is connected but lacks the Mercury plugin (or a current, turned-on copy) for some agent: it is gated.</summary>
    public bool PluginMissing { get; init; }
}

/// <summary>A group member matched to a machine and agent, with how it is doing.</summary>
public sealed record MemberView(GroupMember Member, string? HostId, string? HostLabel, string? ProfileName, string? AgentLabel,
    string? Color, MemberState State, BotChatInfo? BotChat, string? Glyph = null)
{
    public bool Online => State is MemberState.Idle or MemberState.Working;

    /// <summary>One short phrase for the member's strip and tooltip.</summary>
    public string StateText => State switch
    {
        MemberState.NotConnected => "not connected in Mercury",
        MemberState.Offline => $"{HostLabel} is offline",
        MemberState.AgentMissing => $"agent not found on {HostLabel}",
        MemberState.PluginMissing => "no rules: plugin missing",
        MemberState.Working => "working",
        _ => "online",
    };

    /// <summary>The face's letter: the profile's first letter or digit (a member has no display name; its agent's own label may
    /// belong to another agent of the same name on another machine).</summary>
    public string Initial => Mercury.Core.Agents.AgentAppearance.Letter(Glyph, Member.Profile.FirstOrDefault(char.IsLetterOrDigit) is var c && c != default ? c.ToString() : null);

    /// <summary>The dot's CSS state.</summary>
    public string Dot => State switch { MemberState.Working => "working", MemberState.Idle => "online", _ => "offline" };
}

/// <summary>Matches a member to the machine and agent that run it.</summary>
public static class GroupResolver
{
    /// <summary>
    /// The member's <c>machine</c> is a machine's label (case-insensitive). This Mac matches by its own host names
    /// (<paramref name="localNames"/>, short names compared) or by its label, "This device". Anything else is not connected.
    /// </summary>
    public static MemberView Resolve(GroupMember member, IReadOnlyList<HostFacts> hosts, IReadOnlyList<string> localNames)
    {
        var machine = member.Machine.Trim();
        HostFacts? host = null;
        if (machine.Length > 0)
        {
            if (localNames.Any(n => Short(n) == Short(machine))) host = hosts.FirstOrDefault(h => h.IsLocal);
            // This Mac's own label ("This device") is a machine label like any other.
            host ??= hosts.FirstOrDefault(h => h.Label.Trim().Equals(machine, StringComparison.OrdinalIgnoreCase));
        }
        if (host is null) return new MemberView(member, null, null, null, null, null, MemberState.NotConnected, null);
        if (!host.Connected) return new MemberView(member, host.Id, host.Label, null, null, null, MemberState.Offline, null);
        var agent = host.Agents.FirstOrDefault(a => a.Name.Equals(member.Profile, StringComparison.OrdinalIgnoreCase));
        // A gated machine's member keeps its face but no profile, so nothing reads or sends to its chats.
        if (host.PluginMissing) return new MemberView(member, host.Id, host.Label, null, agent?.Label, agent?.Color, MemberState.PluginMissing, null, agent?.Glyph);
        if (agent is null) return new MemberView(member, host.Id, host.Label, null, null, null, MemberState.AgentMissing, null);
        return new MemberView(member, host.Id, host.Label, agent.Name, agent.Label, agent.Color,
            agent.Working ? MemberState.Working : MemberState.Idle, agent.BotChat, agent.Glyph);
    }

    /// <summary>The view of a member the member check found missing (its profile holds another agent, its id nowhere): agent not found,
    /// so nothing reads or sends to the profile's chats. A member whose machine is offline, unknown or gated stays as it is.</summary>
    public static MemberView NotFound(MemberView view) =>
        view.HostId is null || view.State is MemberState.Offline or MemberState.NotConnected or MemberState.PluginMissing or MemberState.AgentMissing
            ? view
            : view with { State = MemberState.AgentMissing, ProfileName = null, AgentLabel = null, Color = null, BotChat = null };

    // "Laptop.local" and "laptop" are the same machine.
    private static string Short(string name)
    {
        var t = name.Trim();
        var dot = t.IndexOf('.');
        return (dot > 0 ? t[..dot] : t).ToLowerInvariant();
    }
}

/// <summary>The rules for the group view's composer (the text goes to the member's Bot Chat as the person's own message).</summary>
public static class GroupComposer
{
    /// <summary>Why this text can't go to this member now, or null when it can.</summary>
    public static string? CannotSend(MemberView? member, string text)
    {
        if (member is null) return "Pick who to message.";
        if (string.IsNullOrWhiteSpace(text)) return "Write a message first.";
        return member.Online ? null : $"{member.Member.Label}: {member.StateText}.";
    }

    /// <summary>The key a member goes by in the composer's list (a profile can be a member on two machines).</summary>
    public static string KeyOf(MemberView member) => $"{member.Member.Profile}@{member.Member.Machine}";

    /// <summary>The composer's list: each member, then All members (always selectable; sending still refuses when nobody is online).</summary>
    public static IReadOnlyList<ComposerChoice> Choices(IReadOnlyList<MemberView> members) =>
    [
        .. members.Select(m => new ComposerChoice(KeyOf(m), m.Member.Label + (m.Online ? "" : $" ({m.StateText})"), true)),
        new ComposerChoice(GroupBroadcast.AllKey, "All members", true),
    ];

    /// <summary>The remembered choice when it is still on the list, else the first member.</summary>
    public static string Pick(IReadOnlyList<MemberView> members, string? remembered) =>
        remembered == GroupBroadcast.AllKey || (remembered is not null && members.Any(m => KeyOf(m) == remembered))
            ? remembered
            : members.Count > 0 ? KeyOf(members[0]) : "";

    public static string Placeholder(string choice, IReadOnlyList<MemberView> members) =>
        choice == GroupBroadcast.AllKey ? "Message all members"
        : members.FirstOrDefault(m => KeyOf(m) == choice) is { } m ? $"Message {m.Member.Label}" : "Message";
}

/// <summary>
/// Whether a group has a member-to-member exchange the person has not seen. The first sight of a group sets what was
/// seen (a launch never starts with every group unread); a newer exchange after that is unread until the group's tab is shown.
/// A read that takes in a member the mark has not covered yet (its machine connected later) moves the mark instead: that
/// member's copy of an old exchange carries its own, later, timestamp and is not news.
/// </summary>
public sealed class GroupWatch
{
    private readonly Dictionary<string, (DateTimeOffset At, HashSet<string> Read)> _seen = [];
    private readonly Lock _lock = new();

    public bool IsUnread(string group, DateTimeOffset? newest, bool viewing, IReadOnlySet<string>? read = null)
    {
        if (newest is not { } latest) return false;
        lock (_lock)
        {
            var known = _seen.TryGetValue(group, out var seen);
            if (viewing || !known)
            {
                // Viewing keeps the members already covered, so the next new exchange still counts.
                HashSet<string> covered = known ? seen.Read : [];
                if (read is not null) covered.UnionWith(read);
                _seen[group] = (latest, covered);
                return false;
            }
            if (read is not null && !read.IsSubsetOf(seen.Read))
            {
                seen.Read.UnionWith(read);
                if (latest > seen.At) _seen[group] = (latest, seen.Read);
                return false;
            }
            return latest > seen.At;
        }
    }
}
