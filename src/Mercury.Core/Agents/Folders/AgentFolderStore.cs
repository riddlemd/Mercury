using Mercury.Core.Groups.Store;

namespace Mercury.Core.Agents.Folders;

/// <summary>The outcome of making a folder: its new id, or why it wasn't made.</summary>
public sealed record FolderResult(string? Id, string? Error);

/// <summary>
/// Each machine's agent folders, kept ON that machine (<c>&lt;home&gt;/mercury/agent-folders.json</c>, through its dashboard file API like the
/// group store) so every Mercury that reaches the machine shows the same ones. A change reads the file, applies one operation
/// and writes only if the file's stamp is the one it read; if it moved, the file is read again and the same operation re-applied
/// (a few tries). A machine whose file can't be read (offline, an older Hermes without the file routes, a file this version may
/// not rewrite) shows no folders and offers none. Open or closed is per computer and lives in the layout, not here.
/// Rules: <c>docs/group-store-protocol.md</c> § Agent folders.
/// </summary>
public sealed class AgentFolderStore(Func<IReadOnlyList<StoreMachine>> machines, Func<string>? newId = null)
{
    public const string FileName = "agent-folders.json";

    /// <summary>How many times a change is re-applied after the file moved under it.</summary>
    public const int Tries = 4;

    public static string PathOn(string home) => StorePaths.Join(home, "mercury", FileName);

    private sealed record Known(string Home, string? Id);

    private sealed class MachineState
    {
        public bool Readable;
        public FolderDoc Doc = FolderDoc.Empty;
        public Dictionary<string, Known> Agents = new(StringComparer.Ordinal);
    }

    private readonly Lock _lock = new();
    private readonly Dictionary<string, MachineState> _state = [];

    /// <summary>Raised on any thread when what a machine shows changed.</summary>
    public event Action? Changed;

    public bool CanEdit(string machineId)
    {
        lock (_lock) return _state.TryGetValue(machineId, out var s) && s.Readable;
    }

    public IReadOnlyList<AgentFolder> Folders(string machineId)
    {
        lock (_lock) return _state.TryGetValue(machineId, out var s) && s.Readable ? s.Doc.Folders : [];
    }

    /// <summary>The machine's folders resolved against the agents it shows, in order (nothing in folders when it has none).</summary>
    public FolderLayout Layout(string machineId, IReadOnlyList<string> shownProfiles)
    {
        lock (_lock)
        {
            if (!_state.TryGetValue(machineId, out var s) || !s.Readable || s.Doc.Folders.Count == 0) return FolderLayout.None(shownProfiles);
            return FolderResolver.Resolve(s.Doc.Folders, [.. shownProfiles.Select(p => (p, s.Agents.TryGetValue(p, out var k) ? k.Id : null))]);
        }
    }

    // ---- reading ----

