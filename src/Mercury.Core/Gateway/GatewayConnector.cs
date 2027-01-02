namespace Mercury.Core.Gateway;

/// <summary>Opens a ready <see cref="GatewayChannel"/> for a <see cref="GatewayTarget"/>.</summary>
public sealed class GatewayConnector
{
    public const string Protocol = "hermes-gateway-v1";
    public const string TicketProtocolPrefix = "hermes-gateway-ticket.";

    public delegate Task<GatewayEnsureResult> EnsureFunc(string? profile, CancellationToken ct);
    public delegate Task<IMessageTransport> DialFunc(GatewayEndpoint endpoint, CancellationToken ct);

    private readonly EnsureFunc _ensure;
    private readonly DialFunc _dialLocal;
    private readonly EndpointCache? _cache;

    public GatewayConnector(EndpointCache? cache = null, EnsureFunc? ensure = null, DialFunc? dialLocal = null)
    {
        _cache = cache;
        _ensure = ensure ?? ((profile, ct) => new HermesCli().EnsureGatewayAsync(profile, ct));
        _dialLocal = dialLocal ?? DialLocalAsync;
    }

    /// <summary>Opens and starts a channel; <paramref name="cursors"/> (the open chats' replay cursors, read once the
    /// gateway is ready) lets a reconnect open with <c>client.hello</c>.</summary>
    public async Task<GatewayChannel> ConnectAsync(GatewayTarget target, CancellationToken ct = default, Func<IReadOnlyList<ReplayCursor>>? cursors = null)
    {
        var (transport, endpoint) = target switch
        {
            GatewayTarget.Local local => await ConnectLocalAsync(local.Profile, ct).ConfigureAwait(false),
            GatewayTarget.Remote remote => ((IMessageTransport)await WebSocketTransport.ConnectAsync(RemoteWebSocketUri(remote), [], ct, remote.Headers).ConfigureAwait(false), null),
            _ => throw new ArgumentOutOfRangeException(nameof(target)),
        };

        var channel = new GatewayChannel(transport) { LocalEndpoint = endpoint };
        try
        {
            await channel.StartAsync(AppInfo.Name.ToLowerInvariant(), AppInfo.Version, ct, cursors).ConfigureAwait(false);
            return channel;
        }
        catch
        {
            await channel.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>The cached owner first; when it is gone (no socket, a ticket for another instance), one re-ensure.</summary>
    private async Task<(IMessageTransport, GatewayEndpoint?)> ConnectLocalAsync(string? profile, CancellationToken ct)
    {
        if (_cache?.Load(profile) is { } cached)
        {
            try { return (await _dialLocal(cached, ct).ConfigureAwait(false), cached); }
            catch (GatewayConnectException) { _cache.Forget(profile); }
        }
        var endpoint = (await _ensure(profile, ct).ConfigureAwait(false)).Endpoint
            ?? throw new GatewayConnectException("gateway ensure answered without an endpoint");
        var transport = await _dialLocal(endpoint, ct).ConfigureAwait(false);
        _cache?.Save(profile, endpoint);
        return (transport, endpoint);
    }

    private static async Task<IMessageTransport> DialLocalAsync(GatewayEndpoint endpoint, CancellationToken ct)
    {
        endpoint.AssertLocal();
        var ticket = await LocalTicketMinter.MintAsync(endpoint, ct: ct).ConfigureAwait(false);
        // The ticket rides as a subprotocol, never in the URL; the gateway echoes only the public one.
        var transport = await WebSocketTransport.ConnectAsync(endpoint.WebSocketUri, [Protocol, TicketProtocolPrefix + ticket], ct).ConfigureAwait(false);
        if (transport.SubProtocol != Protocol)
        {
            await transport.DisposeAsync().ConfigureAwait(false);
            throw new GatewayConnectException("Gateway protocol mismatch; update or restart Hermes");
        }
        return transport;
    }

    /// <summary>The dashboard's token mode: the WebSocket takes the session token as <c>?token=</c>.</summary>
    internal static Uri RemoteWebSocketUri(GatewayTarget.Remote remote)
    {
        var b = remote.BaseUrl;
        if (b.Scheme is not ("http" or "https") || b.UserInfo.Length > 0)
            throw new GatewayConnectException("Remote gateway URL must be http(s) without credentials");
        var scheme = b.Scheme == "https" ? "wss" : "ws";
        var basePath = b.AbsolutePath.TrimEnd('/');
        return new Uri($"{scheme}://{b.Authority}{basePath}/api/ws?token={Uri.EscapeDataString(remote.SessionToken)}");
    }
}
