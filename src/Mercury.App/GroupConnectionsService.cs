using System.Net.NetworkInformation;
using System.Net.Sockets;
using Mercury.Core;
using Mercury.Core.Gateway;
using Mercury.Core.Groups;
using Mercury.Core.Peers;
using Mercury.Core.Shell;

namespace Mercury.App;

/// <summary>Where the Connections section reads and writes: the machines Mercury is connected to (or, in the self-check,
/// memory machines).</summary>
public interface IPeerWorld
{
    /// <summary>The group's machines when this world decides them (the self-check); null derives them from the members.</summary>
    IReadOnlyList<PeerMachine>? Machines(GroupState group) => null;

    IPeerMachineApi? Api(string hostId);

    /// <summary>Keeps Mercury's own socket to the machine out of a gateway restart until the returned hold is disposed (null: nothing to hold).</summary>
    IDisposable? HoldReconnect(string hostId) => null;

    bool Online(string hostId);

    /// <summary>The address to use when a machine's api_server listens everywhere or nothing says.</summary>
    string? FallbackHost(string hostId);

    IPeerProbe Probe { get; }
}

/// <summary>The real machines: each host's dashboard REST client (<see cref="Mercury.Core.Sessions.ChatsService.Rest"/>).</summary>
public sealed class PoolPeerWorld(GatewayPool pool) : IPeerWorld
{
    private readonly HttpPeerProbe _probe = new();

    public IPeerProbe Probe => _probe;

    public IPeerMachineApi? Api(string hostId)
    {
        if (pool.Find(hostId) is not { Chats: { Rest: { } http } chats } host) return null;
        Func<string, string?> homeOf = host.IsLocal ? profile => chats.Catalog?.Find(profile)?.Profile.Home : _ => null;
        return new DashboardPeerApi(http, homeOf);
    }

    public IDisposable? HoldReconnect(string hostId) => pool.Find(hostId)?.Service?.HoldReconnect("restart");

    public bool Online(string hostId) => pool.Find(hostId) is { } h && h.Service?.State == GatewayState.Connected && h.Chats?.Rest is not null;

    public string? FallbackHost(string hostId) => pool.Find(hostId) switch
    {
        { IsLocal: true } => TailnetAddress(),
        { Service.Target: GatewayTarget.Remote remote } => TailnetOf(remote.BaseUrl.Host) ?? remote.BaseUrl.Host,
        _ => null,
    };

    /// <summary>A machine's registry host as a tailnet address: itself when it is one, else the tailnet address its name resolves to.</summary>
    internal static string? TailnetOf(string host)
    {
        if (PeerNames.IsTailnet(host)) return host;
        if (System.Net.IPAddress.TryParse(host, out _)) return null;
        try { return System.Net.Dns.GetHostAddresses(host).Select(a => a.ToString()).FirstOrDefault(PeerNames.IsTailnet); }
        catch (Exception e) when (e is SocketException or ArgumentException) { return null; }
    }

    /// <summary>This Mac's tailnet IPv4 (Tailscale's 100.64.0.0/10 range), the address other machines reach it at.</summary>
    internal static string? TailnetAddress()
    {
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up))
                foreach (var a in nic.GetIPProperties().UnicastAddresses)
                {
                    if (a.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var b = a.Address.GetAddressBytes();
                    if (b[0] == 100 && (b[1] & 0xC0) == 64) return a.Address.ToString();
                }
        }
        catch (NetworkInformationException) { }
        return null;
    }
}

/// <summary>A group's Connections as the section draws it.</summary>
public sealed record ConnectionsState(IReadOnlyList<PeerMachine> Machines, IReadOnlyList<string> Unplaced, PeerPlan Plan, bool Reading, bool Read,
    bool Confirming, IReadOnlyList<PeerProgress>? Run, PeerRunResult? Result, string? Problem, IReadOnlyDictionary<string, PeerTestResult> Tests,
    IReadOnlySet<string> Testing, string? Unlinking)
{
    public static ConnectionsState Empty { get; } = new([], [], PeerPlan.Empty, false, false, false, null, null, null,
        new Dictionary<string, PeerTestResult>(), new HashSet<string>(), null);

    public bool Running => Run is not null && Result is null;

    public static string LinkKey(string from, string to) => $"{from}>{to}";
}

