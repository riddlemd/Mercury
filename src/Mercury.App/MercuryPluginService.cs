using Mercury.Core.Agents;
using Mercury.Core.Gateway;
using Mercury.Core.Gateway.Health;
using Mercury.Core.Groups.Store;
using Mercury.Core.Peers;
using Mercury.Core.Plugin;

namespace Mercury.App;

/// <summary>
/// The Mercury Hermes plugin on every machine Mercury connects to, which Mercury requires: one <see cref="MachinePlugin"/> per machine,
/// read (each agent's installed <c>plugin.yaml</c> and Hermes's switch for it) each time the machine connects and whenever its agent list
/// changes. A machine whose agents lack a current, turned-on copy is gated (<see cref="Blocks"/>): its chats show the setup card and get
/// no sessions. Installing and updating run only from a confirm, over the machine's own connection: its file API writes the files, its
/// <c>plugins.manage</c> turns the plugin on, its <c>/api/gateway/restart</c> restarts it. Rules: <c>docs/mercury-plugin.md</c>.
/// </summary>
public sealed class MercuryPluginService : IDisposable
{
    private readonly GatewayPool _pool;
    private readonly Dictionary<string, MachinePlugin> _plugins = [];
    private readonly Dictionary<string, (object? Connection, string Agents)> _checkedFor = [];
    private readonly Dictionary<string, (PluginPhase Phase, PluginGate Gate)> _seen = [];
    private readonly Lock _lock = new();

    /// <summary>The self-check's machines (fakes); null reaches each connected machine.</summary>
    internal static Func<GatewayHost, IPluginMachine?>? CheckMachine { get; set; }

    private readonly PluginReadyMemory _ready;

    public MercuryPluginService(GatewayPool pool, PluginReadyMemory? ready = null)
    {
        _pool = pool;
        _ready = ready ?? new PluginReadyMemory(null);
        foreach (var host in pool.Hosts)
        {
            var plugin = new MachinePlugin(host.Id, host.Label, () => MachineFor(host), connected: () => host.Service?.State == GatewayState.Connected);
            plugin.Note += line => PeerLog.Write(host.Label, "mercury-plugin " + line);
            plugin.Remember(_ready.WasReady(host.Id, plugin.Bundled));
            plugin.Changed += () => OnPluginChanged(plugin);
            _plugins[host.Id] = plugin;
            // A remote's chat changes already reach pool.Changed; only this device's don't.
            if (host.IsLocal && host.Chats is { } chats) chats.Changed += Observe;
        }
        pool.Changed += Observe;
        Observe();
    }

    /// <summary>Raised on any thread when a machine's plugin state or flow changed.</summary>
    public event Action? Changed;

    /// <summary>Raised when a machine's gate opens (the plugin is ready there): its chats may follow the connection again.</summary>
    public event Action<string>? GateOpened;

    public MachinePlugin? Find(string hostId) => _plugins.GetValueOrDefault(hostId);

    /// <summary>The machine is gated: connected, and not known to have a current, turned-on copy for every agent.</summary>
    public bool Blocks(string hostId) => Find(hostId) is { Gate: not PluginGate.Open };

    /// <summary>Reads the machine's plugin again now.</summary>
    public Task RecheckAsync(string hostId) => Find(hostId)?.CheckAsync() ?? Task.CompletedTask;

    /// <summary>Self-check only: forget what was read and read again (a fake machine was swapped in).</summary>
    internal Task ResetAsync(string hostId)
    {
        if (Find(hostId) is not { } plugin) return Task.CompletedTask;
        plugin.Forget();
        return plugin.CheckAsync();
    }

    private IPluginMachine? MachineFor(GatewayHost host)
    {
        if (CheckMachine is { } check) return check(host);
        return host is { Service.State: GatewayState.Connected, Chats: { Rest: { } rest, Agents: { } agents } chats }
            ? new PoolPluginMachine(rest, agents, host.IsLocal ? profile => chats.Catalog?.Find(profile)?.Profile.Home : _ => null)
            : null;
    }

