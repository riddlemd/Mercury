using Mercury.Core.Agents;
using Mercury.Core.Gateway;
using Mercury.Core.Gateway.Health;
using Mercury.Core.Groups.Store;
using Mercury.Core.Peers;
using Mercury.Core.Plugin;
using Mercury.Core.Shell;
using Mercury.Core.Updates;

namespace Mercury.App;

/// <summary>
/// The Mercury Hermes plugin on every machine Mercury connects to, which Mercury requires: one <see cref="MachinePlugin"/> per machine,
/// read (each agent's installed <c>plugin.yaml</c> and Hermes's switch for it) each time the machine connects and whenever its agent list
/// changes. A machine whose agents lack a current, turned-on copy is gated (<see cref="Blocks"/>): its chats show the setup card and get
/// no sessions. Installing and updating run from a confirm (one machine, or Update all), over the machine's own connection: its file
/// API writes the files, its <c>plugins.manage</c> turns the plugin on, and once its agents are idle its <c>/api/gateway/restart</c>
/// restarts it. With the opt-in automatic update (off by default) an out-of-date machine is updated the same way without asking.
/// Rules: <c>docs/mercury-plugin.md</c>.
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
    private readonly ShellLayoutStore? _layout;
    private readonly PluginAutoUpdate _auto = new();

    /// <summary>How many of Mercury's open chats on a machine are working (set by the app from the chat hub): the restart waits for them
    /// too, beside what the machine itself reports.</summary>
    public Func<string, int>? WorkingOn { get; set; }

    /// <summary>Update all across machines whose plugin is out of date.</summary>
    public PluginUpdateAll UpdateAll { get; }

    private readonly UpdateRunStore _runs;
    private readonly CancellationTokenSource _stop = new();

    /// <param name="runs">Where an Update all in flight is kept, so it can go on after Mercury restarts.</param>
    /// <param name="resume">Picks up a run the last Mercury left unfinished (the self-check turns it off to do so at a moment of its own).</param>
    public MercuryPluginService(GatewayPool pool, PluginReadyMemory? ready = null, ShellLayoutStore? layout = null, UpdateRunStore? runs = null, bool resume = true)
    {
        _pool = pool;
        _ready = ready ?? new PluginReadyMemory(null);
        _layout = layout;
        _runs = runs ?? new UpdateRunStore(null);
        UpdateAll = new PluginUpdateAll(() => All, _runs);
        UpdateAll.Changed += () => Changed?.Invoke();
        UpdateAll.Logged += (machine, line) => PeerLog.Write(machine, "mercury-plugin " + line);
        _auto.Logged += (plugin, line) => PeerLog.Write(plugin.Label, "mercury-plugin auto " + line);
        foreach (var host in pool.Hosts)
        {
            var plugin = new MachinePlugin(host.Id, host.Label, () => MachineFor(host), connected: () => host.Service?.State == GatewayState.Connected)
            {
                IsLocal = host.IsLocal,
                MercuryWork = () => WorkingOn?.Invoke(host.Id) ?? 0,
                // A restart keeps Mercury's own socket out of the gap (a connect there makes Hermes's session relay start a sessions-only gateway).
                HoldReconnect = host.Service is { } service ? () => service.HoldReconnect("restart") : null,
            };
            plugin.Note += line => PeerLog.Write(host.Label, "mercury-plugin " + line);
            plugin.Remember(_ready.WasReady(host.Id, plugin.Bundled));
            plugin.Changed += () => OnPluginChanged(plugin);
            _plugins[host.Id] = plugin;
            // A remote's chat changes already reach pool.Changed; only this device's don't.
            if (host.IsLocal && host.Chats is { } chats) chats.Changed += Observe;
        }
        pool.Changed += Observe;
        if (layout is not null) layout.Changed += OnLayout;
        _auto.Enabled = layout?.Layout.PluginAutoUpdate ?? false;
        Observe();
        if (resume) _ = ResumeAsync();
    }

    private async Task ResumeAsync()
    {
        try { await UpdateAll.ResumeAsync(_stop.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception e) { PeerLog.Write("mercury", $"mercury-plugin update-all resume failed: {e.Message}"); }
    }

    public IReadOnlyList<MachinePlugin> All { get { lock (_lock) return [.. _plugins.Values]; } }

    /// <summary>Self-check only: the pool and the saved run, to start a second service as a restarted Mercury would.</summary>
    internal (GatewayPool Pool, UpdateRunStore Runs) Restartable => (_pool, _runs);

    /// <summary>Self-check only: the automatic update's switch without touching the layout, and its machines' checks.</summary>
    internal PluginAutoUpdate Auto => _auto;

    private void OnLayout()
    {
        var on = _layout?.Layout.PluginAutoUpdate ?? false;
        if (on == _auto.Enabled) return;
        _auto.Enabled = on;
        PeerLog.Write("mercury", $"mercury-plugin auto-update {(on ? "on" : "off")}");
        // Turned on: machines already read as out of date get their update now, not at their next read.
        if (on) foreach (var plugin in All) _ = _auto.ConsiderAsync(plugin);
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

    /// <summary>Self-check only: a fake machine outside the pool, so Update all has more than one machine to cover.</summary>
    internal MachinePlugin AddCheckPlugin(string id, string label, IPluginMachine machine)
    {
        var plugin = new MachinePlugin(id, label, () => machine, connected: () => true);
        plugin.Changed += () => OnPluginChanged(plugin);
        lock (_lock) _plugins[id] = plugin;
        return plugin;
    }

    internal void RemoveCheckPlugin(string id)
    {
        lock (_lock) _plugins.Remove(id);
        Changed?.Invoke();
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
            // While that machine's restart flow runs nothing is read; the re-check is owed and runs when the flow ends.
            _ = plugin.ConnectionChanged(connection is not null, fresh);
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
        if (was.Phase != now.Phase || (plugin.Phase == PluginPhase.WaitingForIdle && plugin.Work is { } w && w.Count != _waitLogged.GetValueOrDefault(plugin.Id)))
        {
            PeerLog.Write(plugin.Label, $"mercury-plugin {plugin.Phase.ToString().ToLowerInvariant()} state={plugin.State} installed={plugin.Installed ?? "-"} bundled={plugin.Bundled}"
                + (plugin.Phase == PluginPhase.Done ? $" written={string.Join(",", plugin.Written)} restart={plugin.RestartNeeded} restarted={plugin.Restarted} plan={plugin.RestartPlan}" : "")
                + (plugin.Work is { } work ? $" running={work.Count} source={(work.FromHermes ? "hermes" : "status")}" : "")
                + (plugin.RestartNote is { } note ? $" note={note}" : "")
                + (plugin.Phase == PluginPhase.PlatformDown ? $" platform-down={PluginWording.PlatformDown(plugin)}" : "")
                + (plugin.Error is { } e ? $" error={e}" : ""));
            lock (_lock) _waitLogged[plugin.Id] = plugin.Work?.Count ?? 0;
        }
        if (was.Gate != now.Gate)
            PeerLog.Write(plugin.Label, $"mercury-plugin gate={now.Gate.ToString().ToLowerInvariant()} state={plugin.State}"
                + (now.Gate == PluginGate.Blocked ? $" missing={string.Join(",", plugin.Pending.Select(c => $"{c.Profile}:{c.GapFor(plugin.Bundled)}"))}" : ""));
        Changed?.Invoke();
        if (was.Gate != PluginGate.Open && now.Gate == PluginGate.Open) GateOpened?.Invoke(plugin.Id);
        _ = _auto.ConsiderAsync(plugin);
    }

    private readonly Dictionary<string, int> _waitLogged = [];

    public void Dispose()
    {
        // A run cut short by leaving stays saved: the next Mercury resumes it.
        _stop.Cancel();
        _pool.Changed -= Observe;
        if (_layout is not null) _layout.Changed -= OnLayout;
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

        public Task StartGatewayAsync(CancellationToken ct) => new DashboardPeerApi(rest, homeOf).StartGatewayAsync(ct);

        // An older Hermes has no work list (404): the restart then goes by the status's turn count and Mercury's own chats.
        public async Task<ActiveWork?> ActiveWorkAsync(CancellationToken ct)
        {
            try { return await new HermesUpdateClient(rest).ActiveWorkAsync(ct).ConfigureAwait(false); }
            catch (GatewayRpcException e) when (e.Code == 404) { return null; }
        }
    }
}
