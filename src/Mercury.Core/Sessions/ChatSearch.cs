namespace Mercury.Core.Sessions;

/// <summary>
/// The chats panel's search. An agent whose name matches shows with all its chats; otherwise it shows only the chats that match
/// (title, preview, sender or room), and an agent with none is hidden. A machine whose name matches shows all its agents; any other
/// machine shows only the agents that match and is hidden when none do. Case-insensitive substring match throughout. A kind the
/// footer hides stays hidden in a search (the command palette's search ignores the footer).
/// </summary>
public static class ChatSearch
{
    public static bool Contains(string? text, string query) =>
        query.Length == 0 || (text?.Contains(query, StringComparison.CurrentCultureIgnoreCase) ?? false);

    /// <summary>The agent itself matches: its profile name or the name shown for it.</summary>
    public static bool AgentMatches(ProfileInfo profile, string query) =>
        query.Length > 0 && (Contains(profile.Name, query) || Contains(profile.Label, query));

    public static bool RowMatches(SessionRow row, string query) => query.Length == 0
        || Contains(row.DisplayTitle, query) || Contains(row.Preview, query) || Contains(ChatSources.PeopleLine(row), query);

    /// <summary>The query an agent's card filters its own chats by: none when the agent itself matched, so all its chats show.</summary>
    public static string RowQuery(ProfileInfo profile, string query) => AgentMatches(profile, query) ? "" : query;

    /// <summary>Whether the agent's card shows at all: always with no query; else when it matches or holds a matching chat.</summary>
    public static bool AgentShown(ProfileSessions state, BotChatRow? bot, string query, ChatTypeFilter? types = null) => query.Length == 0
        || AgentMatches(state.Profile, query)
        || state.Rows.Any(r => RowMatches(r, query))
        || state.Sourced.Any(r => RowMatches(r, query) && types?.HidesSource(r.Source) != true)
        || (bot?.Matches(query) ?? false);

    /// <summary>The agents a machine shows for the query; all of them when the machine's own name matches.</summary>
    public static IReadOnlyList<ProfileSessions> AgentsShown(string machineLabel, IEnumerable<ProfileSessions> agents, Func<ProfileSessions, BotChatRow?> botOf, string query, ChatTypeFilter? types = null) =>
        query.Length == 0 || Contains(machineLabel, query) ? [.. agents] : [.. agents.Where(a => AgentShown(a, botOf(a), query, types))];
}