/// <summary>
/// Peer links between a group's machines (<c>docs/peer-links-protocol.md</c>): reads each machine when the section shows
/// (and when a machine comes or goes, never on a timer), plans, links after an in-page confirm, unlinks and tests one
/// direction. Keys never leave the executor's run.
/// </summary>
public sealed class GroupConnectionsService
{
    /// <summary>The self-check's memory machines; null uses the real ones.</summary>
    internal static IPeerWorld? CheckWorld { get; set; }

    private readonly IPeerWorld _real;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, ConnectionsState> _states = [];
    private readonly Dictionary<string, Dictionary<string, MachinePeerState>> _read = [];
    private readonly Dictionary<string, HashSet<(string, string)>> _refused = [];
    private readonly Dictionary<string, string> _signatures = [];

    private readonly ShellLayoutStore _layout;
    private readonly GatewayHealthService _health;

    public GroupConnectionsService(GatewayPool pool, ShellLayoutStore layout, GatewayHealthService health)
    {
        _real = new PoolPeerWorld(pool);
        _layout = layout;
        _health = health;
    }

    /// <summary>The group's per-machine cards (empty until its machines are read), with each machine's gateway health beside its links.</summary>
    public IReadOnlyList<ConnectionCard> Cards(string groupKey)
    {
        var state = Get(groupKey);
        Dictionary<string, MachinePeerState>? read;
        lock (_lock) read = _read.GetValueOrDefault(groupKey);
        if (!state.Read || read is null) return [];
        return ConnectionCards.Build(state.Plan, read, state.Machines.ToDictionary(m => m.HostId, m => _health.HealthOf(m.HostId)));
    }

    /// <summary>How linking opens a machine and restarts its gateway (Settings › Collab Groups).</summary>
    public PeerSettings Settings => _layout.Layout.Collab.Peers;

    private IPeerWorld World => CheckWorld ?? _real;

    /// <summary>Raised on any thread when a group's connections changed.</summary>
    public event Action? Changed;

    /// <summary>The composer's hint asked for a group's Connections section.</summary>
    public event Action<string>? ShowRequested;

    public void RequestShow(string groupKey) => ShowRequested?.Invoke(groupKey);

    public ConnectionsState Get(string groupKey) { lock (_lock) return _states.GetValueOrDefault(groupKey) ?? ConnectionsState.Empty; }

    /// <summary>Whether this member's machine is linked to every other machine of the group (true while unknown, offline or alone).</summary>
    public bool MemberLinked(string groupKey, MemberView member) => member.HostId is not { } host || Get(groupKey).Plan.IsLinked(host);

    private void Set(string key, Func<ConnectionsState, ConnectionsState> change)
    {
        lock (_lock) _states[key] = change(_states.GetValueOrDefault(key) ?? ConnectionsState.Empty);
        Changed?.Invoke();
    }

    /// <summary>The group's machines: members grouped by the host they resolved to; those Mercury can't place are listed apart.</summary>
    public (IReadOnlyList<PeerMachine> Machines, IReadOnlyList<string> Unplaced) MachinesOf(GroupState group)
    {
        if (World.Machines(group) is { } fixedMachines) return (fixedMachines, []);
        var machines = new List<PeerMachine>();
        var unplaced = new List<string>();
        foreach (var view in group.Members.Where(m => m.HostId is null))
            unplaced.Add($"{view.Member.Label}: machine '{view.Member.Machine}' isn't in Mercury, so it can't be linked from here");
        foreach (var host in group.Members.Where(m => m.HostId is not null).GroupBy(m => m.HostId!))
        {
            var members = host.Select(v => v.Member).ToList();
            var label = members.Select(m => m.Machine.Trim()).FirstOrDefault(m => m.Length > 0) ?? host.First().HostLabel ?? host.Key;
            if (PeerNames.For(members) is not { } peer)
            {
                unplaced.Add($"{label}: give its members a reach like '<machine>/{members[0].Profile}' to name its peer link");
                continue;
            }
            machines.Add(new PeerMachine(host.Key, label, peer, [.. members.Select(m => m.Profile).Distinct(StringComparer.OrdinalIgnoreCase)], host.Key == GatewayPool.LocalId));
        }
        return (machines, unplaced);
    }

