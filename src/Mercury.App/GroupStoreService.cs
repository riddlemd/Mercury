using Mercury.Core;
using Mercury.Core.Gateway;
using Mercury.Core.Groups;
using Mercury.Core.Groups.Store;
using Mercury.Core.Peers;
using Mercury.Core.Shell;

namespace Mercury.App;

/// <summary>
/// The group store for the window: one <see cref="HermesGroupStore"/> over every machine Mercury is connected to (each one's
/// dashboard file API through the REST client Mercury already holds), a sync loop (every <see cref="Interval"/>, and soon after a
/// machine connects), the shared Collab settings, and this Mercury's identity. Store groups reach the rest of the app as
/// <see cref="GroupEntry"/> rows with no local path. Rules: <c>docs/collab-groups.md</c> § Group store.
/// </summary>
public sealed class GroupStoreService : IDisposable
{
    private readonly GatewayPool _pool;
    private readonly ShellLayoutStore _layout;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, (IRestClient Client, RestMachineFiles Files)> _files = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _nudge = new(0, 1);
    private InstanceIdentity? _identity;
    private int _settingsRev;
    private CollabDefaults _syncedCollab;
    private bool _applyingSettings;

    private readonly GroupsLoadState _load = new(DateTimeOffset.Now, LoadGiveUp);

    /// <summary>How long the list may say "Loading…" when no machine comes online.</summary>
    public static TimeSpan LoadGiveUp { get; set; } = TimeSpan.FromSeconds(90);

    /// <summary>True until the first read with a machine online (or the give-up time), while no group is shown yet.</summary>
    public bool Loading(bool anyGroups) { lock (_lock) return _load.Loading(DateTimeOffset.Now, anyGroups); }

