namespace Mercury.Core.Gateway;

public enum GatewayState { Disconnected, Connecting, Connected, Failed }

/// <summary>One gateway connection (this device's or a remote's) and its state, for the UI to render.</summary>
public sealed class GatewayService(GatewayTarget target, GatewayConnector? connector = null) : IAsyncDisposable
{
    /// <summary>How long a remote may take to accept the socket and answer the handshake; an asleep machine never answers.</summary>
    public static readonly TimeSpan RemoteConnectTimeout = TimeSpan.FromSeconds(15);

    private readonly GatewayConnector _connector = connector ?? new GatewayConnector();
    private GatewayChannel? _channel;

    public GatewayTarget Target { get; } = target;
    public GatewayState State { get; private set; }
    public string? Error { get; private set; }
    public GatewayChannel? Channel => _channel;

    /// <summary>The gateway refused the credentials; retrying cannot help until they change.</summary>
    public bool AuthRejected { get; private set; }

    /// <summary>How long the last connect took, ensure and handshake included.</summary>
    public TimeSpan? ConnectDuration { get; private set; }

    /// <summary>Raised on any thread when <see cref="State"/> changes.</summary>
    public event Action? Changed;

    public string TargetLabel => Target switch
    {
        GatewayTarget.Local l => l.Profile is null ? "local gateway" : $"local gateway ({l.Profile})",
        GatewayTarget.Remote r => r.BaseUrl.GetLeftPart(UriPartial.Authority),
        _ => "gateway",
    };

    public async Task ConnectAsync(CancellationToken ct = default)
    {
        Set(GatewayState.Connecting, null);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (Target is GatewayTarget.Remote) limit.CancelAfter(RemoteConnectTimeout);
        try
        {
            var channel = await _connector.ConnectAsync(Target, limit.Token).ConfigureAwait(false);
            channel.Closed += reason => Set(GatewayState.Disconnected, reason?.Message);
            _channel = channel;
            ConnectDuration = clock.Elapsed;
            AuthRejected = false;
            Set(GatewayState.Connected, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Set(GatewayState.Failed, $"No answer within {RemoteConnectTimeout.TotalSeconds:0} s; the machine may be asleep or offline.");
        }
        catch (Exception e) when (e is GatewayConnectException or GatewayDisconnectedException or GatewayRpcException)
        {
            AuthRejected = IsAuthRefusal(e);
            Set(GatewayState.Failed, AuthRejected ? "The gateway refused the session token." : e.Message);
        }
    }

    /// <summary>A refused credential: an auth error, or an upgrade answered 401/403 (how a bad <c>?token=</c> shows).</summary>
    internal static bool IsAuthRefusal(Exception e) =>
        e is GatewayAuthException
        || e.InnerException is System.Net.WebSockets.WebSocketException { Message: var m }
            && (m.Contains("'401'", StringComparison.Ordinal) || m.Contains("'403'", StringComparison.Ordinal));

    private void Set(GatewayState state, string? error)
    {
        State = state;
        Error = error;
        Changed?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        if (_channel is not null) await _channel.DisposeAsync().ConfigureAwait(false);
    }
}
