using Mercury.Core.Sessions;

namespace Mercury.Core.Agents.Folders;

/// <summary>A chat folder with the agent's shown chats that are in it, in list order.</summary>
public sealed record ChatFolderRow(ChatFolder Folder, IReadOnlyList<SessionRow> Rows);

/// <summary>What an open agent draws under its Bot Chat: its chat folders (with their chats) and the chats in none.</summary>
public sealed record ChatFolderLayout(IReadOnlyList<ChatFolderRow> Folders, IReadOnlyList<SessionRow> Loose);

/// <summary>The chat folders' display rules: grouping the shown chats, each folder's count and marks, and which chats exist.</summary>
public static class ChatFolderView
{
    /// <summary>
    /// Puts each shown chat (<paramref name="rows"/>, already in display order and, in a search, only the matches) into the first folder
    /// that lists it; the rest are loose. A listed chat that isn't shown (deleted, archived, past the loaded page) is simply not drawn.
    /// In a search only folders holding a match are kept (shown open with their matches, never flattened).
    /// </summary>
    public static ChatFolderLayout Group(IReadOnlyList<ChatFolder> folders, IReadOnlyList<SessionRow> rows, bool searching)
    {
        var taken = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<ChatFolderRow>();
        foreach (var folder in folders)
        {
            var members = folder.Chats.ToHashSet(StringComparer.Ordinal);
            var inside = rows.Where(r => members.Contains(r.Id) && !taken.Contains(r.Id)).ToList();
            taken.UnionWith(inside.Select(r => r.Id));
            if (searching && inside.Count == 0) continue;
            result.Add(new ChatFolderRow(folder, inside));
        }
        return new ChatFolderLayout(result, [.. rows.Where(r => !taken.Contains(r.Id))]);
    }

    /// <summary>A folder row's count (its shown chats), the working pill (chats mid-turn) and the amber mark (a chat waiting on the
    /// person or unread).</summary>
    public static FolderBadge Badge(IReadOnlyList<SessionRow> rows, Func<SessionRow, SessionStatus> status) =>
        FolderBadge.Of([.. rows.Select(r => status(r) switch
        {
            SessionStatus.Working or SessionStatus.Starting => (true, r.Unread),
            var s => (false, s == SessionStatus.Waiting || r.Unread),
        })]);

    /// <summary>The first folder holding the chat, or null when it's loose.</summary>
    public static ChatFolder? FolderOf(IReadOnlyList<ChatFolder> folders, string sessionId) =>
        folders.FirstOrDefault(f => f.Chats.Contains(sessionId, StringComparer.Ordinal));

    /// <summary>Every chat the agent has now (its own and its messaging and automation chats), or null when the list isn't complete
    /// (still loading, paged, or its last read failed): pruning then waits, so a short list never empties a folder.</summary>
    public static IReadOnlySet<string>? Existing(ProfileSessions state) =>
        state is { Loaded: true, Truncated: false, Error: null } ? state.Rows.Concat(state.Sourced).Select(r => r.Id).ToHashSet(StringComparer.Ordinal) : null;
}
