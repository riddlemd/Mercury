using Mercury.Core.Peers;

namespace Mercury.Core.Agents.Folders;

/// <summary>Keeps the folders in step with what happens to agents: a finished create goes into the folder it was asked for (by id; a
/// folder gone meanwhile leaves the agent loose), a renamed agent keeps its place, a deleted one leaves.</summary>
public sealed class AgentFolderFollow : IDisposable
{
    private readonly AgentsPageState _page;
    private readonly AgentFolderStore _store;
    private readonly Lock _lock = new();
    private readonly List<Task> _running = [];

    public AgentFolderFollow(AgentsPageState page, AgentFolderStore store)
    {
        (_page, _store) = (page, store);
        page.Created += OnCreated;
        page.Renamed += OnRenamed;
        page.Deleted += OnDeleted;
    }

    public async Task OnCreatedAsync(AgentCreation creation)
    {
        if (creation.FolderId is not { } folder) return;
        var error = await _store.MoveAsync(creation.Gateway, creation.Name, folder).ConfigureAwait(false);
        if (error is not null) PeerLog.Write("agent-folders", $"couldn't put {creation.Name} in its folder: {error}");
    }

    private void OnCreated(AgentCreation creation) => Track(OnCreatedAsync(creation));

    private void OnRenamed(string gateway, string from, string to) => Track(Log(_store.AgentRenamedAsync(gateway, from, to), "follow a rename"));

    private void OnDeleted(string gateway, string profile) => Track(Log(_store.AgentDeletedAsync(gateway, profile), "drop a deleted agent"));

    private static async Task Log(Task<string?> work, string what)
    {
        if (await work.ConfigureAwait(false) is { } error) PeerLog.Write("agent-folders", $"couldn't {what}: {error}");
    }

    private void Track(Task task)
    {
        lock (_lock) { _running.RemoveAll(t => t.IsCompleted); _running.Add(task); }
    }

    /// <summary>Waits for the changes started so far (tests and shutdown).</summary>
    public Task WhenIdleAsync()
    {
        lock (_lock) return Task.WhenAll(_running.ToArray());
    }

    public void Dispose()
    {
        _page.Created -= OnCreated;
        _page.Renamed -= OnRenamed;
        _page.Deleted -= OnDeleted;
    }
}