    /// <summary>Reads again when the group's machines or their connections changed since the last read (or never read).</summary>
    public void Observe(GroupState group)
    {
        var (machines, _) = MachinesOf(group);
        var signature = Settings.Bind + "|" + string.Join('|', machines.Select(m => $"{m.HostId}:{m.PeerName}:{string.Join(',', m.Profiles)}:{World.Online(m.HostId)}"));
        lock (_lock)
        {
            if (_signatures.GetValueOrDefault(group.Key) == signature) return;
            _signatures[group.Key] = signature;
        }
        _ = RefreshAsync(group);
    }

    /// <summary>Reads the group's links. A read already running isn't doubled up: the newest group state is read again when it ends,
    /// so a change of machines made mid-read is never left unread.</summary>
    public Task RefreshAsync(GroupState group, CancellationToken ct = default)
    {
        LatestWins<GroupState> reads;
        lock (_lock) reads = _reads.TryGetValue(group.Key, out var known) ? known : _reads[group.Key] = new LatestWins<GroupState>(ReadOnceAsync);
        return reads.RequestAsync(group, ct);
    }

    private readonly Dictionary<string, LatestWins<GroupState>> _reads = [];

    private async Task ReadOnceAsync(GroupState group, CancellationToken ct)
    {
        var (machines, unplaced) = MachinesOf(group);
        if (Get(group.Key).Running) return;
        Set(group.Key, s => s with { Machines = machines, Unplaced = unplaced, Reading = true });
        var done = false;
        try
        {
            var states = await ReadAsync(machines, ct).ConfigureAwait(false);
            lock (_lock) _read[group.Key] = states;
            Set(group.Key, s => s with { Plan = PeerPlanner.Plan(machines, states, Refused(group.Key), Settings), Reading = false, Read = true });
            done = true;
        }
        finally
        {
            // An unexpected failure must not leave the section reading for ever.
            if (!done) Set(group.Key, s => s with { Reading = false });
        }
    }

    private async Task<Dictionary<string, MachinePeerState>> ReadAsync(IReadOnlyList<PeerMachine> machines, CancellationToken ct)
    {
        var world = World;
        var read = await Task.WhenAll(machines.Select(m =>
            PeerStateReader.ReadAsync(m, world.Api(m.HostId), world.Online(m.HostId), world.FallbackHost(m.HostId), world.Probe, ct: ct))).ConfigureAwait(false);
        return read.ToDictionary(s => s.HostId);
    }

    private HashSet<(string, string)> Refused(string key)
    {
        lock (_lock) return _refused.TryGetValue(key, out var set) ? [.. set] : [];
    }

    public void AskConfirm(string key) => Set(key, s => s with { Confirming = true, Run = null, Result = null, Problem = null });

    public void CancelConfirm(string key) => Set(key, s => s with { Confirming = false });

    public void AskUnlink(string key, string? link) => Set(key, s => s with { Unlinking = link });

    private PeerLinkExecutor Executor(string groupKey, IReadOnlyList<PeerMachine> machines)
    {
        var world = World;
        return new PeerLinkExecutor(world.Api, world.Probe, async ct =>
        {
            var states = await ReadAsync(machines, ct).ConfigureAwait(false);
            lock (_lock) _read[groupKey] = states;
            return PeerPlanner.Plan(machines, states, Refused(groupKey), Settings);
        })
        {
            HoldReconnect = world.HoldReconnect,
        };
    }

