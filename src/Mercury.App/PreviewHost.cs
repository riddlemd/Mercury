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
public sealed class PreviewHost : IDisposable, IPreviewSurface
{
    private static readonly string s_home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private readonly PreviewPaneState _pane;
    private readonly TabStore _tabs;
    private readonly ChatHub _hub;
    private readonly HashSet<Guid> _attached = [];
    private readonly PreviewWatcher _watcher;
    private readonly RemoteWatcher? _remote;
    private readonly PreviewDriver _driver;
    private HashSet<Guid> _known;

    /// <summary>How a command reaches the page in a tab's frame: the pane component sets it while it is mounted (it holds the page's
    /// JS runtime). The answer is the page bridge's JSON; null means no frame to ask.</summary>
    public Func<Guid, string, CancellationToken, Task<string?>>? FrameRunner { get; set; }

    public PreviewHost(PreviewPaneState pane, TabStore tabs, ChatHub hub, GatewayPool? pool = null)
    {
        (_pane, _tabs, _hub) = (pane, tabs, hub);
        _known = [.. tabs.Tabs.Select(t => t.Id)];
        // The agent drives the page only for the chat the user is looking at in this window.
        _driver = new PreviewDriver(pane, this, id => _tabs.ActiveId == id);
        // A page or image from this Mac reloads when the file changes on disk.
        _watcher = new PreviewWatcher(pane);
        // A page or image from another machine reloads when its stamp there moves (only the one on screen is asked about).
        if (pool is not null)
            _remote = new RemoteWatcher(pane, () => _tabs.ActiveId, (origin, path, ct) =>
                pool.ChatsFor(origin.Gateway) is { } chats ? chats.StatAsync(origin.Profile, path, origin.SessionId, ct) : Task.FromResult(RemoteStat.Failed));
        hub.SessionReady += Attach;
        tabs.Changed += OnTabsChanged;
        foreach (var id in _known) Attach(id);
    }

    async Task<FrameAnswer> IPreviewSurface.RunAsync(Guid previewTabId, System.Text.Json.Nodes.JsonObject command, CancellationToken ct)
    {
        if (FrameRunner is not { } run) return new FrameAnswer(FrameState.NoFrame);
        try { return FrameAnswer.FromJson(await run(previewTabId, command.ToJsonString(), ct).ConfigureAwait(false)); }
        catch (Exception e) when (e is not OperationCanceledException) { return new FrameAnswer(FrameState.NoFrame); }
    }

    private void Attach(Guid tabId)
    {
        if (_tabs.Find(tabId) is null || _hub.Get(tabId) is not { } session) return;
        lock (_attached) if (!_attached.Add(tabId)) return;
        // preview.act / preview.read for this chat: answered here while its tab is open, declined (not shown) otherwise.
        session.Bridge.Handler = (request, ct) => _driver.AnswerAsync(tabId, request, ct);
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
        _remote?.Dispose();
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
    public async Task<PreviewContent> ReadAsync(PreviewKind kind, string path, PreviewOrigin origin)
    {
        if (origin.IsLocal) return await Task.Run(() => PreviewContent.FromFile(kind, path)).ConfigureAwait(false);
        if (pool.ChatsFor(origin.Gateway) is not { } chats) return PreviewContent.Failed($"{pool.Find(origin.Gateway)?.Label ?? "That machine"} isn't connected");
        var content = await chats.FileContentAsync(kind, origin.Profile, path, origin.SessionId, pool.Find(origin.Gateway)?.Label ?? "That machine").ConfigureAwait(false);
        // A remote page's stylesheets, images and fonts beside it are read over from its machine and written in: the frame
        // can load nothing by address from here.
        if (kind != PreviewKind.Html || content.Html is not { } html) return content;
        var whole = await RemoteAssets.InlineAsync(html, path, async (asset, ct) =>
            await chats.ReadDataUrlAsync(origin.Profile, asset, origin.SessionId, ct).ConfigureAwait(false) is { Ok: true } read ? read.DataUrl : null).ConfigureAwait(false);
        return content with { Html = whole };
    }
}

/// <summary>
/// Files a remote chat names that the preview pane doesn't show (a document, an archive, a spreadsheet) and the thumbnails
/// of its images: read through that machine's gateway (<c>/api/fs/read-data-url</c>, so only what its own file rules let it
/// serve), a thumbnail straight from the answer, anything else as a local copy that opens in the app for it. The copy is
/// a snapshot: an edit to it stays on this machine.
/// </summary>
public sealed class RemoteFiles(GatewayPool pool)
{
    private static readonly string s_root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Mercury", "remote-files");

