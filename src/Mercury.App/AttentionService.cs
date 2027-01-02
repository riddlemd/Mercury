using System.Collections.Concurrent;
using Mercury.Core.Attention;
using Mercury.Core.Chat;
using Mercury.Core.CommandCenter;
using Mercury.Core.Gateway;
using Mercury.Core.Schedules;
using Mercury.Core.Sessions;
using Mercury.Core.Shell;
using Mercury.Core.Tabs;
using Riftway;
using Riftway.Cef;

namespace Mercury.App;

/// <summary>
/// Gets the person's attention when a chat needs them while its window is in the background (docs/notifications.md):
/// the chats' signals go through <see cref="AttentionCenter"/>, which decides; this class finds the chat's window and
/// brings the chat forward when its notice is clicked. Quiet runs (headless, self-check, capture) never reach the OS
/// (<see cref="SilentNotifier"/>, no flash).
/// </summary>
public sealed class AttentionService : IDisposable
{
    private readonly ChatHub _hub;
    private readonly TabStore _mainTabs;
    private readonly ChatWindows _windows;
    private readonly GatewayPool _pool;
    private readonly bool _quiet;
    private readonly ShellLayoutStore _layout;
    private readonly ScheduleResultsService? _results;
    private readonly WaitingWatch _waiting = new();
    private readonly ConcurrentDictionary<BaseWindow, IAttentionWindow> _adapters = new(ReferenceEqualityComparer.Instance);
    private readonly ConcurrentDictionary<string, ChatsService> _watched = new();
    private BrowserWindow? _main;
    private IAttentionNotifier _notifier;
    private Func<BaseWindow, IAttentionWindow>? _windowFor;

    public AttentionService(ChatHub hub, TabStore mainTabs, ChatWindows windows, GatewayPool pool, ShellLayoutStore layout, IAttentionNotifier notifier, bool quiet,
        ScheduleResultsService? results = null)
    {
        (_hub, _mainTabs, _windows, _pool, _layout, _notifier, _quiet, _results) = (hub, mainTabs, windows, pool, layout, notifier, quiet, results);
        Center = NewCenter();
        _hub.NeedsUser += OnNeedsUser;
        if (_results is not null) _results.Arrived += OnResults;
        _mainTabs.Changed += OnMainTabs;
        _pool.Changed += WatchMachines;
        WatchMachines();
    }

    public AttentionCenter Center { get; private set; }

    /// <summary>Whether this computer shows OS notifications; when it doesn't, Mercury still flashes or bounces.</summary>
    public bool NotificationsSupported => _notifier.IsSupported;

    /// <summary>A clicked notice asks the window holding this tab to show the chat's pending card.</summary>
    public event Action<Guid>? Reveal;

    /// <summary>Leaves the page on screen before a notice's click shows another (the Agents page asks first when a draft is
    /// unsaved); null leaves at once.</summary>
    public Func<Action, bool>? Leave { get; set; }

    public void AttachMain(BrowserWindow window) => _main = window;

    /// <summary>Self-check only: a recording notifier and stand-in windows, so the run never posts a real notification
    /// or bounces the Dock. Returns the notifier it replaced, for the step to put back with null windows.</summary>
    internal IAttentionNotifier UseForCheck(IAttentionNotifier notifier, Func<BaseWindow, IAttentionWindow>? windows)
    {
        var before = _notifier;
        _notifier = notifier;
        _windowFor = windows;
        _adapters.Clear();
        Center = NewCenter();
        return before;
    }

    private AttentionCenter NewCenter() => new(new Indirect(this), () => _layout.Layout.Notifications);

    private void OnNeedsUser(Guid tabId, AttentionSignal signal)
    {
        try
        {
            if (Locate(tabId) is not var (window, store, tab)) return;
            var agent = tab.Session is { } chat ? _pool.DistinctAgentLabel(chat) : tab.Profile;
            var key = KeyOf(tab);
            Center.Raise(new AttentionRequest(key, agent, signal, Adapter(window), () => OpenTab(window, store, tabId)));
        }
        catch (Exception e)
        {
            Mercury.Core.Peers.PeerLog.Write("attention", $"notify failed: {e.GetType().Name}: {e.Message}");
        }
    }

    private (BaseWindow Window, TabStore Store, ChatTab Tab)? Locate(Guid tabId)
    {
        if (_mainTabs.Find(tabId) is { } tab) return _main is { } main ? (main, _mainTabs, tab) : null;
        return _windows.FindTab(tabId) is var (window, store, detached) ? (window, store, detached) : null;
    }

