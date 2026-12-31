using Mercury.Core.Groups.Store;

namespace Mercury.Core.Agents.Folders;

/// <summary>The outcome of making a folder: its new id, or why it wasn't made.</summary>
public sealed record FolderResult(string? Id, string? Error);

/// <summary>
/// Each machine's agent folders, kept ON that machine (<c>&lt;home&gt;/mercury/agent-folders.json</c>) through the shared
/// <see cref="FolderFileStore{TDoc}"/>: read-modify-write with the changed-since-read check, a display cache, no folders where the file
/// can't be read. Open or closed is per computer and lives in the layout, not here. Rules: <c>docs/group-store-protocol.md</c> § Agent folders.
/// </summary>
public sealed class AgentFolderStore(Func<IReadOnlyList<StoreMachine>> machines, Func<string>? newId = null, AgentFolderCache? cache = null, TimeSpan? readTimeout = null)
    : FolderFileStore<FolderDoc>(FileName, machines, newId, cache, readTimeout)
{
    public const string FileName = "agent-folders.json";

    public static string PathOn(string home) => StorePaths.Join(home, "mercury", FileName);

    protected override bool NeedsAgents(FolderDoc doc) => doc.Folders.Any(f => f.Members.Count > 0);

    public IReadOnlyList<AgentFolder> Folders(string machineId) => View(machineId)?.Doc.Folders ?? [];

    /// <summary>The machine's folders resolved against the agents it shows, in order (nothing in folders when it has none).</summary>
    public FolderLayout Layout(string machineId, IReadOnlyList<string> shownProfiles)
    {
        if (View(machineId) is not { } view || view.Doc.Folders.Count == 0) return FolderLayout.None(shownProfiles);
        return FolderResolver.Resolve(view.Doc.Folders, [.. shownProfiles.Select(p => (p, view.IdOf(p)))]);
    }

    /// <summary>A folder named <paramref name="name"/> at the end, with a new id.</summary>
    public async Task<FolderResult> CreateAsync(string machineId, string name, CancellationToken ct = default)
    {
        var id = NewId();
        var error = await ApplyAsync(machineId, d => d.Create(id, string.IsNullOrWhiteSpace(name) ? "New folder" : name.Trim()), ct).ConfigureAwait(false);
        return new FolderResult(error is null ? id : null, error);
    }

    public Task<string?> RenameAsync(string machineId, string folderId, string name, CancellationToken ct = default) =>
        ApplyAsync(machineId, d => d.Rename(folderId, name), ct);

    public Task<string?> DeleteAsync(string machineId, string folderId, CancellationToken ct = default) =>
        ApplyAsync(machineId, d => d.Delete(folderId), ct);

    public Task<string?> ReorderFoldersAsync(string machineId, IReadOnlyList<string> folderIds, CancellationToken ct = default) =>
        ApplyAsync(machineId, d => d.ReorderFolders(folderIds), ct);

    public async Task<string?> ReorderMembersAsync(string machineId, string folderId, IReadOnlyList<string> profiles, CancellationToken ct = default) =>
        await ApplyAsync(machineId, d => d.ReorderMembers(folderId, [.. profiles.Select(p => RefOf(machineId, p))]), ct).ConfigureAwait(false);

    /// <summary>Puts the agent into the folder (at <paramref name="index"/>, else the end) or, with a null folder, out of every folder.
    /// A folder that is gone leaves it loose. An agent with no permanent id gets one first, so a rename can't lose it.</summary>
    public async Task<string?> MoveAsync(string machineId, string profile, string? folderId, int? index = null, CancellationToken ct = default)
    {
        var agent = folderId is null ? RefOf(machineId, profile) : await WithIdAsync(machineId, profile, ct).ConfigureAwait(false);
        return await ApplyAsync(machineId, d => d.Move(agent, folderId, index), ct).ConfigureAwait(false);
    }

    /// <summary>Mercury renamed an agent: a folder member written by its old profile name reads as the new one.</summary>
    public Task<string?> AgentRenamedAsync(string machineId, string from, string to, CancellationToken ct = default) =>
        ApplyAsync(machineId, d => d.RenameMember(from, to), ct);

    /// <summary>Mercury deleted an agent: it leaves its folder (by id when this Mercury knew it, and by name).</summary>
    public Task<string?> AgentDeletedAsync(string machineId, string profile, CancellationToken ct = default)
    {
        var agent = RefOf(machineId, profile);
        return ApplyAsync(machineId, d => d.Forget(agent), ct);
    }
}