    /// <summary>How often the store is read again.</summary>
    public static TimeSpan Interval { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>The self-check's machines (in memory); null uses the connected machines.</summary>
    internal static Func<IReadOnlyList<StoreMachine>>? CheckMachines { get; set; }

    /// <summary>The self-check pauses the loop so its own steps decide when a sync tick happens.</summary>
    internal static bool Paused { get; set; }

    /// <summary>The self-check's group fixtures keep the shared Collab settings out of the store: a step that toggles a Collab setting
    /// must not be written to, or overwritten from, the stand-in machine.</summary>
    internal static bool SettingsSyncOff { get; set; }

    public GroupStoreService(GatewayPool pool, ShellLayoutStore layout)
    {
        (_pool, _layout) = (pool, layout);
        _syncedCollab = layout.Layout.Collab;
        Engine = new HermesGroupStore(Machines, () => Identity);
        Engine.Changed += () => Changed?.Invoke();
        layout.Changed += OnLayout;
        // The pool reports remotes only; This device's own connection must reach the watch too, or a Mercury with no remote
        // (or a fresh start) waits a whole Interval before its first real read.
        pool.Changed += OnMachines;
        foreach (var host in pool.Hosts)
            if (host.IsLocal && host.Service is { } local) local.Changed += OnMachines;
        _loop = new SupervisedLoop(NewLoop, _stop.Token);
        _loop.Start();
        // Repaint once the give-up time passes, so a list whose machines never came online stops saying "Loading…".
        _ = Task.Delay(LoadGiveUp, _stop.Token).ContinueWith(_ => Changed?.Invoke(), TaskContinuationOptions.OnlyOnRanToCompletion);
        _watchdog = new Timer(_ => Watch(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    public HermesGroupStore Engine { get; }

    /// <summary>Runs after every read of the store (the agent folders ride the same cadence); it handles its own failures.</summary>
    public Func<CancellationToken, Task>? AfterRefresh { get; set; }

    /// <summary>Raised on any thread when a store group, a machine's store or a conflict changed.</summary>
    public event Action? Changed;

    /// <summary>This Mercury as the store names it: <c>Mercury on &lt;this Mac&gt;</c>, with a lasting id in <c>layout.json</c>.</summary>
    public InstanceIdentity Identity
    {
        get
        {
            lock (_lock)
                return _identity ??= InstanceIdentity.Ensure(_layout, GroupsService.LocalNames.Count > 0 ? GroupMembership.ShortHost(GroupsService.LocalNames[0]) : "this Mac");
        }
    }

    /// <summary>Does the machine hold a read-only copy of every group? Set from the plugin gate: a machine whose agents have the Mercury plugin
    /// reads the copy to tell them the groups exist; without the plugin nothing there would read it.</summary>
    public Func<string, bool> CopiesWanted { get; set; } = _ => false;

    public IReadOnlyList<StoreMachine> Machines()
    {
        if (CheckMachines is { } check) return check();
        var list = new List<StoreMachine>();
        foreach (var host in _pool.Hosts)
        {
            var rest = host.Chats?.Rest;
            var online = rest is not null && host.Service?.State == GatewayState.Connected;
            IMachineFiles files = rest is null ? new MemoryMachineFiles("/") { Offline = true } : FilesFor(host.Id, rest);
            list.Add(new StoreMachine(host.Id, host.Label, GroupsService.FileMachine(host), host.IsLocal, online, files, host.IsLocal ? GroupsService.LocalNames : null) { WantsCopies = CopiesWanted(host.Id) });
        }
        return list;
    }

    // One files client per machine, made again when its REST client is (a reconnect).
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

    /// <summary>Reads the store now (and the shared settings).</summary>
    public async Task RefreshAsync()
    {
        // A dropped request can hang a read or surface as a "cancelled" error; only Mercury closing may cut a read short silently.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        deadline.CancelAfter(ReadTimeout);
        try
        {
            await Engine.RefreshAsync(deadline.Token).ConfigureAwait(false);
            // Members are followed by their permanent agent ids: ids given where missing, renamed agents re-linked (one write per group).
            await Engine.ReconcileMembersAsync(deadline.Token).ConfigureAwait(false);
            await SyncSettingsAsync(deadline.Token).ConfigureAwait(false);
            if (AfterRefresh is { } after) await after(deadline.Token).ConfigureAwait(false);
            var online = Machines().Any(m => m.Online);
            bool flipped;
            lock (_lock) flipped = _load.ReadFinished(online);
            // An empty first read changes no group, so Engine.Changed stays quiet: repaint here to drop "Loading…".
            if (flipped) Changed?.Invoke();
        }
        catch (Exception e) when (!_stop.IsCancellationRequested)
        {
            PeerLog.Write("group-store", deadline.IsCancellationRequested
                ? $"refresh timed out after {ReadTimeout.TotalSeconds:0} s"
                : $"refresh failed: {e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>How long one read of the store may take.</summary>
    public static TimeSpan ReadTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>The sync loop stopped coming round even after one restart: the groups shown may be stale until Mercury restarts.</summary>
    public bool Stalled { get; private set; }

    /// <summary>Raised when <see cref="Stalled"/> changes.</summary>
    public event Action? HealthChanged;

    private readonly StoreConnectWatch _connects = new();

    // Only a machine coming online reads the store early; a connected machine's chat-list churn waits for the next Interval.
    private void OnMachines()
    {
        if (_connects.Update(_pool.Hosts.Where(h => h.Service?.State == GatewayState.Connected).Select(h => h.Id))) Nudge();
    }

    private void Nudge()
    {
        try { _nudge.Release(); } catch (SemaphoreFullException) { }
    }

    private BackgroundLoop NewLoop()
    {
        var loop = new BackgroundLoop(async _ =>
        {
            if (Stalled) SetStalled(false);
            if (!Paused) await RefreshAsync().ConfigureAwait(false);
        }, WaitAsync);
        loop.Failed += e => PeerLog.Write("group-store", $"sync loop step failed: {e.GetType().Name}: {e.Message}");
        return loop;
    }

    // A machine connecting reads the store a moment later; otherwise every Interval.
    private async Task WaitAsync(CancellationToken ct)
    {
        if (await _nudge.WaitAsync(Interval, ct).ConfigureAwait(false)) await Task.Delay(1500, ct).ConfigureAwait(false);
    }

    private readonly SupervisedLoop _loop;
    private Timer? _watchdog;

    // The loop beats every pass; one that hasn't come round in two intervals plus a read's deadline is stuck. Start a fresh loop
    // once; if that one stalls too, say so rather than show stale groups as current.
    private void Watch()
    {
        if (_stop.IsCancellationRequested) return;
        var (action, lastBeat) = _loop.Watch(DateTimeOffset.Now, Interval * 2 + ReadTimeout + TimeSpan.FromSeconds(30), Stalled);
        switch (action)
        {
            case WatchAction.Restart:
                PeerLog.Write("group-store", $"sync loop stalled since {lastBeat.ToLocalTime():HH:mm:ss}; starting a new one");
                break;
            case WatchAction.Tell:
                PeerLog.Write("group-store", "sync loop stalled again after a restart; asking for a Mercury restart");
                SetStalled(true);
                break;
        }
    }

    private void SetStalled(bool stalled)
    {
        Stalled = stalled;
        if (!stalled) _loop.ClearRestarted();
        HealthChanged?.Invoke();
    }

    /// <summary>Self-check only: show or clear the stuck-loop notice without waiting minutes for a real stall.</summary>
    internal void SetStalledForCheck(bool stalled) => SetStalled(stalled);

    // ---- what the rest of the app sees ----

    /// <summary>Each store group as a group entry (no local path: <see cref="GroupEntry.Path"/> is empty). An entry is kept (same
    /// object) while its group's text is unchanged, so the groups service doesn't redraw on every sync tick.</summary>
    public IReadOnlyList<GroupEntry> Entries
    {
        get
        {
            var groups = Engine.Groups;
            lock (_lock)
            {
                var next = new Dictionary<string, (string Text, GroupEntry Entry)>();
                foreach (var g in groups)
                    next[g.Key] = _entries.TryGetValue(g.Key, out var known) && known.Text == g.Text ? known : (g.Text, new GroupEntry(g.Key, "", g.Group?.Name ?? g.Key, g.Group, g.Error));
                _entries.Clear();
                foreach (var (k, v) in next) _entries[k] = v;
                return [.. groups.Select(g => next[g.Key].Entry)];
            }
        }
    }

    private readonly Dictionary<string, (string Text, GroupEntry Entry)> _entries = [];

    public IReadOnlySet<string> ImportedKeys => Engine.ImportedKeys;

    /// <summary>Where a new group would live now: this machine, else the first connected one; null when none can hold a store.</summary>
    public StoreMachine? NewGroupHome => Engine.HomeForNew();

    /// <summary>Makes a new group in the store (see <see cref="HermesGroupStore.CreateNewAsync"/>).</summary>
    public async Task<NewStoreGroup> CreateGroupAsync(string name, string? goal, string? repo, CollabDefaults defaults)
    {
        var made = await Engine.CreateNewAsync(name, goal, repo, defaults, ct: _stop.Token).ConfigureAwait(false);
        PeerLog.Write(made.Home ?? "group-store", $"store-create {made.Key ?? "-"} {(made.Error is null ? "ok" : "refused: " + made.Error)}");
        return made;
    }

    public StoreGroup? Find(string key) => Engine.Groups.FirstOrDefault(g => g.Key == key);

    public bool IsStore(string key) => Find(key) is not null;

    /// <summary>Writes an edit through the group's home. Returns why it was refused, or null.</summary>
    public async Task<string?> EditAsync(string key, Func<string, string> edit, string action, string detail)
    {
        if (Find(key) is not { } g) return "This group is no longer in the store.";
        var result = await Engine.EditAsync(g.Id, edit, action, detail, _stop.Token).ConfigureAwait(false);
        PeerLog.Write(g.Home, $"store-write {g.Id} {action} {(result.Ok ? "ok" : "refused: " + result.Refusal)}");
        return result.Refusal;
    }

    public StoreConflict? Conflict(string key) => Find(key) is { } g ? Engine.Conflict(g.Id) : null;

    public Task ReloadAsync(string key) => Find(key) is { } g ? Engine.ReloadAsync(g.Id, _stop.Token) : RefreshAsync();

    public async Task<string?> MakeHomeAsync(string key, string machineId)
    {
        if (Find(key) is not { } g) return "This group is no longer in the store.";
        var result = await Engine.MakeHomeAsync(g.Id, machineId, _stop.Token).ConfigureAwait(false);
        PeerLog.Write(machineId, $"store-make-home {g.Id} {(result.Ok ? "ok" : "refused: " + result.Refusal)}");
        return result.Refusal;
    }

    public Task<IReadOnlyList<ActivityEntry>> ActivityAsync(string key) =>
        Find(key) is { } g ? Engine.ActivityAsync(g.Id, _stop.Token) : Task.FromResult<IReadOnlyList<ActivityEntry>>([]);

    /// <summary>Adds an activity line to a store group (nothing when its home is offline).</summary>
    public void Log(string key, string action, string detail)
    {
        if (Find(key) is not { } g) return;
        _ = Task.Run(async () =>
        {
            if (await Engine.LogAsync(g.Id, action, detail, _stop.Token).ConfigureAwait(false) is { } why) PeerLog.Write(g.Home, $"store-activity {g.Id} {action} not logged: {why}");
        });
    }

    /// <summary>The group's board file on a member's machine, or null when that machine's home isn't known yet.</summary>
    public string? BoardPath(string key, string? hostId) => Find(key) is { } g && hostId is not null ? Engine.BoardPath(g.Id, hostId) : null;

    /// <summary>A store group's text for the Add member run.</summary>
    public IGroupText? TextOf(string key) => Find(key) is { } ? new StoreText(this, key) : null;

    private sealed class StoreText(GroupStoreService service, string key) : IGroupText
    {
        public Task<string> ReadAsync(CancellationToken ct = default) =>
            Task.FromResult(service.Find(key)?.Text ?? throw new MachineFilesException("this group is no longer in the store"));

        public Task<string?> EditAsync(Func<string, string> edit, string action, string detail, CancellationToken ct = default) =>
            service.EditAsync(key, edit, action, detail);
    }

    // ---- shared Collab settings ----

    private async Task SyncSettingsAsync(CancellationToken ct)
    {
        if (SettingsSyncOff) return;
        // The caller's read deadline, so a hung machine can't hold the settings read past the watchdog.
        var read = await SharedSettings.LoadAsync(Machines(), ct).ConfigureAwait(false);
        if (read.Best is not { } best || best.Rev <= _settingsRev) return;
        _settingsRev = best.Rev;
        if (best.Collab == _layout.Layout.Collab) { _syncedCollab = best.Collab; return; }
        _applyingSettings = true;
        try
        {
            _syncedCollab = best.Collab;
            _layout.Update(l => l with { Collab = best.Collab });
        }
        finally { _applyingSettings = false; }
        PeerLog.Write("group-store", $"collab settings rev {best.Rev} from {read.Machine}");
    }

    // A Collab setting the person changed here goes to every machine that holds a store (none: nothing is written).
    private void OnLayout()
    {
        var collab = _layout.Layout.Collab;
        if (_applyingSettings || SettingsSyncOff || collab == _syncedCollab) return;
        _syncedCollab = collab;
        _ = Task.Run(async () =>
        {
            try
            {
                var problem = await SharedSettings.SaveAsync(Machines(), collab, _settingsRev, Identity, DateTimeOffset.UtcNow, _stop.Token).ConfigureAwait(false);
                if (problem is null) _settingsRev++;
                else PeerLog.Write("group-store", $"collab settings not shared: {problem}");
            }
            catch (Exception e) when (e is not OperationCanceledException) { PeerLog.Write("group-store", $"collab settings not shared: {e.Message}"); }
        });
    }

    public void Dispose()
    {
        _layout.Changed -= OnLayout;
        _pool.Changed -= OnMachines;
        foreach (var host in _pool.Hosts)
            if (host.IsLocal && host.Service is { } local) local.Changed -= OnMachines;
        _watchdog?.Dispose();
        _stop.Cancel();
    }
}