    /// <summary>Where the copies are kept (the self-check points it at a scratch folder).</summary>
    internal static string? RootOverride { get; set; }

    private string Label(string gateway) => pool.Find(gateway)?.Label ?? "That machine";

    private Task<RemoteRead> ReadAsync(PreviewOrigin origin, string path, CancellationToken ct) =>
        pool.ChatsFor(origin.Gateway) is { } chats ? chats.ReadDataUrlAsync(origin.Profile, path, origin.SessionId, ct) : Task.FromResult(new RemoteRead(null));

    /// <summary>An image's thumbnail as a <c>data:</c> URL; null when it isn't an image, is too big, or can't be read.</summary>
    public async Task<string?> ThumbAsync(PreviewOrigin origin, string path, CancellationToken ct = default)
    {
        if (!RemoteFile.IsImage(path)) return null;
        var read = await ReadAsync(origin, path, ct).ConfigureAwait(false);
        if (read.DataUrl is not { } url || !url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)) return null;
        var comma = url.IndexOf(',');
        // Base64 holds three bytes in four characters: the size is known without decoding.
        return comma > 0 && (url.Length - comma - 1) / 4L * 3 <= RemoteFile.ThumbMaxBytes ? url : null;
    }

    /// <summary>Brings the file over and opens it (or, <paramref name="reveal"/>, shows the copy in its folder). Returns why it couldn't, or null.</summary>
    public async Task<string?> OpenAsync(PreviewOrigin origin, string path, bool reveal, CancellationToken ct = default)
    {
        var local = RemoteFile.CachePath(RootOverride ?? s_root, origin.Gateway, path);
        try { Directory.CreateDirectory(Path.GetDirectoryName(local)!); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return $"Couldn't keep a copy here: {e.Message}"; }
        // Streamed first (/api/fs/download: no size cap), into a temporary file so a cut transfer never replaces a good copy;
        // a machine or connection that can't stream hands it over as one data: URL (16 MiB at most) instead.
        var problem = await DownloadAsync(origin, path, local, ct).ConfigureAwait(false) switch
        {
            { Ok: true } => null,
            { Status: 501 } => await CopyDataUrlAsync(origin, path, local, ct).ConfigureAwait(false),
            var failed => RemoteFile.Problem(failed, Label(origin.Gateway)),
        };
        if (problem is not null) return problem;
        if (reveal) { Riftway.Shell.ShowItemInFolder(local); return null; }
        var error = await Riftway.Shell.OpenPathAsync(local).ConfigureAwait(false);
        return string.IsNullOrEmpty(error) ? null : error;
    }

    private async Task<RemoteRead> DownloadAsync(PreviewOrigin origin, string path, string local, CancellationToken ct)
    {
        if (pool.ChatsFor(origin.Gateway) is not { } chats) return new RemoteRead(null);
        var part = local + ".part";
        RemoteRead result;
        try
        {
            await using (var file = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                result = await chats.DownloadAsync(origin.Profile, path, origin.SessionId, file, ct).ConfigureAwait(false);
            if (result.Ok) File.Move(part, local, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            result = new RemoteRead(null, null, $"couldn't keep a copy here: {e.Message}");
        }
        finally
        {
            try { if (File.Exists(part)) File.Delete(part); } catch (IOException) { }
        }
        return result;
    }

    private async Task<string?> CopyDataUrlAsync(PreviewOrigin origin, string path, string local, CancellationToken ct)
    {
        var read = await ReadAsync(origin, path, ct).ConfigureAwait(false);
        if (read.DataUrl is not { } url) return RemoteFile.Problem(read, Label(origin.Gateway));
        var comma = url.IndexOf(',');
        if (comma < 0 || !url[..comma].EndsWith(";base64", StringComparison.Ordinal)) return $"{Label(origin.Gateway)}'s answer wasn't readable";
        byte[] bytes;
        try { bytes = Convert.FromBase64String(url[(comma + 1)..]); }
        catch (FormatException) { return $"{Label(origin.Gateway)}'s answer wasn't readable"; }
        try { await File.WriteAllBytesAsync(local, bytes, ct).ConfigureAwait(false); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return $"Couldn't keep a copy here: {e.Message}"; }
        return null;
    }
}
