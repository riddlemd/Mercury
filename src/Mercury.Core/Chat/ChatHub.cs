using System.Collections.Concurrent;
using Mercury.Core.Gateway;
using Mercury.Core.Tabs;

namespace Mercury.Core.Chat;

/// <summary>
/// Every open tab's <see cref="ChatSession"/>. Sessions open lazily (the first time their tab is shown) and stay open
/// while the tab does, so switching back never reloads. Gateway events are routed by session id, never by which tab
/// is active, so a background tab keeps streaming. A closed tab detaches its subscription.
/// </summary>
public sealed class ChatHub : IDisposable
{
    /// <summary>The profile a session needs no selector for: the one the gateway ticket was minted for.</summary>
    public const string LaunchProfile = "default";

    private readonly GatewayService _gateway;
    private readonly TabStore _tabs;
    // The main window's tabs, then each detached window's; a tab id is unique across all of them.
    private readonly List<TabStore> _stores;
    private readonly Lock _storesLock = new();
    private readonly bool _hiddenSessions;
    private readonly ConcurrentDictionary<Guid, ChatSession> _byTab = new();
    private GatewayChannel? _channel;
    private readonly ConcurrentQueue<SessionRef> _hiddenCreated = new();

    /// <summary>The hidden chats this hub created (self-check runs only), so the run can delete what it made.</summary>
    public IReadOnlyList<SessionRef> HiddenCreated => [.. _hiddenCreated];

    public ChatHub(GatewayService gateway, TabStore tabs, bool hiddenSessions = false)
    {
        _gateway = gateway;
        _tabs = tabs;
        _stores = [tabs];
        _hiddenSessions = hiddenSessions;
        _tabs.Changed += OnTabsChanged;
        _gateway.Changed += OnGatewayChanged;
        OnGatewayChanged();
    }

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

    public bool Connected => _channel is not null && _gateway.State == GatewayState.Connected;

    /// <summary>The tab's session, created (not yet opened) on first ask; null until the gateway is connected.</summary>
    public ChatSession? Get(Guid tabId)
    {
        if (_byTab.TryGetValue(tabId, out var existing)) return existing;
        if (_channel is not { } channel || FindTab(tabId) is not var (store, tab)) return null;
        var session = new ChatSession(channel, tab.Profile, tab.Session?.SessionId, tab.Profile == LaunchProfile, _hiddenSessions);
        if (!_byTab.TryAdd(tabId, session)) return _byTab[tabId];
        session.Created += storedId =>
        {
            var created = new SessionRef(tab.Profile, storedId);
            if (_hiddenSessions) _hiddenCreated.Enqueue(created);
            store.BindSession(tabId, created);
        };
        SessionReady?.Invoke(tabId);
        return session;
    }

    /// <summary>The tab was shown: make sure its transcript is loaded and it is attached.</summary>
    public void EnsureOpen(Guid tabId)
    {
        if (Get(tabId) is { } session) _ = session.OpenAsync();
    }

    private void OnGatewayChanged()
    {
        if (_gateway.State != GatewayState.Connected || _gateway.Channel is not { } channel || ReferenceEquals(channel, _channel)) return;
        _channel = channel;
        channel.EventReceived += Route;
        channel.ServerRequestReceived = Claim;
        foreach (var store in Stores)
        {
            if (store.ActiveId is { } active) EnsureOpen(active);
            foreach (var tab in store.Tabs) SessionReady?.Invoke(tab.Id);
        }
    }

    private void Route(GatewayEvent e)
    {
        if (string.IsNullOrEmpty(e.SessionId)) return;
        foreach (var session in _byTab.Values)
            if (session.RuntimeId == e.SessionId || session.RuntimeId is null && session.StoredId == e.SessionId)
                session.HandleEvent(e);
    }

    // A prompt frame goes to the open tab showing its session; with none, the channel declines it so another
    // window (or the gateway's own fallback) answers instead of the agent waiting on a card nobody sees.
    private bool Claim(GatewayServerRequest request)
    {
        if (request.SessionId is not { Length: > 0 } id) return false;
        foreach (var session in _byTab.Values)
            if ((session.RuntimeId == id || session.RuntimeId is null && session.StoredId == id) && session.ClaimRequest(request))
                return true;
        return false;
    }

    private void OnTabsChanged()
    {
        var open = Stores.SelectMany(s => s.Tabs).Select(t => t.Id).ToHashSet();
        foreach (var (tabId, session) in _byTab)
        {
            if (open.Contains(tabId)) continue;
            if (_byTab.TryRemove(tabId, out _)) _ = session.DetachAsync();
        }
    }

    public void Dispose()
    {
        foreach (var store in Stores) store.Changed -= OnTabsChanged;
        _gateway.Changed -= OnGatewayChanged;
        if (_channel is not null)
        {
            _channel.EventReceived -= Route;
            if (_channel.ServerRequestReceived == Claim) _channel.ServerRequestReceived = null;
        }
    }
}
