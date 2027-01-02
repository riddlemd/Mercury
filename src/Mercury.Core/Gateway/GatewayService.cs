namespace Mercury.Core.Gateway;

public enum GatewayState { Disconnected, Connecting, Connected, Failed }

/// <summary>One gateway connection (this device's or a remote's) and its state, for the UI to render.</summary>
public sealed class GatewayService(GatewayTarget target, GatewayConnector? connector = null, Func<TimeSpan, CancellationToken, Task>? delay = null) : IAsyncDisposable
{
    /// <summary>The pause before the first retry after a drop; it doubles up to <see cref="MaxRetry"/>.</summary>
    public static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(1);

    public static readonly TimeSpan MaxRetry = TimeSpan.FromSeconds(30);

    /// <summary>The pause after a refused token. A restarting gateway can refuse a good token for a moment, so this keeps trying, slowly.</summary>
    public static readonly TimeSpan AuthRetry = TimeSpan.FromMinutes(2);

    /// <summary>How long a remote may take to accept the socket and answer the handshake; an asleep machine never answers.</summary>
    public static readonly TimeSpan RemoteConnectTimeout = TimeSpan.FromSeconds(15);

    /// <summary>How long this device's gateway may take to ensure and answer; a hung launcher otherwise holds the attempt forever.</summary>
    public TimeSpan LocalConnectTimeout { get; init; } = TimeSpan.FromSeconds(60);

    private readonly GatewayConnector _connector = connector ?? new GatewayConnector();
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _attempt = new(1, 1);
    private TaskCompletionSource _changeSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private GatewayChannel? _channel;
    private Task? _supervisor;
    private CancellationTokenSource? _backoff;
    private bool _nudged;
    private bool _disposed;

    public GatewayTarget Target { get; } = target;
    public GatewayState State { get; private set; }
    public string? Error { get; private set; }
    public GatewayChannel? Channel => _channel;

    /// <summary>The gateway refused the credentials; a retry only helps once they change or a restarting gateway accepts them, so it waits <see cref="AuthRetry"/>.</summary>
    public bool AuthRejected { get; private set; }

    /// <summary>How long the last connect took, ensure and handshake included.</summary>
    public TimeSpan? ConnectDuration { get; private set; }

    /// <summary>When this gateway was last known connected: set on connecting, and moved to the drop when a live link ends. Null until it first connects. Kept in memory only.</summary>
    public DateTimeOffset? LastConnected { get; private set; }

    /// <summary>Raised on any thread when <see cref="State"/> changes.</summary>
    public event Action? Changed;

    /// <summary>Raised with each connection log line (one per connect attempt, one per drop); the same line goes to <c>PeerLog</c>.</summary>
    public event Action<string>? Logged;

    /// <summary>The open chats' replay cursors, read when a new connection is ready (the chat hub sets it): a reconnect
    /// then catches every chat up with one <c>client.hello</c> where the gateway serves it.</summary>
    public Func<IReadOnlyList<ReplayCursor>>? ReplayCursors { get; set; }

    /// <summary>The machine's name in the log (the pool sets it); unset, this device or a remote's host.</summary>
    public string? LogLabel { get; set; }

    public string TargetLabel => Target switch
    {
        GatewayTarget.Local l => l.Profile is null ? "local gateway" : $"local gateway ({l.Profile})",
        GatewayTarget.Remote r => r.BaseUrl.GetLeftPart(UriPartial.Authority),
        _ => "gateway",
    };

    /// <summary>
    /// A Mercury-initiated gateway restart holds the reconnect: while any hold is open, this service dials nothing (the supervisor, a
    /// nudge and a direct <see cref="ConnectAsync"/> all wait), so the restart window passes without Mercury's socket reaching Hermes's
    /// session relay. Otherwise the relay (<c>hermes serve</c>, <c>web_server_session_relay.py</c> <c>_resolve_gateway</c>) starts its own
    /// <c>gateway run --sessions-only</c> when it finds none, and on a machine whose service is slow to start that stand-in takes the
    /// gateway lock before the full gateway. Holds count: the reconnect resumes when the last one is disposed.
    /// </summary>
    public bool ReconnectHeld { get { lock (_holdLock) return _holds > 0; } }