    /// <summary>Runs the confirmed plan with progress, then shows the read-back.</summary>
    public async Task LinkAsync(GroupState group, bool includeRestarts = true, CancellationToken ct = default)
    {
        var state = Get(group.Key);
        if (state.Running || state.Plan.Steps.Count == 0) return;
        // A restart the person left out of the confirm isn't run: the gateway picks the change up when it next restarts.
        var plan = includeRestarts || Settings.RestartAuto ? state.Plan : state.Plan.WithoutRestarts();
        lock (_lock) _refused.Remove(group.Key);
        var steps = plan.Steps.Select((s, i) => new PeerProgress(i, s, StepState.Pending)).ToArray();
        Set(group.Key, s => s with { Confirming = false, Run = steps, Result = null, Problem = null, Tests = new Dictionary<string, PeerTestResult>() });
        var result = await Executor(group.Key, state.Machines).LinkAsync(plan, p =>
        {
            lock (_lock) steps[p.Index] = p;
            Set(group.Key, s => s with { Run = [.. steps] });
        }, ct).ConfigureAwait(false);
        Set(group.Key, s => s with { Run = result.Steps, Result = result, Plan = result.Verified ?? s.Plan, Problem = result.Problem });
        Activity?.Invoke(group.Key, "link", result.Problem is null ? "Linked the group's machines" : $"Linking stopped: {result.Problem}");
    }

    /// <summary>A link or unlink ran for a group (key, action, detail): the group store's activity log records it.</summary>
    public static event Action<string, string, string>? Activity;

    public async Task UnlinkAsync(GroupState group, string from, string to, CancellationToken ct = default)
    {
        var state = Get(group.Key);
        if (state.Plan.Machine(from) is not { } a || state.Plan.Machine(to) is not { } b) return;
        Set(group.Key, s => s with { Unlinking = null, Problem = null });
        var result = await Executor(group.Key, state.Machines).UnlinkAsync(a, b, ct).ConfigureAwait(false);
        Set(group.Key, s => s with
        {
            Plan = result.Verified ?? s.Plan, Problem = result.Problem,
            Tests = s.Tests.Where(t => t.Key != ConnectionsState.LinkKey(from, to)).ToDictionary(),
        });
        Activity?.Invoke(group.Key, "unlink", result.Problem is null ? $"Unlinked {from} → {to}" : $"Unlinking {from} → {to} stopped: {result.Problem}");
    }

    /// <summary>Tests one direction; a refused key marks it so the plan stores the key again.</summary>
    public async Task TestAsync(GroupState group, string from, string to, CancellationToken ct = default)
    {
        var state = Get(group.Key);
        if (state.Plan.Machine(from) is not { } a || state.Plan.Machine(to) is not { } b) return;
        var link = ConnectionsState.LinkKey(from, to);
        Set(group.Key, s => s with { Testing = new HashSet<string>(s.Testing) { link } });
        var result = await Executor(group.Key, state.Machines).TestAsync(a, b, ct).ConfigureAwait(false);
        lock (_lock)
        {
            if (!_refused.TryGetValue(group.Key, out var set)) _refused[group.Key] = set = [];
            if (result.Outcome == PeerTestOutcome.KeyRefused) set.Add((from, to));
            else set.Remove((from, to));
        }
        Dictionary<string, MachinePeerState>? read;
        lock (_lock) read = _read.GetValueOrDefault(group.Key);
        Set(group.Key, s => s with
        {
            Tests = new Dictionary<string, PeerTestResult>(s.Tests) { [link] = result },
            Testing = s.Testing.Where(t => t != link).ToHashSet(),
            Plan = read is null ? s.Plan : PeerPlanner.Plan(s.Machines, read, Refused(group.Key), Settings),
        });
    }
}
