namespace Mercury.Core.Gateway;

public enum GatewayState { Disconnected, Connecting, Connected, Failed }

/// <summary>The app's one gateway connection and its state, for the UI to render.</summary>
public sealed class GatewayService(GatewayTarget target, GatewayConnector? connector = null) : IAsyncDisposable
{
    private readonly GatewayConnector _connector = connector ?? new GatewayConnector();
    private GatewayChannel? _channel;

    public GatewayTarget Target { get; } = target;
    public GatewayState State { get; private set; }
    public string? Error { get; private set; }
    public GatewayChannel? Channel => _channel;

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
        try
        {
            var channel = await _connector.ConnectAsync(Target, ct).ConfigureAwait(false);
            channel.Closed += reason => Set(GatewayState.Disconnected, reason?.Message);
            _channel = channel;
            ConnectDuration = clock.Elapsed;
            Set(GatewayState.Connected, null);
        }
        catch (Exception e) when (e is GatewayConnectException or GatewayDisconnectedException or GatewayRpcException)
        {
            Set(GatewayState.Failed, e.Message);
        }
    }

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