    private IAttentionWindow Adapter(BaseWindow window) => _adapters.GetOrAdd(window, w =>
    {
        var adapter = _windowFor?.Invoke(w) ?? new RiftwayAttentionWindow(w, _quiet);
        w.Focused += (_, _) =>
        {
            Center.WindowFocused(adapter);
            SeenIn(w);
        };
        w.Closed += (_, _) => { Center.WindowClosed(adapter); _adapters.TryRemove(w, out _); };
        return adapter;
    });

    private static string KeyOf(ChatTab tab) => tab.Session is { } s ? $"{s.Gateway}/{s.Profile}/{s.SessionId}" : tab.Id.ToString();

    // The chat in front of a window the person is in has been seen: its notice goes from the OS list.
    private void SeenIn(BaseWindow window)
    {
        var store = ReferenceEquals(window, _main) ? _mainTabs : _windows.TabsOf(window);
        if (store?.Active is { } tab) Center.Viewed(KeyOf(tab));
    }

    private void OnMainTabs()
    {
        if (_main is { IsDestroyed: false } main && _adapters.TryGetValue(main, out var adapter) && adapter.IsFocused) SeenIn(main);
    }

    /// <summary>Self-check only: the stand-in for this window, as a focus would reach it.</summary>
    internal IAttentionWindow? AdapterOf(BaseWindow window) => _adapters.GetValueOrDefault(window);

    // Clicked: the chat's window first, then its tab, then its pending card (the window's page does the last step).
    private void OpenTab(BaseWindow window, TabStore store, Guid tabId)
    {
        CefThread.RunOnUi(() =>
        {
            if (window.IsDestroyed) return;
            if (!_quiet) window.Show();
            window.Focus();
        });
        store.Activate(tabId);
        Reveal?.Invoke(tabId);
    }

    // ---- followed chats with no tab: their machine's status list (docs/notifications.md § Followed chats) ----

    private void WatchMachines()
    {
        foreach (var host in _pool.Hosts)
            if (host.Chats is { } chats && _watched.TryAdd(host.Id, chats))
                chats.Changed += () => OnListing(host.Id, chats);
    }

    private void OnListing(string gateway, ChatsService chats)
    {
        try
        {
            if (chats.Catalog is not { } catalog) return;
            var rows = catalog.Profiles.SelectMany(p => p.Rows.Select(r => (Row: r, Chat: new SessionRef(p.Profile.Name, r.Id, gateway), Status: p.StatusOf(r.Id)))).ToList();
            foreach (var chat in _waiting.Update(gateway, rows.Select(r => (r.Chat, r.Status))))
            {
                // An open chat speaks for itself through its own live events, with the approval or question in them.
                if (_mainTabs.FindBySession(chat) is not null || _windows.IsOpen(chat) || _main is not { } main) continue;
                var title = rows.First(r => r.Chat == chat).Row.Title ?? "";
                Center.Raise(new AttentionRequest($"{chat.Gateway}/{chat.Profile}/{chat.SessionId}", _pool.DistinctAgentLabel(chat),
                    new AttentionSignal(AttentionKind.Waiting, title), Adapter(main), () => OpenFollowed(main, chat, title)));
            }
        }
        catch (Exception e)
        {
            Mercury.Core.Peers.PeerLog.Write("attention", $"followed check failed: {e.GetType().Name}: {e.Message}");
        }
    }

    private void OpenFollowed(BaseWindow main, SessionRef chat, string title)
    {
        var tab = ChatOpening.Open(_mainTabs, _windows.TryFocus, chat, title.Length > 0 ? title : chat.SessionId);
        if (tab is null) return;
        OpenTab(main, _mainTabs, tab.Id);
    }

    // ---- scheduled-run results filed into an agent's Inbox (docs/schedule-results.md) ----

    // One notice per agent and listing: a single result opens its run as a chat, several open the Scheduled jobs page.
    private void OnResults(string gateway, string agent, IReadOnlyList<ScheduleResult> fresh)
    {
        try
        {
            if (_main is not { } main || fresh.Count == 0) return;
            var first = new SessionRef(agent, fresh[0].SessionId, gateway);
            var key = fresh.Count == 1 ? $"{gateway}/{agent}/{fresh[0].SessionId}" : $"results:{gateway}/{agent}";
            Action open = fresh.Count == 1 ? () => OpenResult(main, first, fresh[0].DisplayName) : () => OpenSchedules(main);
            Center.Raise(new AttentionRequest(key, _pool.DistinctAgentLabel(first), new AttentionSignal(AttentionKind.Result, ScheduleResultWording.NoticeText(fresh)),
                Adapter(main), open));
        }
        catch (Exception e)
        {
            Mercury.Core.Peers.PeerLog.Write("attention", $"result notice failed: {e.GetType().Name}: {e.Message}");
        }
    }