    public IDisposable HoldReconnect(string reason = "restart")
    {
        bool first;
        lock (_holdLock) { first = _holds++ == 0; if (first) _released = new(TaskCreationOptions.RunContinuationsAsynchronously); }
        if (first) Write($"gateway reconnect held for {reason}");
        return new Hold(this);
    }

    private void ReleaseHold()
    {
        TaskCompletionSource? released = null;
        lock (_holdLock)
        {
            if (_holds == 0) return;
            if (--_holds == 0) released = _released;
        }
        if (released is null) return;
        Write("gateway reconnect released");
        // The supervisor waits on this and reconnects at once, with its first (short) pause, not one that grew while held.
        released.TrySetResult();
    }

    private sealed class Hold(GatewayService owner) : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0) owner.ReleaseHold();
        }
    }

    private readonly Lock _holdLock = new();
    private int _holds;
    private TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>One connect attempt. Returns at once when another attempt is already running (never two at a time).</summary>
    public Task ConnectAsync(CancellationToken ct = default) => ConnectCoreAsync(ct, supervised: false);

    // One attempt's outcome for the log; a supervised failure is written by the retry loop, which knows the pause after it.
    private sealed record AttemptRecord(int Number, string Result, TimeSpan Took, string? Error, bool AfterNudge, TimeSpan? Down, bool Hello = false);

    private int _attempts;
    private bool _afterNudge;
    private DateTimeOffset? _upSince;

    private async Task<AttemptRecord?> ConnectCoreAsync(CancellationToken ct, bool supervised)
    {
        if (_disposed || ReconnectHeld || !_attempt.Wait(0, CancellationToken.None)) return null;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        // Since the link was last up (moved to the drop when a live link ends); null before the first connect.
        var downSince = State == GatewayState.Connected ? null : LastConnected;
        string result;
        try
        {
            Set(GatewayState.Connecting, null);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, _stop.Token);
            var limitAfter = Target is GatewayTarget.Remote ? RemoteConnectTimeout : LocalConnectTimeout;
            limit.CancelAfter(limitAfter);
            try
            {
                var channel = await _connector.ConnectAsync(Target, limit.Token, ReplayCursors).ConfigureAwait(false);
                var old = _channel;
                _channel = channel;
                channel.Closed += reason => OnClosed(channel, reason);
                ConnectDuration = clock.Elapsed;
                AuthRejected = false;
                if (channel.IsOpen)
                {
                    _upSince = DateTimeOffset.UtcNow;
                    result = "connected";
                    Set(GatewayState.Connected, null);
                }
                else
                {
                    result = "closed";
                    Set(GatewayState.Disconnected, "Gateway closed while connecting");
                }
                if (old is not null) _ = old.DisposeAsync().AsTask().ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && !_stop.IsCancellationRequested)
            {
                result = "timeout";
                Set(GatewayState.Failed, Target is GatewayTarget.Remote
                    ? $"No answer within {RemoteConnectTimeout.TotalSeconds:0} s; the machine may be asleep or offline."
                    : $"The local gateway gave no answer within {LocalConnectTimeout.TotalSeconds:0} s.");
            }
            catch (OperationCanceledException)
            {
                result = "cancelled";
                Set(GatewayState.Disconnected, null);
            }
            catch (Exception e)
            {
                AuthRejected = IsAuthRefusal(e);
                result = AuthRejected ? "refused" : "failed";
                Set(GatewayState.Failed, AuthRejected ? "The gateway refused the session token." : e.Message);
            }
        }
        finally { _attempt.Release(); }

        var connected = result == "connected";
        var attempt = new AttemptRecord(Interlocked.Increment(ref _attempts), result, clock.Elapsed, connected ? null : Error, _afterNudge,
            connected && downSince is { } since ? DateTimeOffset.UtcNow - since : null, connected && _channel?.HelloAnswered == true);
        _afterNudge = false;
        // Attempts count from the link's last up state.
        if (connected) _attempts = 0;
        if (!supervised || connected) { Log(attempt, null); return null; }
        return attempt;
    }

    // A live link ended: one line with how long it was up. A close while still connecting is that attempt's own result.
    private void OnClosed(GatewayChannel channel, Exception? reason)
    {
        if (!ReferenceEquals(_channel, channel)) return;
        var wasUp = State == GatewayState.Connected;
        var up = wasUp && _upSince is { } since ? DateTimeOffset.UtcNow - since : (TimeSpan?)null;
        Set(GatewayState.Disconnected, reason?.Message);
        if (wasUp) Write(GatewayConnectionLog.Drop(up, reason?.Message, Target));
    }

    private void Log(AttemptRecord a, TimeSpan? next) =>
        Write(GatewayConnectionLog.Attempt(a.Number, a.Result, a.Took, a.Error, next, a.AfterNudge, a.Down, Target, a.Hello));

    private void Write(string line)
    {
        Logged?.Invoke(line);
        Mercury.Core.Peers.PeerLog.Write(LogLabel ?? GatewayConnectionLog.HostLabel(Target), line);
    }

    /// <summary>
    /// Keeps this gateway connected: connects now, and after any drop retries with a growing pause (1 s doubling to
    /// 30 s, or <see cref="AuthRetry"/> after a refused token) until connected. One attempt at a time; ends with <see cref="DisposeAsync"/>.
    /// </summary>
    public void KeepConnected()
    {
        if (_disposed) return;
        lock (_attempt)
        {
            if (_supervisor is not null) return;
            System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += OnNetworkChanged;
            _supervisor = Task.Run(SuperviseAsync);
        }
    }

    /// <summary>The machine woke or its network changed: a pending retry goes now instead of after its pause.</summary>
    public void Nudge()
    {
        _nudged = true;
        try { _backoff?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private void OnNetworkChanged(object? sender, EventArgs e) => Nudge();

    private async Task SuperviseAsync()
    {
        var pause = FirstRetry;
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                // A restart holds the reconnect: no dial, however long the machine takes to bring its gateway back.
                if (ReconnectHeld)
                {
                    Task released;
                    lock (_holdLock) released = _released.Task;
                    await released.WaitAsync(_stop.Token).ConfigureAwait(false);
                    pause = FirstRetry;
                    continue;
                }
                var changed = _changeSignal;
                if (State == GatewayState.Connected) pause = FirstRetry;
                if (State is GatewayState.Connected or GatewayState.Connecting)
                {
                    await changed.Task.WaitAsync(_stop.Token).ConfigureAwait(false);
                    continue;
                }
                var attempt = await ConnectCoreAsync(_stop.Token, supervised: true).ConfigureAwait(false);
                if (State is GatewayState.Connected or GatewayState.Connecting)
                {
                    if (attempt is not null) Log(attempt, null);
                    continue;
                }
                var next = AuthRejected ? AuthRetry : pause;
                if (attempt is not null) Log(attempt, next);
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                _backoff = wait;
                if (_nudged) wait.Cancel();
                try { await _delay(next, wait.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!_stop.IsCancellationRequested) { pause = FirstRetry; _afterNudge = true; }
                finally { _backoff = null; _nudged = false; }
                pause = TimeSpan.FromTicks(Math.Min(pause.Ticks * 2, MaxRetry.Ticks));
            }
            catch (OperationCanceledException) { }
        }
    }

    /// <summary>A refused credential: an auth error, or an upgrade answered 401/403 (how a bad <c>?token=</c> shows).</summary>
    internal static bool IsAuthRefusal(Exception e) =>
        e is GatewayAuthException
        || e.InnerException is System.Net.WebSockets.WebSocketException { Message: var m }
            && (m.Contains("'401'", StringComparison.Ordinal) || m.Contains("'403'", StringComparison.Ordinal));

    private void Set(GatewayState state, string? error)
    {
        if (state == GatewayState.Connected || State == GatewayState.Connected) LastConnected = DateTimeOffset.UtcNow;
        State = state;
        Error = error;
        Interlocked.Exchange(ref _changeSignal, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        Changed?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_supervisor is not null) await _supervisor.ConfigureAwait(false);
        if (_channel is not null) await _channel.DisposeAsync().ConfigureAwait(false);
    }
}
