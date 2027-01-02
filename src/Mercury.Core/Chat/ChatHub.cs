using System.Collections.Concurrent;
using Mercury.Core.Gateway;
using Mercury.Core.Tabs;

namespace Mercury.Core.Chat;

/// <summary>
/// Every open tab's <see cref="ChatSession"/>. Sessions open lazily (the first time their tab is shown) and stay open
/// while the tab does, so switching back never reloads. Each tab belongs to one gateway (this device or a remote);
/// a gateway's events are routed by session id to its own tabs only, never by which tab is active, so a background
/// tab keeps streaming. A closed tab detaches its subscription.
/// </summary>
public sealed class ChatHub : IDisposable
{
    /// <summary>The profile a session needs no selector for: the one the gateway ticket was minted for.</summary>
    public const string LaunchProfile = "default";

    private readonly TabStore _tabs;
    // The main window's tabs, then each detached window's; a tab id is unique across all of them.
    private readonly List<TabStore> _stores;
    private readonly Lock _storesLock = new();
    private readonly bool _hiddenSessions;
    private readonly ConcurrentDictionary<Guid, (ChatSession Session, string Gateway)> _byTab = new();
    private readonly ConcurrentDictionary<string, GatewayService> _gateways = new();
    private readonly ConcurrentDictionary<string, GatewayChannel> _channels = new();
    private readonly ConcurrentDictionary<string, Action> _gatewayHandlers = new();
    private readonly ConcurrentDictionary<GatewayChannel, (Action<GatewayEvent> Route, Func<GatewayServerRequest, bool> Claim)> _channelHandlers = new();
    private readonly ConcurrentQueue<SessionRef> _hiddenCreated = new();
    // One owner prompt history per machine, shared by all its chats (it follows the machine's connection itself).
    private readonly ConcurrentDictionary<string, SharedPromptHistory> _sharedHistory = new();

    /// <summary>The hidden chats this hub created (self-check runs only), so the run can delete what it made.</summary>
    public IReadOnlyList<SessionRef> HiddenCreated => [.. _hiddenCreated];

    public ChatHub(GatewayService gateway, TabStore tabs, bool hiddenSessions = false)
    {
        _tabs = tabs;
        _stores = [tabs];
        _hiddenSessions = hiddenSessions;
        _tabs.Changed += OnTabsChanged;
        AddGateway(GatewayPool.LocalId, gateway);
    }

    /// <summary>Serves tabs of another gateway (a remote) from <paramref name="gateway"/>'s connection.</summary>
    public void AddGateway(string id, GatewayService gateway)
    {
        if (!_gateways.TryAdd(id, gateway)) return;
        Action handler = () => OnGatewayChanged(id, gateway);
        _gatewayHandlers[id] = handler;
        gateway.Changed += handler;
        gateway.ReplayCursors = () => CursorsFor(id);
        handler();
    }

    /// <summary>An open tab's chat needs the person (approval, question, finished, failed); raised off the session lock.</summary>
    public event Action<Guid, Mercury.Core.Attention.AttentionSignal>? NeedsUser;

    /// <summary>Raised when a tab's session object appears (a view waiting for it re-renders).</summary>
    public event Action<Guid>? SessionReady;

    /// <summary>A detached window's tabs: their sessions are served like the main window's.</summary>
    public void Attach(TabStore store)
    {
        lock (_storesLock) { if (_stores.Contains(store)) return; _stores.Add(store); }
        store.Changed += OnTabsChanged;
        foreach (var tab in store.Tabs) SessionReady?.Invoke(tab.Id);
    }

    /// <summary>The detached window closed: its sessions detach.</summary>
    public void Detach(TabStore store)
    {
        if (ReferenceEquals(store, _tabs)) return;
        lock (_storesLock) if (!_stores.Remove(store)) return;
        store.Changed -= OnTabsChanged;
        OnTabsChanged();
    }

    private TabStore[] Stores { get { lock (_storesLock) return [.. _stores]; } }

    private (TabStore Store, ChatTab Tab)? FindTab(Guid tabId)
    {
        foreach (var store in Stores)
            if (store.Find(tabId) is { } tab) return (store, tab);
        return null;
    }

    /// <summary>This device's gateway is connected.</summary>
    public bool Connected => IsConnected(GatewayPool.LocalId);

    public bool IsConnected(string gateway) =>
        _channels.ContainsKey(gateway) && _gateways.TryGetValue(gateway, out var g) && g.State == GatewayState.Connected;

    /// <summary>The gateway serving <paramref name="gateway"/>'s tabs, if Mercury knows it.</summary>
    public GatewayService? GatewayFor(string gateway) => _gateways.GetValueOrDefault(gateway);

    /// <summary>Machines whose chats must not get sessions (the Mercury plugin gate); their tabs wait until <see cref="Reopen"/>.</summary>
    public Func<string, bool>? Blocked { get; set; }

