using Mercury.Core.Chat;
using Mercury.Core.Sessions;
using Mercury.Core.Tabs;

namespace Mercury.Core.Gateway;

/// <summary>One machine in the chats panel: this device or a remote, its connection and its chat list.</summary>
public sealed record GatewayHost(string Id, string Label, GatewayService? Service, ChatsService? Chats, string? Problem)
{
    public bool IsLocal => Id == GatewayRegistry.LocalId;
}

/// <summary>
/// This device's gateway plus every remote in the Hermes home's shared registry, each with its own connection and
/// chat list, in the registry's order. Remotes connect alongside this device; one that doesn't answer (asleep,
/// offline) is retried with a growing pause, one that refuses its token is not.
/// </summary>
public sealed class GatewayPool : IAsyncDisposable
{
    private static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxRetry = TimeSpan.FromMinutes(2);

    private readonly List<GatewayHost> _hosts;
    private readonly CancellationTokenSource _stop = new();
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;

    public GatewayPool(GatewayService local, ChatsService localChats, ChatHub hub, TabStore tabs, IEnumerable<RemoteEndpoint> remotes,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _delay = delay ?? Task.Delay;
        _hosts = [new GatewayHost(GatewayRegistry.LocalId, "This device", local, localChats, null)];
        // Open chats learn their row (source, origin, last model) from their own machine's listing.
        hub.Listing = session => ChatsFor(session.Gateway)?.Catalog?.FindRow(session.Profile, session.SessionId);
        localChats.Changed += () => hub.ListingChanged(GatewayRegistry.LocalId);
        foreach (var remote in remotes)
        {
            if (_hosts.Any(h => h.Id == remote.Id)) continue;
            if (remote.Target is not { } target)
            {
                _hosts.Add(new GatewayHost(remote.Id, remote.Label, null, null, remote.Problem));
                continue;
            }
            var service = new GatewayService(target);
            var chats = new ChatsService(service, tabs, gatewayId: remote.Id);
            hub.AddGateway(remote.Id, service);
            service.Changed += () => Changed?.Invoke();
            chats.Changed += () => Changed?.Invoke();
            var id = remote.Id;
            chats.Changed += () => hub.ListingChanged(id);
            _hosts.Add(new GatewayHost(remote.Id, remote.Label, service, chats, null));
        }
    }

    public IReadOnlyList<GatewayHost> Hosts => _hosts;

    public GatewayHost? Find(string id) => _hosts.Find(h => h.Id == id);

    /// <summary>The chat list of <paramref name="gateway"/>'s machine; null for an unknown or unusable one.</summary>
    public ChatsService? ChatsFor(string gateway) => Find(gateway)?.Chats;

    /// <summary>Raised on any thread when a remote's connection or chat list changes.</summary>
    public event Action? Changed;

    /// <summary>Connects every remote (this device connects on its own), retrying ones that don't answer.</summary>
    public void Start()
    {
        foreach (var host in _hosts)
            if (!host.IsLocal && host.Service is { } service) _ = Task.Run(() => KeepConnectingAsync(service, _stop.Token));
    }

    internal async Task KeepConnectingAsync(GatewayService service, CancellationToken ct)
    {
        var pause = FirstRetry;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await service.ConnectAsync(ct).ConfigureAwait(false);
                if (service.State == GatewayState.Connected || service.AuthRejected) return;
                await _delay(pause, ct).ConfigureAwait(false);
                pause = TimeSpan.FromTicks(Math.Min(pause.Ticks * 2, MaxRetry.Ticks));
            }
        }
        catch (OperationCanceledException) { }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        foreach (var host in _hosts.Where(h => !h.IsLocal))
        {
            if (host.Chats is not null) await host.Chats.DisposeAsync().ConfigureAwait(false);
            if (host.Service is not null) await host.Service.DisposeAsync().ConfigureAwait(false);
        }
        _stop.Dispose();
    }
}
