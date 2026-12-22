using Mercury.Core.Agents;
using Mercury.Core.Chat;

namespace Mercury.Core.Library;

/// <summary>A machine's <see cref="AgentsClient"/> as the Library's source.</summary>
public sealed class AgentsLibrarySource(AgentsClient agents) : ILibrarySource
{
    public Task<IReadOnlyList<LibrarySession>> RecentAsync(string profile, int limit, CancellationToken ct) => agents.RecentChatsAsync(profile, limit, ct);

    public Task<IReadOnlyList<ChatMessage>> MessagesAsync(string profile, string sessionId, CancellationToken ct) => agents.ChatMessagesAsync(profile, sessionId, ct);
}
