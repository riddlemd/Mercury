namespace Mercury.Core.Sessions;

/// <summary>A profile (agent) on this device, as the chats panel shows it.</summary>
public sealed record ProfileInfo(string Name, string Home, string Label, string Color, bool IsDefault, bool HasAvatar)
{
    /// <summary>A bot agent: Bot Mode has touched the profile or it already has a Bot Chat. Its card pins that chat first.</summary>
    public bool IsBot { get; init; }

    /// <summary>The letter or emoji the agent chose for its orb; null shows the first letter of its name.</summary>
    public string? Glyph { get; init; }

    /// <summary>The bot's permanent chat as the roster last reported it; null before it exists.</summary>
    public BotChatInfo? BotChat { get; init; }

    /// <summary>A stable colour for a profile that set none, so its avatar never changes between launches.</summary>
    public static string FallbackColor(string name)
    {
        var hash = 0u;
        foreach (var c in name) hash = hash * 31 + c;
        return $"hsl({hash % 360} 62% 58%)";
    }
}

public enum SessionStatus { Idle, Starting, Waiting, Working }

/// <summary>One stored session row in the panel.</summary>
public sealed record SessionRow(
    string Profile, string Id, string? Title, string? Preview, string? Source,
    DateTimeOffset LastActive, int MessageCount, bool Pinned, bool Unread)
{
    public string DisplayTitle => !string.IsNullOrWhiteSpace(Title) ? Title!
        : !string.IsNullOrWhiteSpace(Preview) ? Mercury.Core.Chat.AgentCard.Summary(Preview) ?? Preview! : "New chat";

    /// <summary>The gateway the row's chat lives on; <c>local</c> is this device.</summary>
    public string Gateway { get; init; } = Mercury.Core.Gateway.GatewayPool.LocalId;

    public Mercury.Core.Tabs.SessionRef Ref => new(Profile, Id, Gateway);

    /// <summary>
    /// The chat came out of a compaction: the row is the continuation tip of a chain context compression rotated
    /// (the listing's <c>continuation_kind: "compression"</c>), not a fresh chat and not a branch.
    /// </summary>
    public bool Compacted { get; init; }

    /// <summary>The model the chat last ran on (the listing's <c>model</c>); a chat whose agent isn't loaded reports no
    /// route until a turn runs, so this is what its model picker shows meanwhile (Hermes desktop's <c>session.model</c>).</summary>
    public string? Model { get; init; }

    /// <summary>The conversation a messaging chat belongs to (the listing's <c>origin_json</c>); null for app chats.</summary>
    public ChatOrigin? Origin { get; init; }
}

/// <summary>One sidebar fetch for a profile: the person's own chats newest first (<paramref name="Rows"/>), the
/// messaging and automation chats (<paramref name="Sourced"/>), or <see cref="NotModified"/>.</summary>
public sealed record SidebarPage(IReadOnlyList<SessionRow> Rows, string? ETag, bool NotModified, bool Truncated, int? Total)
{
    public IReadOnlyList<SessionRow> Sourced { get; init; } = [];

    /// <summary>The messaging slice came back full: some platform may hold more chats than are listed.</summary>
    public bool MessagingCapped { get; init; }

    /// <summary>The cron slice came back full: older runs exist beyond the ones listed.</summary>
    public bool CronCapped { get; init; }
}

/// <summary>Where the catalog reads from; the gateway in the app, a fake in tests.</summary>
public interface ISessionSource
{
    Task<IReadOnlyList<ProfileInfo>> ListProfilesAsync(CancellationToken ct);
    Task<SidebarPage> ListSessionsAsync(ProfileInfo profile, int limit, string? etag, CancellationToken ct);

    /// <summary>The profile's sessions with a turn in flight; a session absent from the answer is idle.</summary>
    Task<IReadOnlyDictionary<string, SessionStatus>> ActiveAsync(ProfileInfo profile, CancellationToken ct);
}