    /// <summary>The gate on <paramref name="gateway"/> opened: its chats follow the connection again (the same steps a new
    /// connection takes, skipped while the gate was shut).</summary>
    public void Reopen(string gateway)
    {
        if (Blocked?.Invoke(gateway) == true || !_channels.TryGetValue(gateway, out var channel)) return;
        Follow(gateway, channel);
    }

    private void Follow(string id, GatewayChannel channel, GatewayHello? hello = null)
    {
        // Open tabs follow the connection: sends go out on it, and each chat resumes its gateway session (catching up
        // from its hello window when the connection opened with one).
        foreach (var (_, entry) in _byTab)
            if (entry.Gateway == id && entry.Session.Rebind(channel, hello)) _ = entry.Session.OpenAsync();
        // The hello's open requests are the frames the gateway still waits on, redelivered once: routed like a live
        // frame to the tab showing the session (a card already shown is not added twice). One nobody claims is left
        // alone, not declined: declining would refuse a question another window may still answer.
        if (hello is not null)
            foreach (var request in hello.OpenRequests) Claim(id, request);
        foreach (var store in Stores)
        {
            if (store.Active is { } active && active.Gateway == id) EnsureOpen(active.Id);
            foreach (var tab in store.Tabs.Where(t => t.Gateway == id)) SessionReady?.Invoke(tab.Id);
        }
    }

    /// <summary>The tab's session, created (not yet opened) on first ask; null until its gateway is connected, and while it is gated.</summary>
    public ChatSession? Get(Guid tabId)
    {
        if (_byTab.TryGetValue(tabId, out var existing)) return existing.Session;
        if (FindTab(tabId) is not var (store, tab) || tab.Group is not null || Blocked?.Invoke(tab.Gateway) == true || !_channels.TryGetValue(tab.Gateway, out var channel)) return null;
        var session = new ChatSession(channel, tab.Profile, tab.Session?.SessionId, tab.Profile == LaunchProfile, _hiddenSessions)
        {
            GatewayReadsLocalFiles = tab.Gateway == GatewayPool.LocalId,
            TraceTag = $"{tabId}@{tab.Gateway}",
            SharedHistory = _sharedHistory.GetOrAdd(tab.Gateway, _ => new SharedPromptHistory()),
        };
        if (!_byTab.TryAdd(tabId, (session, tab.Gateway))) return _byTab[tabId].Session;
        if (tab.Session is { } listed && Listing?.Invoke(listed) is { } row) session.ApplyListing(row);
        session.Changed += _ => NoteSubagents(tabId, session);
        session.NeedsUser += signal => NeedsUser?.Invoke(tabId, signal);
        session.Created += storedId =>
        {
            var created = new SessionRef(tab.Profile, storedId, tab.Gateway);
            if (_hiddenSessions) _hiddenCreated.Enqueue(created);
            ChatTrace.Write("bind", session.TraceTag, tab.Profile, storedId, session.RuntimeId, null);
            store.BindSession(tabId, created);
        };
        SessionReady?.Invoke(tabId);
        return session;
    }

    /// <summary>Finds a chat's row in its machine's chats panel listing (source, origin, last model); set by the app.</summary>
    public Func<SessionRef, Mercury.Core.Sessions.SessionRow?>? Listing { get; set; }

    /// <summary><paramref name="gateway"/>'s listing changed: every open chat of that machine takes its fresh row.</summary>
    public void ListingChanged(string gateway)
    {
        if (Listing is not { } find) return;
        foreach (var (tabId, entry) in _byTab)
            if (entry.Gateway == gateway && FindTab(tabId) is var (_, tab) && tab.Session is { } s && find(s) is { } row)
                entry.Session.ApplyListing(row);
    }

    /// <summary>The tab was shown: make sure its transcript is loaded and it is attached.</summary>
    public void EnsureOpen(Guid tabId)
    {
        if (Get(tabId) is { } session) _ = session.OpenAsync();
    }

    private readonly ConcurrentDictionary<Guid, bool> _subagentsWorking = new();

    /// <summary>Raised when an open chat's off-turn work (children, background processes) starts or all finishes: the chats
    /// panel shows such a chat as working though its own turn is over (the gateway's live list knows only turns).</summary>
    public event Action? SubagentsChanged;

    private void NoteSubagents(Guid tabId, ChatSession session)
    {
        var working = session.OffTurnWorking;
        if (_subagentsWorking.TryGetValue(tabId, out var was) && was == working) return;
        _subagentsWorking[tabId] = working;
        SubagentsChanged?.Invoke();
    }

    /// <summary>How many open chats on <paramref name="gateway"/> are working: a turn, or subagents or background processes after it.</summary>
    public int WorkingOn(string gateway) => _byTab.Values.Count(e => e.Gateway == gateway && e.Session.Busy);

    /// <summary>The open chats with a child or a background process still working.</summary>
    public IReadOnlySet<SessionRef> WithSubagentsWorking()
    {
        var refs = new HashSet<SessionRef>();
        foreach (var (tabId, entry) in _byTab)
            if (entry.Session.OffTurnWorking && FindTab(tabId) is var (_, tab) && tab.Session is { } s) refs.Add(s);
        return refs;
    }

