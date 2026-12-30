using Mercury.Core.Agents;
using Mercury.Core.Agents.Folders;
using Mercury.Core.Gateway;
using Mercury.Core.Groups.Store;
using Mercury.Core.Peers;

namespace Mercury.App;

/// <summary>
/// Agent folders for the window: the per-machine folders files (<see cref="AgentFolderStore"/>) over every connected machine, read on
/// the group store's own cadence (every pass and soon after a machine connects) and right after Mercury's own writes, and kept
/// in step with agent creates, renames and deletes. Its machines are the real connected ones even under a self-check, which
/// swaps the group store's machines for fakes. Rules: <c>docs/group-store-protocol.md</c> § Agent folders.
/// </summary>
public sealed class AgentFolderService : IDisposable
{
    private readonly GatewayPool _pool;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, (IRestClient Client, RestMachineFiles Files)> _files = [];
    private readonly GroupStoreService _groupStore;

    public AgentFolderService(GatewayPool pool, AgentsPageState page, GroupStoreService groupStore)
    {
        (_pool, _groupStore) = (pool, groupStore);
        Store = new AgentFolderStore(Machines);
        Follow = new AgentFolderFollow(page, Store);
        Store.Changed += () => Changed?.Invoke();
        groupStore.AfterRefresh = RefreshAsync;
    }

    public AgentFolderStore Store { get; }

    public AgentFolderFollow Follow { get; }

    /// <summary>Raised on any thread when what a machine shows changed.</summary>
    public event Action? Changed;

    private IReadOnlyList<StoreMachine> Machines()
    {
        var list = new List<StoreMachine>();
        foreach (var host in _pool.Hosts)
        {
            var rest = host.Chats?.Rest;
            var online = rest is not null && host.Service?.State == GatewayState.Connected;
            IMachineFiles files = rest is null ? new MemoryMachineFiles("/") { Offline = true } : FilesFor(host.Id, rest);
            list.Add(new StoreMachine(host.Id, host.Label, GroupsService.FileMachine(host), host.IsLocal, online, files));
        }
        return list;
    }

    private RestMachineFiles FilesFor(string hostId, IRestClient rest)
    {
        lock (_lock)
        {
            if (_files.TryGetValue(hostId, out var known) && ReferenceEquals(known.Client, rest)) return known.Files;
            var files = new RestMachineFiles(rest);
            _files[hostId] = (rest, files);
            return files;
        }
    }

    /// <summary>A change failed: its action and the plain reason (also in the log). The chats panel shows it until dismissed.</summary>
    public event Action<string>? Failed;

    /// <summary>Runs a change; a refusal or error is logged with the action, raised as <see cref="Failed"/> and returned.</summary>
    public async Task<string?> RunAsync(string action, Func<AgentFolderStore, Task<string?>> change)
    {
        string? error;
        try { error = await change(Store).ConfigureAwait(false); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            PeerLog.Write("agent-folders", $"{action} failed: {e.GetType().Name}: {e.Message}");
            error = "Couldn't change the folders on that machine.";
        }
        if (error is not null)
        {
            PeerLog.Write("agent-folders", $"{action}: {error}");
            Failed?.Invoke(error);
        }
        else _ = RefreshAsync();
        return error;
    }

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        try { await Store.RefreshAsync(ct).ConfigureAwait(false); }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            PeerLog.Write("agent-folders", $"refresh failed: {e.GetType().Name}: {e.Message}");
        }
    }

    public void Dispose()
    {
        Follow.Dispose();
        if (_groupStore.AfterRefresh == (Func<CancellationToken, Task>)RefreshAsync) _groupStore.AfterRefresh = null;
    }
}
