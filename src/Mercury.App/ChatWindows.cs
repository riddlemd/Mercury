using Mercury.Core;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;
using Mercury.Core.Sessions;
using Mercury.Core.Shell;
using Mercury.Core.Tabs;
using Microsoft.Extensions.DependencyInjection;
using Riftway;
using Riftway.Blazor;

namespace Mercury.App;

/// <summary>Which kind of window a page is in: the main one, or a chat opened in a window of its own.</summary>
public sealed record WindowRole(bool Detached);

/// <summary>A <c>--capture</c> run only looks: a probe pressing Enter in the user's real chat must never send it.</summary>
public sealed record CaptureRun(bool Active);

/// <summary>
/// Chats opened in windows of their own ("New window" in the chat actions menu). Each window gets a service
/// container that shares the app's singletons but holds its own <see cref="TabStore"/> and role, so the same
/// <see cref="App"/> page and chat view serve it, without the panel and tab bar. A chat is in one place at a
/// time: opening it in a window moves it out of the main window's tabs, and opening it again focuses that window.
/// </summary>
public sealed class ChatWindows(IServiceProvider root, TabStore mainTabs, ChatHub hub, bool headless)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<SessionRef, (BrowserWindow Window, TabStore Tabs, Mercury.Core.Preview.PreviewPaneState Pane)> _open = [];

    /// <summary>Raised when a chat moves into or out of a window of its own.</summary>
    public event Action? Changed;

    public bool IsOpen(SessionRef session) { lock (_lock) return _open.ContainsKey(session); }

    /// <summary>Brings the chat's own window forward; false when it has none.</summary>
    public bool TryFocus(SessionRef session)
    {
        BrowserWindow? window;
        lock (_lock) window = _open.TryGetValue(session, out var entry) ? entry.Window : null;
        if (window is null) return false;
        if (!headless) window.Show();
        window.Focus();
        return true;
    }

    /// <summary>The chat window holding <paramref name="tabId"/>, with its tabs; null when no window of its own has it.</summary>
    public (BrowserWindow Window, TabStore Tabs, ChatTab Tab)? FindTab(Guid tabId)
    {
        lock (_lock)
            foreach (var entry in _open.Values)
                if (entry.Tabs.Find(tabId) is { } tab) return (entry.Window, entry.Tabs, tab);
        return null;
    }

    /// <summary>The tabs of the chat window <paramref name="window"/>; null for any other window.</summary>
    public TabStore? TabsOf(BaseWindow window)
    {
        lock (_lock) return _open.Values.FirstOrDefault(e => ReferenceEquals(e.Window, window)).Tabs;
    }

    /// <summary>⌘W in a chat's own window closes that window; false when the main window is the focused one.</summary>
    public bool CloseFocused()
    {
        BrowserWindow? focused;
        lock (_lock) focused = _open.Values.Select(e => e.Window).FirstOrDefault(w => w.IsFocused);
        focused?.Close();
        return focused is not null;
    }

    /// <summary>⌥⌘P in a chat's own window folds or opens that window's preview pane; false when the main window is the focused one.</summary>
    public bool TogglePreviewFocused()
    {
        Mercury.Core.Preview.PreviewPaneState? pane;
        lock (_lock) pane = _open.Values.FirstOrDefault(e => e.Window.IsFocused).Pane;
        pane?.Toggle();
        return pane is not null;
    }

    public BrowserWindow Open(SessionRef session, string title)
    {
        lock (_lock)
            if (_open.TryGetValue(session, out var existing))
            {
                existing.Window.Focus();
                return existing.Window;
            }
        if (mainTabs.FindBySession(session) is { } tab) mainTabs.Close(tab.Id);

        var tabs = new TabStore();
        tabs.OpenSession(session, title);
        // A window of its own has its own preview pane, folded until something opens in it (its width is not saved).
        var pane = new Mercury.Core.Preview.PreviewPaneState(root.GetRequiredService<ShellLayoutStore>().Layout.PreviewWidth);
        var previewHost = new PreviewHost(pane, tabs, hub, root.GetRequiredService<GatewayPool>());
        var services = new ServiceCollection();
        services.AddRiftwayBlazor();
        services.AddSingleton(tabs);
        services.AddSingleton(new WindowRole(Detached: true));
        services.AddSingleton(root.GetRequiredService<CaptureRun>());
        services.AddSingleton(this);
        services.AddSingleton(root.GetRequiredService<ShellLayoutStore>());
        services.AddSingleton(root.GetRequiredService<GatewayService>());
        services.AddSingleton(root.GetRequiredService<ChatsService>());
        services.AddSingleton(root.GetRequiredService<GatewayPool>());
        services.AddSingleton(root.GetRequiredService<UsageMonitor>());
        // TabHost injects it; without it the window renders empty.
        services.AddSingleton(root.GetRequiredService<MercuryPluginService>());
        // A gated chat's card opens the Updates window in this window, so it has its own open state over the same machines.
        services.AddSingleton(UpdatesWindows.For(root.GetRequiredService<MercuryPluginService>(), root.GetRequiredService<GatewayPool>()));
        services.AddSingleton(root.GetRequiredService<Mercury.Core.Agents.AgentsPageState>());
        services.AddSingleton(root.GetRequiredService<AgentFolderService>());
        // App.razor's AttentionReveal injects it; without it the window renders empty.
        services.AddSingleton(root.GetRequiredService<AttentionService>());
        services.AddSingleton(root.GetRequiredService<ScheduleResultsService>());
        services.AddSingleton(hub);
        services.AddSingleton(pane);
        services.AddSingleton(previewHost);
        services.AddSingleton(root.GetRequiredService<PreviewLoader>());
        services.AddSingleton(root.GetRequiredService<RemoteFiles>());
        var provider = services.BuildServiceProvider();
        hub.Attach(tabs);

        var window = new BrowserWindow(new BrowserWindowOptions
        {
            Width = 960, Height = 820, MinWidth = 480, MinHeight = 360, Title = $"{Mercury.Core.Sessions.BotChat.TabTooltip(title, root.GetRequiredService<GatewayPool>().AgentLabel(session))} — {AppInfo.Name}", Icon = AppIcon.Png,
            TitleBarStyle = TitleBarStyle.HiddenInset, AutoHideMenuBar = true, TitleBarOverlay = WindowCaption.Overlay(headless), BackgroundColor = "#0d1117", Show = !headless,
            WebPreferences = headless ? new WebPreferences { Offscreen = new OffscreenOptions { DeviceScaleFactor = 2 } } : new WebPreferences(),
        });
        WindowCaption.FollowTheme(window, headless);
        lock (_lock) _open[session] = (window, tabs, pane);
        window.Closed += (_, _) =>
        {
            lock (_lock) _open.Remove(session);
            hub.Detach(tabs);
            previewHost.Dispose();
            Changed?.Invoke();
            _ = provider.DisposeAsync().AsTask();
        };
        window.LoadBlazor<App>(provider);
        if (!headless) EditContextMenu.Install(window);
        Changed?.Invoke();
        return window;
    }
}
