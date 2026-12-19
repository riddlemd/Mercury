using Mercury.Core.Chat;
using Mercury.Core.Gateway;
using Mercury.Core.Preview;
using Mercury.Core.Sessions;
using Mercury.Core.Tabs;

namespace Mercury.App;

/// <summary>
/// One window's side of the preview pane: it hears the agent's <c>preview.open</c> / <c>preview.close</c> from the window's
/// chats, opens what a link or card on the page asks for, and clears a chat's previews when its tab closes.
/// </summary>
public sealed class PreviewHost : IDisposable
{
    private static readonly string s_home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private readonly PreviewPaneState _pane;
    private readonly TabStore _tabs;
    private readonly ChatHub _hub;
    private readonly HashSet<Guid> _attached = [];
    private readonly PreviewWatcher _watcher;
    private HashSet<Guid> _known;

    public PreviewHost(PreviewPaneState pane, TabStore tabs, ChatHub hub)
    {
        (_pane, _tabs, _hub) = (pane, tabs, hub);
        _known = [.. tabs.Tabs.Select(t => t.Id)];
        // A page or image from this Mac reloads when the file changes on disk.
        _watcher = new PreviewWatcher(pane);
        hub.SessionReady += Attach;
        tabs.Changed += OnTabsChanged;
        foreach (var id in _known) Attach(id);
    }

    private void Attach(Guid tabId)
    {
        if (_tabs.Find(tabId) is null || _hub.Get(tabId) is not { } session) return;
        lock (_attached) if (!_attached.Add(tabId)) return;
        session.PreviewRequested += e =>
        {
            // The reference client honours the agent only for a chat on screen: a background chat must not pull the pane open.
            var onScreen = _tabs.ActiveId == tabId;
            if (_tabs.Find(tabId) is { } tab)
                PreviewGatewayEvents.Apply(_pane, e, tabId, onScreen, OriginOf(tab, session), s_home);
        };
    }

    private static PreviewOrigin OriginOf(ChatTab tab, ChatSession? session) =>
        new(tab.Gateway, tab.Profile, tab.Session?.SessionId ?? session?.StoredId, session?.Cwd);

    /// <summary>Where a chat's files live, for resolving and loading what it names.</summary>
    public PreviewOrigin? OriginFor(Guid tabId) => _tabs.Find(tabId) is { } tab ? OriginOf(tab, _hub.Get(tabId)) : null;

    /// <summary>A link, card or button on the page asks to show something in the pane. Returns why it can't, or null.</summary>
    public string? OpenFromPage(string raw, Guid tabId)
    {
        if (OriginFor(tabId) is not { } origin) return "That chat isn't open any more";
        // A remote chat's files aren't on this Mac, so the folder check must not look here.
        var resolution = origin.IsLocal
            ? PreviewTargets.Resolve(raw, origin.Cwd, s_home)
            : PreviewTargets.Resolve(raw, origin.Cwd, s_home, exists: _ => false, isDirectory: _ => false);
        if (resolution.Target is not { } target) return resolution.Problem;
        _pane.Open(target, tabId, origin);
        return null;
    }

    private void OnTabsChanged()
    {
        var now = _tabs.Tabs.Select(t => t.Id).ToHashSet();
        HashSet<Guid> gone;
        lock (_attached)
        {
            gone = [.. _known.Where(id => !now.Contains(id))];
            _known = now;
        }
        foreach (var id in gone) _pane.OwnerClosed(id);
        // A tab opened later gets its session on first ask; the hub announces it, but one made before we listened is caught here.
        foreach (var id in now) Attach(id);
    }

    public void Dispose()
    {
        _hub.SessionReady -= Attach;
        _tabs.Changed -= OnTabsChanged;
        _watcher.Dispose();
    }
}

/// <summary>Reads what a preview tab shows: a file on this Mac, or one a remote machine's gateway hands over. Keeps the
/// last few answers so coming back to a chat doesn't read its files again.</summary>
public sealed class PreviewLoader(GatewayPool pool)
{
    private const int Keep = 8;
    private readonly Lock _lock = new();
    private readonly List<((Guid Tab, int Revision) Key, Task<PreviewContent> Content)> _cache = [];

    public Task<PreviewContent> LoadAsync(PreviewTab tab)
    {
        var key = (tab.Id, tab.Revision);
        lock (_lock)
        {
            var hit = _cache.Find(e => e.Key == key);
            if (hit.Content is not null) return hit.Content;
            var load = ReadAsync(tab.Target.Kind, tab.Target.Location, tab.Origin);
            _cache.RemoveAll(e => e.Key.Tab == tab.Id);
            _cache.Add((key, load));
            if (_cache.Count > Keep) _cache.RemoveAt(0);
            return load;
        }
    }

    /// <summary>A file by its path and the chat it came from, without caching (a widget in a reply reads once).</summary>
    public Task<PreviewContent> ReadAsync(PreviewKind kind, string path, PreviewOrigin origin) =>
        origin.IsLocal
            ? Task.Run(() => PreviewContent.FromFile(kind, path))
            : pool.ChatsFor(origin.Gateway) is { } chats
                ? chats.FileContentAsync(kind, origin.Profile, path, origin.SessionId)
                : Task.FromResult(PreviewContent.Failed("That machine isn't connected"));
}
