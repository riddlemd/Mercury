using System.Text.Json;
using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;
using Mercury.Core.Tabs;

namespace Mercury.Core.Sessions;

/// <summary>
/// Owns the <see cref="SessionCatalog"/> for one gateway connection (this device's or a remote's): builds it when it connects,
/// feeds it <c>sessions.changed</c>, polls live status, and keeps open tabs' titles in step with the panel.
/// </summary>
public sealed class ChatsService : IAsyncDisposable
{
    private readonly GatewayService _gateway;
    private readonly TabStore _tabs;
    private readonly TimeSpan _busyPoll;
    private readonly TimeSpan _idlePoll;
    private readonly CancellationTokenSource _stop = new();
    private CurrentRestClient? _http;
    private HttpMessageHandler? _handler;
    private Task? _poller;
    private readonly Func<GatewayChannel, IRestClient?>? _makeRest;

    public ChatsService(GatewayService gateway, TabStore tabs, TimeSpan? busyPoll = null, TimeSpan? idlePoll = null,
        string gatewayId = GatewayPool.LocalId, Func<GatewayChannel, IRestClient?>? makeRest = null)
    {
        _gateway = gateway;
        _makeRest = makeRest;
        GatewayId = gatewayId;
        _tabs = tabs;
        _busyPoll = busyPoll ?? TimeSpan.FromSeconds(3);
        _idlePoll = idlePoll ?? TimeSpan.FromSeconds(20);
        LiveWork.Changed += () => Changed?.Invoke();
        _gateway.Changed += OnGatewayChanged;
        OnGatewayChanged();
    }

    /// <summary>Which of this machine's chats still have live subagents or background processes, open or not
    /// (<c>subagent.roster</c>); the chats panel badges their rows.</summary>
    public SubagentRoster LiveWork { get; } = new();

    public SessionCatalog? Catalog { get; private set; }

    /// <summary>The gateway this list belongs to; <c>local</c> is this device.</summary>
    public string GatewayId { get; }

    public GatewayService Gateway => _gateway;

    /// <summary>The chat actions menu's gateway calls; null until connected.</summary>
    public SessionActions? Actions { get; private set; }

    /// <summary>The command palette's full-text chat search on this machine; null until connected.</summary>
    public Mercury.Core.CommandCenter.SessionSearch? Search { get; private set; }

    /// <summary>This machine's Bot Chat lookup and creation (<c>docs/bot-chat-protocol.md</c>); null until connected.</summary>
    public BotChatClient? BotChats { get; private set; }

    /// <summary>This machine's agent management (the Agents page); null until connected.</summary>
    public Mercury.Core.Agents.AgentsClient? Agents { get; private set; }

    /// <summary>This machine's Hermes update routes (version check, update); a new one with each connection, null until connected.</summary>
    public Mercury.Core.Updates.HermesUpdateClient? Updates { get; private set; }

    /// <summary>This machine's dashboard REST client (a remote's token, or this device's per-profile tickets); null until
    /// first connected. The same object for the list's whole life: a reconnect swaps the connection underneath it, so a
    /// service may keep it.</summary>
    public IRestClient? Rest => _http;

    /// <summary>An agent was created, renamed or deleted: the panel re-lists this machine's agents.</summary>
    public Task ReloadAgentsAsync() => Catalog?.LoadAsync(_stop.Token) ?? Task.CompletedTask;

