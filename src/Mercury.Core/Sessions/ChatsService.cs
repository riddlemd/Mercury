using System.Text.Json;
using System.Text.Json.Nodes;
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
    private IRestClient? _http;
    private Task? _poller;

    public ChatsService(GatewayService gateway, TabStore tabs, TimeSpan? busyPoll = null, TimeSpan? idlePoll = null,
        string gatewayId = GatewayRegistry.LocalId)
    {
        _gateway = gateway;
        GatewayId = gatewayId;
        _tabs = tabs;
        _busyPoll = busyPoll ?? TimeSpan.FromSeconds(3);
        _idlePoll = idlePoll ?? TimeSpan.FromSeconds(20);
        _gateway.Changed += OnGatewayChanged;
        OnGatewayChanged();
    }

    public SessionCatalog? Catalog { get; private set; }

    /// <summary>The gateway this list belongs to; <c>local</c> is this device.</summary>
    public string GatewayId { get; }

    public GatewayService Gateway => _gateway;

    /// <summary>The chat actions menu's gateway calls; null until connected.</summary>
    public SessionActions? Actions { get; private set; }

    /// <summary>This machine's agent management (the Agents page); null until connected.</summary>
    public Mercury.Core.Agents.AgentsClient? Agents { get; private set; }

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

    /// <summary>Runs a chat action, then re-reads that profile's list so the panel shows the result at once.</summary>
    public async Task RunActionAsync(string profile, Func<SessionActions, Task> action)
    {
        if (Actions is not { } actions) throw new GatewayDisconnectedException("Not connected to Hermes");
        await action(actions).ConfigureAwait(false);
        Catalog?.OnSessionsChanged([profile]);
    }

    /// <summary>Raised when the catalog appears or any profile's state changes.</summary>
    public event Action? Changed;

    private void OnGatewayChanged()
    {
        if (_gateway.State != GatewayState.Connected || Catalog is not null) return;
        if (_gateway.Channel is not { } channel) return;
        // A remote has one credential for all its profiles; this device mints a REST ticket per profile home.
        _http = _gateway.Target is GatewayTarget.Remote remote ? new RemoteHttpClient(remote)
            : channel.LocalEndpoint is { } endpoint ? new NativeHttpClient(endpoint) : null;
        if (_http is null) return;
        var catalog = new SessionCatalog(new GatewaySessionSource(channel, _http, GatewayId));
        Agents = new Mercury.Core.Agents.AgentsClient(_http, channel, local: _gateway.Target is not GatewayTarget.Remote);
        catalog.Changed += OnCatalogChanged;
        channel.EventReceived += OnEvent;
        var http = _http;
        // The REST ticket is minted for the profile whose route is read; the catalog knows each profile's home.
        Actions = new SessionActions(channel, async (profile, path, ct) =>
            (await http.GetAsync(path + (profile == SessionActions.LaunchProfile ? "" : $"?profile={Uri.EscapeDataString(profile)}"),
                catalog.Find(profile)?.Profile.Home, ct: ct).ConfigureAwait(false)).Body);
        Catalog = catalog;
        Changed?.Invoke();
        _ = Task.Run(async () =>
        {
            try { await catalog.LoadAsync(_stop.Token).ConfigureAwait(false); }
            catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or OperationCanceledException) { }
        });
        _poller = Task.Run(PollStatusAsync);
    }

    private void OnEvent(GatewayEvent e)
    {
        if (e.Type != "sessions.changed" || Catalog is not { } catalog) return;
        catalog.OnSessionsChanged(ChangedProfiles(e.Payload));
    }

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
                if (Catalog is { } catalog && _gateway.State == GatewayState.Connected)
                    await catalog.RefreshStatusAsync(_stop.Token).ConfigureAwait(false);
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
        _stop.Dispose();
    }
}