    /// <summary>Reads every online machine's file; a machine that fails shows no folders. Never throws for a machine.</summary>
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        var changed = false;
        foreach (var machine in machines())
        {
            if (!machine.Online) { changed |= Drop(machine.Id); continue; }
            MachineState next;
            try { next = await ReadAsync(machine, ct).ConfigureAwait(false); }
            catch (MachineFilesException) { changed |= Drop(machine.Id); continue; }
            lock (_lock)
            {
                var before = _state.GetValueOrDefault(machine.Id);
                _state[machine.Id] = next;
                changed |= before is null || before.Readable != next.Readable || before.Doc.ToText() != next.Doc.ToText()
                    || !before.Agents.OrderBy(a => a.Key).SequenceEqual(next.Agents.OrderBy(a => a.Key));
            }
        }
        if (changed) Changed?.Invoke();
    }

    private bool Drop(string id)
    {
        lock (_lock) return _state.Remove(id);
    }

    private async Task<MachineState> ReadAsync(StoreMachine machine, CancellationToken ct)
    {
        var home = await machine.Files.HomeAsync(ct).ConfigureAwait(false);
        var text = await machine.Files.ReadTextAsync(PathOn(home), ct).ConfigureAwait(false);
        // No file is fine only where the file routes work at all: an older Hermes answers a missing route like a missing file.
        if (text is null) _ = await machine.Files.ListAsync(StorePaths.Root(home), ct).ConfigureAwait(false);
        var state = new MachineState { Doc = FolderDoc.Parse(text) ?? FolderDoc.Empty, Readable = FolderDoc.Parse(text) is not null };
        if (state.Readable && state.Doc.Folders.Any(f => f.Members.Count > 0)) state.Agents = await AgentsOf(machine, ct).ConfigureAwait(false);
        else lock (_lock) state.Agents = _state.GetValueOrDefault(machine.Id)?.Agents ?? state.Agents;
        return state;
    }

    // The agents with their ids, reading an id file only for an agent not seen at that home (a rename moves the home).
    private async Task<Dictionary<string, Known>> AgentsOf(StoreMachine machine, CancellationToken ct)
    {
        Dictionary<string, Known> before;
        lock (_lock) before = _state.GetValueOrDefault(machine.Id)?.Agents ?? [];
        var result = new Dictionary<string, Known>(StringComparer.Ordinal);
        foreach (var agent in await machine.Files.AgentsAsync(ct).ConfigureAwait(false) ?? [])
        {
            if (before.TryGetValue(agent.Profile, out var known) && known.Home == agent.Home && known.Id is not null) { result[agent.Profile] = known; continue; }
            result[agent.Profile] = new Known(agent.Home, await AgentIdFile.ReadAsync(machine.Files, agent.Home, ct).ConfigureAwait(false));
        }
        return result;
    }

    // ---- changing ----

    /// <summary>A folder named <paramref name="name"/> at the end, with a new id.</summary>
    public async Task<FolderResult> CreateAsync(string machineId, string name, CancellationToken ct = default)
    {
        var id = (newId ?? (() => Guid.NewGuid().ToString("D")))();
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
        var agent = RefOf(machineId, profile);
        if (folderId is not null && agent.Id is null && await EnsureIdAsync(machineId, profile, ct).ConfigureAwait(false) is { } id) agent = agent with { Id = id };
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

    private AgentRef RefOf(string machineId, string profile)
    {
        lock (_lock) return new AgentRef(_state.TryGetValue(machineId, out var s) && s.Agents.TryGetValue(profile, out var k) ? k.Id : null, profile);
    }

    private async Task<string?> EnsureIdAsync(string machineId, string profile, CancellationToken ct)
    {
        var machine = machines().FirstOrDefault(m => m.Id == machineId && m.Online);
        if (machine is null) return null;
        try
        {
            var agents = await machine.Files.AgentsAsync(ct).ConfigureAwait(false);
            if (agents?.FirstOrDefault(a => a.Profile == profile) is not { } agent) return null;
            var (id, _) = await AgentIdFile.EnsureAsync(machine.Files, agent.Home, ct: ct).ConfigureAwait(false);
            if (id is not null)
                lock (_lock)
                    if (_state.TryGetValue(machineId, out var s)) s.Agents[profile] = new Known(agent.Home, id);
            return id;
        }
        catch (MachineFilesException) { return null; }
    }

    /// <summary>Reads the file, applies <paramref name="operation"/> and writes if the file is as it was read; else reads and applies
    /// again. Returns why it didn't happen, or null.</summary>
    private async Task<string?> ApplyAsync(string machineId, Func<FolderDoc, FolderDoc> operation, CancellationToken ct)
    {
        try
        {
            for (var attempt = 0; attempt < Tries; attempt++)
            {
                var machine = machines().FirstOrDefault(m => m.Id == machineId);
                if (machine is not { Online: true }) return "That machine is offline.";
                var files = machine.Files;
                var home = await files.HomeAsync(ct).ConfigureAwait(false);
                var path = PathOn(home);
                var seen = await files.StatAsync(path, ct).ConfigureAwait(false);
                var text = seen is null ? null : await files.ReadTextAsync(path, ct).ConfigureAwait(false);
                if (FolderDoc.Parse(text) is not { } doc) return "This machine's folders file isn't one Mercury can change.";
                var next = operation(doc);
                if (next.ToText() == doc.ToText()) { Adopt(machineId, doc); return null; }
                if (seen is null) await files.MkdirAsync(StorePaths.Root(home), ct).ConfigureAwait(false);
                // Nothing in the files API compares and writes in one step, so the stamp is checked just before the write.
                if ((await files.StatAsync(path, ct).ConfigureAwait(false))?.Stamp != seen?.Stamp) continue;
                await files.WriteTextAsync(path, next.ToText(), ct).ConfigureAwait(false);
                Adopt(machineId, next);
                return null;
            }
            return "The folders changed on another computer while saving. Try again.";
        }
        catch (MachineFilesException e) { return e.Message; }
    }

    private void Adopt(string machineId, FolderDoc doc)
    {
        bool changed;
        lock (_lock)
        {
            var state = _state.TryGetValue(machineId, out var s) ? s : _state[machineId] = new MachineState();
            changed = !state.Readable || state.Doc.ToText() != doc.ToText();
            (state.Readable, state.Doc) = (true, doc);
        }
        if (changed) Changed?.Invoke();
    }
}