    /// <summary>An image the gateway keeps (a sent attachment) as a data URL, through <c>/api/media</c>, which reads
    /// only its own media folders; null when it can't be shown.</summary>
    public async Task<string?> MediaAsync(string profile, string path, CancellationToken ct = default)
    {
        if (_http is not { } http) return null;
        try
        {
            var answer = await http.GetAsync($"/api/media?path={Uri.EscapeDataString(path)}", Catalog?.Find(profile)?.Profile.Home, ct: ct).ConfigureAwait(false);
            return answer.Body?["data_url"] is JsonValue v && v.TryGetValue<string>(out var url) && url.StartsWith("data:image/", StringComparison.Ordinal) ? url : null;
        }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException or HttpRequestException or TaskCanceledException)
        {
            return null;
        }
    }

    /// <summary>A file on this machine, read through its gateway (<c>GET /api/fs/read-data-url</c>, the route the reference
    /// client reads a remote chat's files with; the chat's own id lets the gateway resolve the chat's folder). A refusal
    /// or a dropped link comes back as the content's problem, in the gateway's words.</summary>
    public async Task<Preview.PreviewContent> FileContentAsync(Preview.PreviewKind kind, string profile, string path, string? sessionId, string machine = "The machine", CancellationToken ct = default)
    {
        var read = await ReadDataUrlAsync(profile, path, sessionId, ct).ConfigureAwait(false);
        return read.Ok ? Preview.PreviewContent.FromDataUrl(kind, path, read.DataUrl) : Preview.PreviewContent.Failed(Chat.RemoteFile.Problem(read, machine));
    }

    /// <summary>A file's change stamp on this machine (<c>GET /api/fs/stat</c>, resolved like the file read: the chat's folder, its
    /// profile). A missing file is <see cref="Preview.RemoteStat.Gone"/>; a Hermes without the route (FastAPI's bare "Not Found")
    /// is <see cref="Preview.RemoteStat.NoRoute"/>, never a deleted file.</summary>
    public async Task<Preview.RemoteStat> StatAsync(string profile, string path, string? sessionId, CancellationToken ct = default)
    {
        if (_http is not { } http) return Preview.RemoteStat.Failed;
        try
        {
            var route = $"/api/fs/stat?path={Uri.EscapeDataString(path)}"
                + (string.IsNullOrEmpty(sessionId) ? "" : $"&session_id={Uri.EscapeDataString(sessionId)}")
                + (string.IsNullOrEmpty(profile) || profile == SessionActions.LaunchProfile ? "" : $"&profile={Uri.EscapeDataString(profile)}");
            var answer = await http.GetAsync(route, Catalog?.Find(profile)?.Profile.Home, ct: ct).ConfigureAwait(false);
            return answer.Body?["stamp"]?.ToString() is { Length: > 0 } stamp ? new Preview.RemoteStat(stamp) : Preview.RemoteStat.Failed;
        }
        catch (GatewayRpcException e) when (e.Code == 404) { return StatMiss(e.Reason); }
        catch (GatewayRpcException e) when (e.Code is 405 or 501) { return Preview.RemoteStat.NoRoute; }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException or GatewayAuthException or HttpRequestException or TaskCanceledException)
        {
            return Preview.RemoteStat.Failed;
        }
    }

    /// <summary>Streams a file on this machine into <paramref name="destination"/> (<c>GET /api/fs/download</c>, resolved like the
    /// file read), with no size cap. A refusal keeps its status and reason; a connection that can't stream answers
    /// <c>Status: 501</c> so the caller falls back to <see cref="ReadDataUrlAsync"/>.</summary>
    public async Task<Chat.RemoteRead> DownloadAsync(string profile, string path, string? sessionId, Stream destination, CancellationToken ct = default)
    {
        if (_http is not { } http) return new Chat.RemoteRead(null);
        try
        {
            var route = $"/api/fs/download?path={Uri.EscapeDataString(path)}"
                + (string.IsNullOrEmpty(sessionId) ? "" : $"&session_id={Uri.EscapeDataString(sessionId)}")
                + (string.IsNullOrEmpty(profile) || profile == SessionActions.LaunchProfile ? "" : $"&profile={Uri.EscapeDataString(profile)}");
            await http.DownloadAsync(route, Catalog?.Find(profile)?.Profile.Home, destination, ct).ConfigureAwait(false);
            return new Chat.RemoteRead("downloaded");
        }
        catch (NotSupportedException) { return new Chat.RemoteRead(null, 501, "can't stream"); }
        catch (GatewayRpcException e) when (e.Code == 404 && StatMiss(e.Reason).Unsupported) { return new Chat.RemoteRead(null, 501, "no download route"); }
        catch (GatewayRpcException e) { return new Chat.RemoteRead(null, e.Code, e.Reason); }
        catch (Exception e) when (e is GatewayDisconnectedException or GatewayConnectException or GatewayAuthException or HttpRequestException or TaskCanceledException or IOException)
        {
            return new Chat.RemoteRead(null, null, e.Message);
        }
    }

    /// <summary>What a 404 from <c>/api/fs/stat</c> means. A route the backend lacks answers FastAPI's bare "Not Found", or on
    /// <c>hermes serve</c> "Headless backend (hermes serve): web UI disabled…": no way to ask, never a deleted file. A chat the
    /// profile doesn't hold says nothing about the file. Anything else ("File not found", "Path not found", a sandbox path) is gone.</summary>
    internal static Preview.RemoteStat StatMiss(string? reason) => reason switch
    {
        null or "Not Found" => Preview.RemoteStat.NoRoute,
        _ when reason.StartsWith("Headless backend", StringComparison.Ordinal) => Preview.RemoteStat.NoRoute,
        "Session not found" => Preview.RemoteStat.Failed,
        _ => Preview.RemoteStat.Gone,
    };

    /// <summary>A file on this machine as a <c>data:</c> URL, through the same route; a refusal keeps its HTTP status so the
    /// caller can say it plainly (gone, too large, not allowed).</summary>
    public async Task<Chat.RemoteRead> ReadDataUrlAsync(string profile, string path, string? sessionId, CancellationToken ct = default)
    {
        if (_http is not { } http) return new Chat.RemoteRead(null);
        try
        {
            // The profile is named in the query: a remote gateway's REST carries no profile home, and without it the gateway
            // looks the chat up in its default profile, so another agent's chat was "Session not found" (404).
            var route = $"/api/fs/read-data-url?path={Uri.EscapeDataString(path)}"
                + (string.IsNullOrEmpty(sessionId) ? "" : $"&session_id={Uri.EscapeDataString(sessionId)}")
                + (string.IsNullOrEmpty(profile) || profile == SessionActions.LaunchProfile ? "" : $"&profile={Uri.EscapeDataString(profile)}");
            var answer = await http.GetAsync(route, Catalog?.Find(profile)?.Profile.Home, ct: ct).ConfigureAwait(false);
            return Preview.PreviewContent.DataUrlOf(answer.Body) is { } url ? new Chat.RemoteRead(url) : new Chat.RemoteRead(null, null, "it sent nothing back");
        }
        catch (GatewayRpcException e) { return new Chat.RemoteRead(null, e.Code, e.Reason); }
        catch (Exception e) when (e is GatewayDisconnectedException or GatewayConnectException or GatewayAuthException or HttpRequestException or TaskCanceledException)
        {
            return new Chat.RemoteRead(null, null, e.Message);
        }
    }

    private LinkPreviews? _previews;

    /// <summary>The state of a pull request or Linear issue a reply links to, read through this gateway (it holds the GitHub
    /// and Linear credentials, as for Hermes desktop); null when it can't say.</summary>
    public async Task<LinkPreview?> LinkPreviewAsync(string profile, LinkChip chip, CancellationToken ct = default)
    {
        if (_http is null) return null;
        _previews ??= new LinkPreviews(async (path, forProfile, token) =>
        {
            var http = _http ?? throw new GatewayDisconnectedException("Not connected to Hermes");
            var scoped = string.IsNullOrEmpty(forProfile) || forProfile == SessionActions.LaunchProfile ? path : $"{path}&profile={Uri.EscapeDataString(forProfile)}";
            return (await http.GetAsync(scoped, Catalog?.Find(forProfile ?? "")?.Profile.Home, ct: token).ConfigureAwait(false)).Body;
        });
        return await _previews.GetAsync(chip, profile, ct).ConfigureAwait(false);
    }

    /// <summary>Runs a chat action, then re-reads that profile's list so the panel shows the result at once.</summary>
    public async Task RunActionAsync(string profile, Func<SessionActions, Task> action)
    {
        if (Actions is not { } actions) throw new GatewayDisconnectedException("Not connected to Hermes");
        await action(actions).ConfigureAwait(false);
        Catalog?.OnSessionsChanged([profile]);
    }

    /// <summary>A self-check's seam: wraps the roster reads and the agents client's socket and REST so appearance writes stay in memory.</summary>
    public static Func<IGatewayRpc, IRestClient, (IGatewayRpc Rpc, IRestClient Http)>? CheckRoster { get; set; }

    /// <summary>Raised when the catalog appears or any profile's state changes.</summary>
    public event Action? Changed;

    private GatewayChannel? _bound;
    private SwappableSource? _source;

    // The list's source follows the connection: a new channel (after a drop or a sleep) swaps in underneath the
    // same catalog, so the panel keeps showing its rows while they are re-read.
    private void OnGatewayChanged()
    {
        if (_gateway.State != GatewayState.Connected) return;
        if (_gateway.Channel is not { } channel || ReferenceEquals(channel, _bound)) return;
        // A remote has one credential for all its profiles; this device mints a REST ticket per profile home.
        // Every connection's client shares the machine's one handler without owning it (RestHandlers).
        var made = _makeRest is { } make ? make(channel)
            : _gateway.Target is GatewayTarget.Remote remote ? new RemoteHttpClient(remote, _handler ??= RemoteHttpClient.CreateHandler(), disposeHandler: false)
            : channel.LocalEndpoint is { } endpoint ? (IRestClient)new NativeHttpClient(endpoint, _handler ??= NativeHttpClient.CreateHandler(), disposeHandler: false) : null;
        if (made is null) return;
        if (_bound is not null) _bound.EventReceived -= OnEvent;
        _bound = channel;
        // Services that took Rest (or an Agents client) before keep their object and reach this connection through it.
        if (_http is { } current) current.Swap(made);
        else _http = new CurrentRestClient(made);
        IRestClient http = _http;
        IGatewayRpc roster = channel;
        if (CheckRoster is { } wrap) (roster, http) = wrap(roster, http);
        var source = new GatewaySessionSource(roster, http, GatewayId);
        Agents = new Mercury.Core.Agents.AgentsClient(http, roster, local: _gateway.Target is not GatewayTarget.Remote);
        Updates = new Mercury.Core.Updates.HermesUpdateClient(http);
        channel.EventReceived += OnEvent;
        SessionCatalog catalog;
        if (_source is { } swappable && Catalog is { } existing)
        {
            swappable.Inner = source;
            catalog = existing;
        }
        else
        {
            _source = new SwappableSource(source);
            catalog = new SessionCatalog(_source);
            catalog.Changed += OnCatalogChanged;
        }
        // The REST ticket is minted for the profile whose route is read; the catalog knows each profile's home.
        Actions = new SessionActions(channel, async (profile, path, ct) =>
            (await http.GetAsync(path + (profile == SessionActions.LaunchProfile ? "" : $"?profile={Uri.EscapeDataString(profile)}"),
                catalog.Find(profile)?.Profile.Home, ct: ct).ConfigureAwait(false)).Body);
        Catalog = catalog;
        Search = new Mercury.Core.CommandCenter.SessionSearch(http, GatewayId);
        BotChats = new BotChatClient(channel, GatewayId);
        Changed?.Invoke();
        _ = Task.Run(async () =>
        {
            try { await catalog.LoadAsync(_stop.Token).ConfigureAwait(false); }
            catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException or OperationCanceledException or HttpRequestException) { }
            RequestLiveWorkRefresh();
        });
        _poller ??= Task.Run(PollStatusAsync);
    }

    private sealed class SwappableSource(ISessionSource inner) : ISessionSource
    {
        public ISessionSource Inner { get; set; } = inner;
        public Task<IReadOnlyList<ProfileInfo>> ListProfilesAsync(CancellationToken ct) => Inner.ListProfilesAsync(ct);
        public Task<SidebarPage> ListSessionsAsync(ProfileInfo profile, int limit, string? etag, CancellationToken ct) => Inner.ListSessionsAsync(profile, limit, etag, ct);
        public Task<IReadOnlyDictionary<string, SessionStatus>> ActiveAsync(ProfileInfo profile, CancellationToken ct) => Inner.ActiveAsync(profile, ct);
    }

    /// <summary>Raised when the machine's scheduled jobs changed (<c>cron.changed</c>): a job was added, edited, or a run started or ended.</summary>
    public event Action? CronChanged;

    /// <summary>Raised when the machine says chats changed (<c>sessions.changed</c>), with the profiles it names (none: all).
    /// A scheduled run filing its result into an Inbox moves that profile's chats, so the results are read again then.</summary>
    public event Action<IReadOnlyCollection<string>>? SessionsChanged;

    private void OnEvent(GatewayEvent e)
    {
        if (e.Type == "cron.changed") { CronChanged?.Invoke(); return; }
        if (e.Type != "sessions.changed") return;
        var profiles = ChangedProfiles(e.Payload);
        SessionsChanged?.Invoke(profiles);
        if (Catalog is not { } catalog) return;
        catalog.OnSessionsChanged(profiles);
        RequestRosterRefresh(catalog);
        RequestLiveWorkRefresh();
    }

    private int _liveWorkPending;

    /// <summary>Re-reads which chats have live subagents or background work (<see cref="LiveWork"/>), once for a burst of
    /// asks: the chats list changed, or an open chat's off-turn work started or finished.</summary>
    public void RequestLiveWorkRefresh()
    {
        if (_bound is not { } channel || Interlocked.Exchange(ref _liveWorkPending, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(RosterDebounce, _stop.Token).ConfigureAwait(false);
                Interlocked.Exchange(ref _liveWorkPending, 0);
                if (Catalog is { } catalog && _gateway.State == GatewayState.Connected)
                    await LiveWork.RefreshAsync(channel, catalog.Profiles.Select(p => p.Profile.Name), _stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { Interlocked.Exchange(ref _liveWorkPending, 0); }
        });
    }

    private int _rosterPending;

    // A bot's last message and its compaction tip ride the roster, not the chats list: one coalesced re-read after the burst.
    private void RequestRosterRefresh(SessionCatalog catalog)
    {
        if (Interlocked.Exchange(ref _rosterPending, 1) == 1) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(RosterDebounce, _stop.Token).ConfigureAwait(false);
                Interlocked.Exchange(ref _rosterPending, 0);
                await catalog.RefreshRosterAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException or OperationCanceledException or HttpRequestException)
            {
                Interlocked.Exchange(ref _rosterPending, 0);
            }
        });
    }

    private static readonly TimeSpan RosterDebounce = TimeSpan.FromMilliseconds(500);

    /// <summary>The profiles a <c>sessions.changed</c> names; none (refresh all) for the legacy empty payload.</summary>
    internal static IReadOnlyCollection<string> ChangedProfiles(JsonNode? payload)
    {
        var names = new HashSet<string>();
        foreach (var change in payload?["changes"] as JsonArray ?? [])
            if (change?["profile"] is JsonValue v && v.GetValueKind() == JsonValueKind.String) names.Add(v.GetValue<string>());
        foreach (var p in payload?["profiles"] as JsonArray ?? [])
            if (p is JsonValue v && v.GetValueKind() == JsonValueKind.String) names.Add(v.GetValue<string>());
        return names;
    }

    // A busy session's end must show promptly; with nothing running, change events carry most news.
    private async Task PollStatusAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var busy = Catalog?.Profiles.Any(p => p.WorkingCount > 0) == true;
                await Task.Delay(busy ? _busyPoll : _idlePoll, _stop.Token).ConfigureAwait(false);
                try
                {
                    if (Catalog is { } catalog && _gateway.State == GatewayState.Connected)
                    {
                        await catalog.RefreshStatusAsync(_stop.Token).ConfigureAwait(false);
                        await catalog.RefreshRosterAsync(_stop.Token).ConfigureAwait(false);
                        // A badge showing is re-read at the idle pace, so a background process that ended (which no
                        // chats event announces) clears it; with none showing, nothing polls the roster.
                        if (LiveWork.Any && DateTimeOffset.UtcNow - LiveWork.LastRead >= _idlePoll) RequestLiveWorkRefresh();
                    }
                }
                // A drop mid-poll must not end the poller: the next connection resumes it.
                catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException or HttpRequestException) { }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void OnCatalogChanged()
    {
        if (Catalog is { } catalog)
            foreach (var (session, title) in Retitles(_tabs.Tabs, GatewayId, catalog.FindRow))
                _tabs.SetTitle(session, title);
        Changed?.Invoke();
    }

    /// <summary>The open tabs whose chat this gateway's list names, with that name. Only this gateway's tabs: the same
    /// session id on another machine is a different chat.</summary>
    internal static IEnumerable<(SessionRef Session, string Title)> Retitles(
        IEnumerable<ChatTab> tabs, string gatewayId, Func<string, string, SessionRow?> findRow)
    {
        foreach (var tab in tabs)
            if (tab.Session is { } s && s.Gateway == gatewayId && findRow(s.Profile, s.SessionId) is { } row)
                yield return (s, row.DisplayTitle);
    }

    public async ValueTask DisposeAsync()
    {
        _gateway.Changed -= OnGatewayChanged;
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_poller is not null) await _poller.ConfigureAwait(false);
        if (Catalog is not null) await Catalog.DisposeAsync().ConfigureAwait(false);
        _http?.Dispose();
        _handler?.Dispose();
        _stop.Dispose();
    }
}
