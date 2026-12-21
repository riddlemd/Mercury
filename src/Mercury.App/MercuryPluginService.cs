using Mercury.Core.Agents;
using Mercury.Core.Gateway;
using Mercury.Core.Groups.Store;
using Mercury.Core.Peers;
using Mercury.Core.Plugin;

namespace Mercury.App;

/// <summary>
/// The Mercury Hermes plugin on every machine Mercury connects to: one <see cref="MachinePlugin"/> per machine, read (its profiles'
/// installed <c>plugin.yaml</c>) once each time the machine connects; installing and updating run only from a confirm. Each machine
/// is reached over its own connection: its file API writes the files, its <c>plugins.manage</c> turns the plugin on, its
/// <c>/api/gateway/restart</c> restarts it. Rules: <c>docs/mercury-plugin.md</c>.
/// </summary>
public sealed class MercuryPluginService : IDisposable
{
    private readonly GatewayPool _pool;
    private readonly Dictionary<string, MachinePlugin> _plugins = [];
    private readonly Dictionary<string, object?> _checkedFor = [];
    private readonly Dictionary<string, PluginPhase> _phases = [];
    private readonly Lock _lock = new();

    /// <summary>The self-check's machines (fakes); null reaches each connected machine. A self-check starts with none.</summary>
    internal static Func<GatewayHost, IPluginMachine?>? CheckMachine { get; set; }

    public MercuryPluginService(GatewayPool pool)
    {
        _pool = pool;
        foreach (var host in pool.Hosts)
        {
            var plugin = new MachinePlugin(host.Id, host.Label, () => MachineFor(host));
            plugin.Changed += () => OnPluginChanged(plugin);
            _plugins[host.Id] = plugin;
            if (host.Chats is { } chats) chats.Changed += Observe;
        }
        pool.Changed += Observe;
        Observe();
    }

    /// <summary>Raised on any thread when a machine's plugin state or flow changed.</summary>
    public event Action? Changed;

    public MachinePlugin? Find(string hostId) => _plugins.GetValueOrDefault(hostId);

    /// <summary>Reads the machine's plugin again now.</summary>
    public Task RecheckAsync(string hostId) => Find(hostId)?.CheckAsync() ?? Task.CompletedTask;

    private IPluginMachine? MachineFor(GatewayHost host)
    {
        if (CheckMachine is { } check) return check(host);
        return host is { Service.State: GatewayState.Connected, Chats: { Rest: { } rest, Agents: { } agents } chats }
            ? new PoolPluginMachine(rest, agents, host.IsLocal ? profile => chats.Catalog?.Find(profile)?.Profile.Home : _ => null)
            : null;
    }

    // Once per connection (a reconnect makes a new agents client): the read is a GET per profile, never a write.
    private void Observe()
    {
        if (CheckMachine is not null) return;
        foreach (var host in _pool.Hosts)
        {
            var key = host is { Service.State: GatewayState.Connected } ? host.Chats?.Agents : null;
            lock (_lock)
            {
                if (ReferenceEquals(_checkedFor.GetValueOrDefault(host.Id), key)) continue;
                _checkedFor[host.Id] = key;
            }
            if (key is not null && Find(host.Id) is { } plugin) _ = plugin.CheckAsync();
        }
    }

    private void OnPluginChanged(MachinePlugin plugin)
    {
        bool moved;
        lock (_lock)
        {
            moved = _phases.GetValueOrDefault(plugin.Id) != plugin.Phase;
            _phases[plugin.Id] = plugin.Phase;
        }
        if (moved)
            PeerLog.Write(plugin.Label, $"mercury-plugin {plugin.Phase.ToString().ToLowerInvariant()} state={plugin.State} installed={plugin.Installed ?? "-"} bundled={plugin.Bundled}"
                + (plugin.Phase == PluginPhase.Done ? $" written={string.Join(",", plugin.Written)} restart={plugin.RestartNeeded}" : "")
                + (plugin.Error is { } e ? $" error={e}" : ""));
        Changed?.Invoke();
    }

    public void Dispose()
    {
        _pool.Changed -= Observe;
        foreach (var host in _pool.Hosts)
            if (host.Chats is { } chats) chats.Changed -= Observe;
    }

    /// <summary>One connected machine: its agents (profiles and homes), files, plugin switch and gateway restart.</summary>
    private sealed class PoolPluginMachine(IRestClient rest, AgentsClient agents, Func<string, string?> homeOf) : IPluginMachine
    {
        public IMachineFiles Files { get; } = new RestMachineFiles(rest);

        public async Task<IReadOnlyList<PluginProfile>> ProfilesAsync(CancellationToken ct) =>
            [.. (await agents.ListAsync(ct).ConfigureAwait(false)).Agents.Where(a => !string.IsNullOrWhiteSpace(a.Path)).Select(a => new PluginProfile(a.Name, a.Path))];

        public Task<bool> EnableAsync(string profile, CancellationToken ct) => agents.SetPluginAsync(profile, MercuryPluginPackage.Key, true, ct);

        public Task RestartAsync(CancellationToken ct) => new DashboardPeerApi(rest, homeOf).RestartGatewayAsync(ct);
    }
}