    /// <summary>Drops the tab's session and loads it afresh from the gateway, as the tab menu's Reload does.
    /// Only the view is replaced: a running turn goes on, and the new session picks it up.</summary>
    public async Task ReloadAsync(Guid tabId)
    {
        if (!_byTab.TryRemove(tabId, out var old)) { EnsureOpen(tabId); return; }
        // Detached first, so the old subscription never outlives the new one on the gateway.
        await old.Session.DetachAsync().ConfigureAwait(false);
        EnsureOpen(tabId);
    }

    /// <summary>The machine's name for the composer's reconnecting note; set by the app (the pool knows the labels).</summary>
    public Func<string, string?>? MachineLabel { get; set; }

    // While a machine's connection is down its open chats hold their sends and say why.
    private void NoteConnection(string id, GatewayService gateway)
    {
        var label = MachineLabel?.Invoke(id) ?? gateway.TargetLabel;
        var note = gateway.AuthRejected ? $"{label} refused the session token." : $"Reconnecting to {label}…";
        foreach (var (_, entry) in _byTab)
            if (entry.Gateway == id) entry.Session.SetConnectionNote(note);
    }

    // The open chats' cursors for a reconnect's client.hello, the tab on screen first (the gateway spends the replay
    // budget in this order). Two tabs on one session send its lower cursor: each fences what it already applied.
    private IReadOnlyList<ReplayCursor> CursorsFor(string gateway)
    {
        if (Blocked?.Invoke(gateway) == true) return [];
        var shown = Stores.Select(s => s.Active?.Id).OfType<Guid>().ToHashSet();
        return [.. _byTab
            .Where(e => e.Value.Gateway == gateway)
            .OrderByDescending(e => shown.Contains(e.Key))
            .Select(e => e.Value.Session.ReconnectCursor())
            .OfType<ReplayCursor>()
            .GroupBy(c => c.SessionId)
            .Select(g => g.MinBy(c => c.LastSeq)!)];
    }

    private void OnGatewayChanged(string id, GatewayService gateway)
    {
        if (gateway.State != GatewayState.Connected || gateway.Channel is not { } channel)
        {
            if (_channels.ContainsKey(id)) NoteConnection(id, gateway);
            return;
        }
        if (_channels.TryGetValue(id, out var current) && ReferenceEquals(current, channel)) return;
        if (current is not null && _channelHandlers.TryRemove(current, out var old))
        {
            current.EventReceived -= old.Route;
            if (current.ServerRequestReceived == old.Claim) current.ServerRequestReceived = null;
        }
        _channels[id] = channel;
        Action<GatewayEvent> route = e => Route(id, e);
        Func<GatewayServerRequest, bool> claim = r => Claim(id, r);
        _channelHandlers[channel] = (route, claim);
        channel.EventReceived += route;
        channel.ServerRequestReceived = claim;
        // Taken once, here: a gated machine's chats reopen in full later (Reopen), never from a stale hello.
        var hello = channel.TakeHello();
        // A gated machine's chats stay as they are until its gate opens (Reopen).
        if (Blocked?.Invoke(id) == true) return;
        Follow(id, channel, hello);
    }

    private void Route(string gateway, GatewayEvent e)
    {
        if (string.IsNullOrEmpty(e.SessionId)) return;
        foreach (var (session, owner) in _byTab.Values)
            if (owner == gateway && (session.RuntimeId == e.SessionId || session.RuntimeId is null && session.StoredId == e.SessionId))
                session.HandleEvent(e);
    }

    // A prompt frame goes to the open tab showing its session; with none, the channel declines it so another
    // window (or the gateway's own fallback) answers instead of the agent waiting on a card nobody sees.
    private bool Claim(string gateway, GatewayServerRequest request)
    {
        if (request.SessionId is not { Length: > 0 } id) return false;
        foreach (var (session, owner) in _byTab.Values)
            if (owner == gateway && (session.RuntimeId == id || session.RuntimeId is null && session.StoredId == id) && session.ClaimRequest(request))
                return true;
        return false;
    }

    private void OnTabsChanged()
    {
        var open = Stores.SelectMany(s => s.Tabs).Select(t => t.Id).ToHashSet();
        foreach (var (tabId, entry) in _byTab)
        {
            if (open.Contains(tabId)) continue;
            if (_byTab.TryRemove(tabId, out _)) _ = entry.Session.DetachAsync();
            if (_subagentsWorking.TryRemove(tabId, out var working) && working) SubagentsChanged?.Invoke();
        }
    }

    public void Dispose()
    {
        foreach (var store in Stores) store.Changed -= OnTabsChanged;
        foreach (var (id, handler) in _gatewayHandlers)
            if (_gateways.TryGetValue(id, out var gateway)) { gateway.Changed -= handler; gateway.ReplayCursors = null; }
        foreach (var (channel, handlers) in _channelHandlers)
        {
            channel.EventReceived -= handlers.Route;
            if (channel.ServerRequestReceived == handlers.Claim) channel.ServerRequestReceived = null;
        }
    }
}