    private void OpenResult(BaseWindow main, SessionRef chat, string title) => ShowSection(ShellSection.Chats, () =>
    {
        var tab = ChatOpening.Open(_mainTabs, _windows.TryFocus, chat, title);
        _ = MarkReadAsync(chat);
        if (tab is not null) OpenTab(main, _mainTabs, tab.Id);
    });

    private void OpenSchedules(BaseWindow main) => ShowSection(ShellSection.Schedules, () => CefThread.RunOnUi(() =>
    {
        if (main.IsDestroyed) return;
        if (!_quiet) main.Show();
        main.Focus();
    }));

    private void ShowSection(ShellSection section, Action then)
    {
        void Go()
        {
            _layout.Update(l => l.Section == section ? l : l with { Section = section, ChatsCollapsed = section == ShellSection.Chats ? false : l.ChatsCollapsed });
            then();
        }
        if (Leave is { } leave) leave(Go); else Go();
    }

    // Opening the run is reading it; said to its machine so the unread mark goes everywhere.
    private async Task MarkReadAsync(SessionRef chat)
    {
        if (_results is null) return;
        try { await _results.MarkAsync(chat.Gateway, chat.Profile, chat.SessionId, read: true).ConfigureAwait(false); }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException) { }
    }

    public void Dispose()
    {
        _hub.NeedsUser -= OnNeedsUser;
        if (_results is not null) _results.Arrived -= OnResults;
        _mainTabs.Changed -= OnMainTabs;
        _pool.Changed -= WatchMachines;
    }

    // The center keeps one notifier for its life; the self-check swaps what this points at.
    private sealed class Indirect(AttentionService owner) : IAttentionNotifier
    {
        public bool IsSupported => owner._notifier.IsSupported;
        public IShownNotice? Show(AttentionNotice notice, Action clicked) => owner._notifier.Show(notice, clicked);
    }
}

/// <summary>A Mercury window's taskbar flash (Windows, Linux) or lasting Dock bounce (macOS); never in a headless run.</summary>
internal sealed class RiftwayAttentionWindow(BaseWindow window, bool headless) : IAttentionWindow
{
    // FlashFrame on macOS bounces the Dock once, which is easy to miss; a critical bounce lasts until Mercury is active.
    private readonly DockAttention? _dock = OperatingSystem.IsMacOS() && RiftwayApp.Current is { } app
        ? new DockAttention(() => app.Dock.Bounce(DockBounceType.Critical), app.Dock.CancelBounce)
        : null;

    public bool IsFocused => !window.IsDestroyed && window.IsFocused;

    public void Flash(bool on)
    {
        if (headless) return;
        // Bounce waits on the UI thread, so it runs there rather than blocking a gateway thread.
        if (_dock is { } dock) CefThread.RunOnUi(() => dock.Flash(on));
        else if (!window.IsDestroyed) window.FlashFrame(on);
    }
}

/// <summary>OS notifications through Riftway's <see cref="Notification"/> (a toast on Windows, Notification Center on
/// macOS, the session bus on Linux), made and shown on the UI thread as Riftway requires.</summary>
internal sealed class RiftwayNotifier : IAttentionNotifier
{
    private bool? _supported;

    public bool IsSupported => _supported ??= CefThread.InvokeOnUi(Notification.IsSupported);

    public IShownNotice? Show(AttentionNotice notice, Action clicked)
    {
        var shown = new Shown();
        CefThread.RunOnUi(() =>
        {
            var n = new Notification { Title = notice.Title, Body = notice.Body, Silent = notice.Silent, Icon = File.Exists(AppIcon.Png) ? AppIcon.Png : null };
            n.Click += (_, _) => clicked();
            n.Failed += (_, error) => Mercury.Core.Peers.PeerLog.Write("attention", $"notification failed: {error}");
            shown.Set(n);
            n.Show();
        });
        return shown;
    }

    private sealed class Shown : IShownNotice
    {
        private readonly Lock _lock = new();
        private Notification? _notification;
        private bool _closed;

        public void Set(Notification n)
        {
            lock (_lock) { if (!_closed) { _notification = n; return; } }
            n.Close();
        }

        public void Close()
        {
            Notification? n;
            lock (_lock) { _closed = true; n = _notification; }
            if (n is not null) CefThread.RunOnUi(n.Close);
        }
    }
}

/// <summary>Headless runs: notifications look supported (Settings shows no warning) but nothing reaches the OS.</summary>
internal sealed class SilentNotifier : IAttentionNotifier
{
    public bool IsSupported => true;
    public IShownNotice? Show(AttentionNotice notice, Action clicked) => null;
}
