using Mercury.Core.ChatItems;

namespace Mercury.Core.Library;

/// <summary>A chat is told apart by its machine, agent and stored id: the same id on two machines is two chats.</summary>
public readonly record struct LibraryChatKey(string Machine, string Profile, string SessionId);

/// <summary>One agent on one machine, as the agent filter names it.</summary>
public readonly record struct LibraryAgentKey(string Machine, string Profile);

/// <summary>A chat as an agent's recent list reports it (<c>GET /api/sessions</c>), before it is placed on a machine.</summary>
public sealed record LibrarySession(string Id, string Title, double LastActive, int MessageCount);

/// <summary>What tells a chat has changed since it was read (Hermes desktop's <c>sessionMarker</c>): its last activity and message count.</summary>
public readonly record struct LibraryMarker(double LastActive, int MessageCount);

public sealed record LibraryChat(LibraryChatKey Key, string Title, double LastActive, int MessageCount)
{
    public LibraryMarker Marker => new(LastActive, MessageCount);
}

public enum LibraryKind { Artifact, File, Link }

/// <summary>One row of the Library: an artifact, file or link, with the chat it came from.</summary>
/// <param name="Id">The item's identity inside its chat (artifact id, resolved path or address).</param>
public sealed record LibraryItem(LibraryChatKey Chat, string ChatTitle, LibraryKind Kind, string Id, string Title, string Value, DateTimeOffset Time,
    ChatArtifact? Artifact, ChatItem? File)
{
    public ChatItemsTab Tab => Kind switch { LibraryKind.Artifact => ChatItemsTab.Artifacts, LibraryKind.File => ChatItemsTab.Files, _ => ChatItemsTab.Web };
}
