using Mercury.Core.Peers;

namespace Mercury.Core.Groups;

/// <summary>Who leads a new group.</summary>
public enum LeaderPolicy { None, FirstMember }

/// <summary>Which agent a new member copies by default.</summary>
public enum CloneDefault { SameMachineMember, DefaultAgent, Blank }

/// <summary>
/// The person's defaults for collaboration groups, kept in Mercury's own <c>layout.json</c> (Settings › Collab Groups):
/// the rules template, the identity line, what new groups and members start with, and how peer links open a machine.
/// An empty text means the built-in one.
/// </summary>
public sealed record CollabDefaults
{
    public const string DefaultIdentity = "You are a member of the “{group}” collaboration group, working on {machine}.";
    public const string DefaultNamePattern = "{group}-{machine}";

    /// <summary>The markdown template for a new group's rules; blank uses <see cref="GroupTemplates.DefaultRules"/>.</summary>
    public string RulesTemplate { get; init; } = "";

    public string Identity { get; init; } = DefaultIdentity;

    public bool Handoff { get; init; } = true;

    /// <summary>A whole number of messages, or blank for no limit.</summary>
    public string MaxExchanges { get; init; } = "";

    /// <summary>Comma-separated things that need the user's approval.</summary>
    public string NeedsApproval { get; init; } = "merge, push, release, issue";

    public LeaderPolicy Leader { get; init; } = LeaderPolicy.None;

    public CloneDefault CloneFrom { get; init; } = CloneDefault.SameMachineMember;

    public string AgentNamePattern { get; init; } = DefaultNamePattern;

    /// <summary>How linking opens a machine's API server to the others.</summary>
    public PeerBindMode PeerBind { get; init; } = PeerBindMode.Tailscale;

    /// <summary>Restart a gateway when linking needs it, without the confirm's checkbox.</summary>
    public bool RestartAuto { get; init; }

    /// <summary>A message sent from the group (to all members, or to one) opens with a line naming the group, so each bot knows it is
    /// group work and Mercury can rebuild the thread after a restart. Saved under the key it always had.</summary>
    public bool MarkBroadcast { get; init; } = true;

    /// <summary>Acknowledgement runs in a thread fold into one line (Conversation).</summary>
    public bool FoldAcks { get; init; } = true;

    /// <summary>A run of this many acknowledgements in a row is a loop; saved values are kept inside 2..20 when read.</summary>
    public int LoopAfter { get; init; } = ChatterWatch.DefaultLoopAfter;

    /// <summary><see cref="LoopAfter"/> kept inside its range.</summary>
    public int LoopAfterCount => Math.Clamp(LoopAfter, ChatterWatch.MinLoopAfter, ChatterWatch.MaxLoopAfter);

    /// <summary>A typed loop threshold kept inside 2..20; text that isn't a number keeps <paramref name="current"/>.</summary>
    public static int ParseLoopAfter(string? text, int current) =>
        int.TryParse(text?.Trim(), out var n) ? Math.Clamp(n, ChatterWatch.MinLoopAfter, ChatterWatch.MaxLoopAfter) : current;

    /// <summary>Settings › Boards: the board address a new group's Board starts with (blank: none). The token is not here, it stays on this computer.</summary>
    public string BoardUrl { get; init; } = "";

    /// <summary>The project id a new group's board starts with (blank: every project).</summary>
    public string BoardProject { get; init; } = "";

    /// <summary>Minutes between board checks a new group's board starts with.</summary>
    public int BoardEvery { get; init; } = Board.BoardConfig.DefaultEvery;

    public string Template => string.IsNullOrWhiteSpace(RulesTemplate) ? GroupTemplates.DefaultRules : RulesTemplate;

    public bool LeaderIfFirst => Leader == LeaderPolicy.FirstMember;

    public PeerSettings Peers => new(PeerBind, RestartAuto);

    /// <summary>The options a new group starts with.</summary>
    public GroupOptions NewOptions() => new(null, Handoff, GroupOptions.ParseCount(MaxExchanges), GroupOptions.ParseList(NeedsApproval));

    public string IdentityLine(string group, string machine) => GroupMembership.FillIdentity(Identity, group, machine);

    public string AgentName(string group, string machine) => GroupMembership.DefaultName(group, machine, AgentNamePattern);
}
