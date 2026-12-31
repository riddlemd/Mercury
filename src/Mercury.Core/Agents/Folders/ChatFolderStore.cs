using Mercury.Core.Groups.Store;

namespace Mercury.Core.Agents.Folders;

/// <summary>
/// Each machine's chat folders (folders inside each agent that organise its chats), kept ON that machine
/// (<c>&lt;home&gt;/mercury/chat-folders.json</c>) through the same <see cref="FolderFileStore{TDoc}"/> as agent folders: read-modify-write
/// with the changed-since-read check, a display cache, nothing offered where the file can't be read. An agent's folders are filed under
/// its permanent id (made when its first folder is), else its profile name. Chats that no longer exist are pruned on a write only, from a
/// complete list (<c>existing</c> answers null while a list is paged, loading or failed), never on a read. Rules:
/// <c>docs/group-store-protocol.md</c> § Chat folders.
/// </summary>
/// <param name="existing">The session ids an agent (machine, profile) has now, or null when its list isn't complete.</param>
public sealed class ChatFolderStore(Func<IReadOnlyList<StoreMachine>> machines, Func<string>? newId = null, AgentFolderCache? cache = null, TimeSpan? readTimeout = null,
    Func<string, string, IReadOnlySet<string>?>? existing = null) : FolderFileStore<ChatFolderDoc>(FileName, machines, newId, cache, readTimeout)
{
    public const string FileName = "chat-folders.json";

    public static string PathOn(string home) => StorePaths.Join(home, "mercury", FileName);

    protected override bool NeedsAgents(ChatFolderDoc doc) => doc.AgentKeys.Count > 0;

    /// <summary>The agent's folders, in order; none where the machine's file can't be read.</summary>
    public IReadOnlyList<ChatFolder> Folders(string machineId, string profile) =>
        View(machineId) is { } view ? view.Doc.FoldersOf(new AgentRef(view.IdOf(profile), profile)) : [];

    /// <summary>A folder named <paramref name="name"/> at the end of the agent's folders, with a new id; with <paramref name="withChat"/>,
    /// that chat moves into it in the same write. A blank name makes nothing (the person cancelled).</summary>
    public async Task<FolderResult> CreateAsync(string machineId, string profile, string name, string? withChat = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name)) return new FolderResult(null, null);
        var agent = await WithIdAsync(machineId, profile, ct).ConfigureAwait(false);
        var id = NewId();
        var error = await ApplyAsync(machineId, profile, d =>
        {
            var made = d.Create(agent, id, name.Trim());
            return withChat is null ? made : made.Move(agent, withChat, id);
        }, ct, keep: withChat).ConfigureAwait(false);
        return new FolderResult(error is null ? id : null, error);
    }

    public Task<string?> RenameAsync(string machineId, string profile, string folderId, string name, CancellationToken ct = default) =>
        ApplyAsync(machineId, profile, d => d.Rename(RefOf(machineId, profile), folderId, name), ct);

    /// <summary>Removes the folder; its chats go back to the agent's loose list (no chat is ever deleted).</summary>
    public Task<string?> DeleteAsync(string machineId, string profile, string folderId, CancellationToken ct = default) =>
        ApplyAsync(machineId, profile, d => d.Delete(RefOf(machineId, profile), folderId), ct);

    /// <summary>Puts the chat into the folder (at <paramref name="index"/>, else the end) or, with a null folder, out of every folder.
    /// A folder that is gone leaves it loose.</summary>
    public async Task<string?> MoveAsync(string machineId, string profile, string sessionId, string? folderId, int? index = null, CancellationToken ct = default)
    {
        var agent = folderId is null ? RefOf(machineId, profile) : await WithIdAsync(machineId, profile, ct).ConfigureAwait(false);
        return await ApplyAsync(machineId, profile, d => d.Move(agent, sessionId, folderId, index), ct, keep: sessionId).ConfigureAwait(false);
    }

    public Task<string?> ReorderFoldersAsync(string machineId, string profile, IReadOnlyList<string> folderIds, CancellationToken ct = default) =>
        ApplyAsync(machineId, profile, d => d.ReorderFolders(RefOf(machineId, profile), folderIds), ct);

    /// <summary>Mercury renamed an agent: folders filed under its old profile name read as the new one.</summary>
    public Task<string?> AgentRenamedAsync(string machineId, string from, string to, CancellationToken ct = default) =>
        ApplyAsync(machineId, null, d => d.RenameAgent(from, to), ct);

    /// <summary>Mercury deleted an agent: its folders go (by id when this Mercury knew it, and by name).</summary>
    public Task<string?> AgentDeletedAsync(string machineId, string profile, CancellationToken ct = default)
    {
        var agent = RefOf(machineId, profile);
        return ApplyAsync(machineId, null, d => d.Forget(agent), ct);
    }

    // Every write also drops chats that are gone, for each agent whose list is complete right now (the one changed and every agent seen).
    // The chat the write is about stays: a chat made a moment ago may not be in the list yet.
    private Task<string?> ApplyAsync(string machineId, string? profile, Func<ChatFolderDoc, ChatFolderDoc> operation, CancellationToken ct, string? keep = null) =>
        ApplyAsync(machineId, d =>
        {
            var next = operation(d);
            if (next.ToText() == d.ToText() || existing is null) return next;
            var agents = KnownAgents(machineId).ToList();
            if (profile is not null && agents.All(a => a.Profile != profile)) agents.Add(RefOf(machineId, profile));
            foreach (var agent in agents)
                if (existing(machineId, agent.Profile) is { } live) next = next.Prune(agent, keep is null ? live : new HashSet<string>(live) { keep });
            return next;
        }, ct);
}