    // Read again on each connection (a reconnect makes a new agents client) and when the agents Mercury shows change: GETs only.
    private void Observe()
    {
        foreach (var host in _pool.Hosts)
        {
            var connection = host is { Service.State: GatewayState.Connected } ? host.Chats?.Agents : null;
            var agents = string.Join(",", (host.Chats?.Catalog?.Profiles.Select(p => p.Profile.Name) ?? []).Order(StringComparer.Ordinal));
            bool fresh;
            lock (_lock)
            {
                var had = _checkedFor.GetValueOrDefault(host.Id);
                if (ReferenceEquals(had.Connection, connection) && had.Agents == agents) continue;
                fresh = !ReferenceEquals(had.Connection, connection);
                _checkedFor[host.Id] = (connection, agents);
            }
            if (Find(host.Id) is not { } plugin) continue;
            if (fresh) plugin.Forget();
            if (connection is not null) _ = plugin.CheckAsync();
        }
    }

    private void OnPluginChanged(MachinePlugin plugin)
    {
        // Remember ready machines for the next start; a read that found a gap forgets them (a timeout proves nothing either way).
        if (plugin.Settled == PluginState.Current) _ready.Mark(plugin.Id, plugin.Bundled);
        else if (plugin.Settled is PluginState.NotInstalled or PluginState.Outdated or PluginState.TurnedOff) _ready.Clear(plugin.Id);
        (PluginPhase Phase, PluginGate Gate) was;
        var now = (plugin.Phase, plugin.Gate);
        lock (_lock)
        {
            was = _seen.GetValueOrDefault(plugin.Id);
            _seen[plugin.Id] = now;
        }
        if (was.Phase != now.Phase)
            PeerLog.Write(plugin.Label, $"mercury-plugin {plugin.Phase.ToString().ToLowerInvariant()} state={plugin.State} installed={plugin.Installed ?? "-"} bundled={plugin.Bundled}"
                + (plugin.Phase == PluginPhase.Done ? $" written={string.Join(",", plugin.Written)} restart={plugin.RestartNeeded}" : "")
                + (plugin.Error is { } e ? $" error={e}" : ""));
        if (was.Gate != now.Gate)
            PeerLog.Write(plugin.Label, $"mercury-plugin gate={now.Gate.ToString().ToLowerInvariant()} state={plugin.State}"
                + (now.Gate == PluginGate.Blocked ? $" missing={string.Join(",", plugin.Pending.Select(c => $"{c.Profile}:{c.GapFor(plugin.Bundled)}"))}" : ""));
        Changed?.Invoke();
        if (was.Gate != PluginGate.Open && now.Gate == PluginGate.Open) GateOpened?.Invoke(plugin.Id);
    }

    public void Dispose()
    {
        _pool.Changed -= Observe;
        foreach (var host in _pool.Hosts)
            if (host.IsLocal && host.Chats is { } chats) chats.Changed -= Observe;
    }

    /// <summary>One connected machine: its agents (profiles and homes), files, plugin switch and gateway restart.</summary>
    private sealed class PoolPluginMachine(IRestClient rest, AgentsClient agents, Func<string, string?> homeOf) : IPluginMachine
    {
        public IMachineFiles Files { get; } = new RestMachineFiles(rest);

        public async Task<IReadOnlyList<PluginProfile>> ProfilesAsync(CancellationToken ct) =>
            [.. (await agents.ListAsync(ct).ConfigureAwait(false)).Agents.Where(a => !string.IsNullOrWhiteSpace(a.Path)).Select(a => new PluginProfile(a.Name, a.Path))];

        public async Task<bool> IsOnAsync(string profile, CancellationToken ct) =>
            (await agents.PluginsAsync(profile, ct).ConfigureAwait(false)).Any(r => r.Enabled && (r.Key == MercuryPluginPackage.Key || r.Name == MercuryPluginPackage.Key));

        public Task<bool> EnableAsync(string profile, CancellationToken ct) => agents.SetPluginAsync(profile, MercuryPluginPackage.Key, true, ct);

        public Task<GatewayFacts> GatewayAsync(CancellationToken ct) => new GatewayFactsReader(rest, () => homeOf("default")).ReadAsync(ct);

        public Task RestartAsync(CancellationToken ct) => new DashboardPeerApi(rest, homeOf).RestartGatewayAsync(ct);
    }
}
