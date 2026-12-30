using Mercury.Core.Agents;
using Mercury.Core.Agents.Folders;
using Mercury.Core.Gateway;
using Mercury.Core.Groups.Store;
using Mercury.Core.Peers;

namespace Mercury.App;

/// <summary>
/// Agent folders for the window: the per-machine folders files (<see cref="AgentFolderStore"/>) over every connected machine, read on
/// their own, never behind the group store's pass: at startup, when a machine connects or reconnects (only that machine), every
/// 2 minutes, and right after Mercury's own writes. The last read of each machine is shown at once from a local cache. Its machines
/// are the real connected ones even under a self-check, which swaps the group store's machines for fakes. Rules: <c>docs/group-store-protocol.md</c> § Agent folders.
/// </summary>
public sealed class AgentFolderService : IDisposable
{
    private readonly GatewayPool _pool;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, (IRestClient Client, RestMachineFiles Files)> _files = [];
    private readonly AgentFolderRefresher _refresher;
    private readonly CancellationTokenSource _stop = new();

    /// <summary>How often every machine is read again, whatever else happened.</summary>
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(2);

    public AgentFolderService(GatewayPool pool, AgentsPageState page, string? cachePath = null)
    {
        _pool = pool;
        Store = new AgentFolderStore(Machines, cache: cachePath is null ? null : new AgentFolderCache(cachePath));
        Follow = new AgentFolderFollow(page, Store);
        Store.Changed += () => Changed?.Invoke();
        _refresher = new AgentFolderRefresher(ReadAsync, AgentFolderRefresher.ConnectDebounce, _stop.Token);
        // Each machine's own connection signal: the pool's Changed does not carry this device's gateway.
        foreach (var host in _pool.Hosts) if (host.Service is { } service) service.Changed += OnConnectionChanged;
        _ = _refresher.Request();
        OnConnectionChanged(); // Machines already connected by now count as just connected.
        _ = TickAsync();
    }

    private void OnConnectionChanged() =>
        _refresher.Connections(_pool.Hosts.Where(h => h.Service?.State == GatewayState.Connected).Select(h => h.Id));

    private async Task TickAsync()
    {
        using var timer = new PeriodicTimer(Every);
        try { while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false)) _ = _refresher.Request(); }
        catch (OperationCanceledException) { }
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
        else _ = _refresher.Request();
        return error;
    }

    /// <summary>Reads the machines now (all, or the ones named); requests made while a read runs are merged into one follow-up.</summary>
    public Task RefreshAsync(IEnumerable<string>? machines = null) => _refresher.Request(machines);

    private async Task ReadAsync(IReadOnlySet<string>? only, CancellationToken ct)
    {
        try { await Store.RefreshAsync(ct, only).ConfigureAwait(false); }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            PeerLog.Write("agent-folders", $"refresh failed: {e.GetType().Name}: {e.Message}");
        }
    }

    public void Dispose()
    {
        foreach (var host in _pool.Hosts) if (host.Service is { } service) service.Changed -= OnConnectionChanged;
        _stop.Cancel();
        Follow.Dispose();
    }
}
