using System.Text.Json;
using System.Text.Json.Nodes;
using Mercury.Core.Gateway;
using Mercury.Core.Tabs;

namespace Mercury.Core.Sessions;

/// <summary>
/// Owns the <see cref="SessionCatalog"/> for the current gateway connection: builds it when the gateway connects,
/// feeds it <c>sessions.changed</c>, polls live status, and keeps open tabs' titles in step with the panel.
/// </summary>
public sealed class ChatsService : IAsyncDisposable
{
    private readonly GatewayService _gateway;
    private readonly TabStore _tabs;
    private readonly TimeSpan _busyPoll;
    private readonly TimeSpan _idlePoll;
    private readonly CancellationTokenSource _stop = new();
    private NativeHttpClient? _http;
    private Task? _poller;

    public ChatsService(GatewayService gateway, TabStore tabs, TimeSpan? busyPoll = null, TimeSpan? idlePoll = null)
    {
        _gateway = gateway;
        _tabs = tabs;
        _busyPoll = busyPoll ?? TimeSpan.FromSeconds(3);
        _idlePoll = idlePoll ?? TimeSpan.FromSeconds(20);
        _gateway.Changed += OnGatewayChanged;
        OnGatewayChanged();
    }

    public SessionCatalog? Catalog { get; private set; }

    /// <summary>The chat actions menu's gateway calls; null until connected to a local gateway.</summary>
    public SessionActions? Actions { get; private set; }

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
        if (_gateway.Channel is not { LocalEndpoint: { } endpoint } channel) return; // Remote servers: not yet.
        _http = new NativeHttpClient(endpoint);
        var catalog = new SessionCatalog(new GatewaySessionSource(channel, _http));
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
            foreach (var tab in _tabs.Tabs)
                if (tab.Session is { } s && catalog.FindRow(s.Profile, s.SessionId) is { } row)
                    _tabs.SetTitle(s, row.DisplayTitle);
        Changed?.Invoke();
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
