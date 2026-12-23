using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mercury.Core.Gateway;

/// <summary>
/// JSON-RPC 2.0 over one gateway connection: request/answer correlation, <c>event</c> notifications,
/// server-to-client requests and the <c>gateway.ping</c> heartbeat. One instance per socket; a dropped
/// socket ends it (reconnecting is the caller's, with a fresh ticket).
/// </summary>
public sealed class GatewayChannel : IGatewayRpc, IAsyncDisposable
{
    public static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(120);

    private readonly IMessageTransport _transport;
    private readonly ConcurrentDictionary<string, (string Method, TaskCompletionSource<JsonNode?> Answer)> _pending = new();
    private readonly TaskCompletionSource<JsonNode?> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _stop = new();
    private readonly TimeSpan _heartbeatInterval;
    private readonly TimeSpan _heartbeatDeadline;
    private long _sequence;
    private long _lastAliveTicks = Environment.TickCount64;
    private Task? _reader;
    private Task? _heartbeat;
    private Task? _wakeWatch;
    private readonly TimeSpan _wakeTick;
    private readonly TimeSpan _sleepGap;
    private readonly Func<DateTimeOffset> _wallClock;

    public GatewayChannel(IMessageTransport transport, TimeSpan? heartbeatInterval = null, TimeSpan? heartbeatDeadline = null,
        TimeSpan? wakeTick = null, TimeSpan? sleepGap = null, Func<DateTimeOffset>? wallClock = null)
    {
        _wakeTick = wakeTick ?? TimeSpan.FromSeconds(2);
        _sleepGap = sleepGap ?? TimeSpan.FromSeconds(30);
        _wallClock = wallClock ?? (() => DateTimeOffset.UtcNow);
        _transport = transport;
        _heartbeatInterval = heartbeatInterval ?? TimeSpan.FromSeconds(15);
        _heartbeatDeadline = heartbeatDeadline ?? TimeSpan.FromSeconds(45);
    }

    /// <summary>The local owner this channel reached; null for a remote server. REST to the owner mints its tickets here.</summary>
    public GatewayEndpoint? LocalEndpoint { get; init; }

    /// <summary>Every <c>event</c> notification, raised on the reader thread in arrival order.</summary>
    public event Action<GatewayEvent>? EventReceived;

    /// <summary>A request the gateway sent this client. Return true to claim it (answer later through
    /// <see cref="AnswerServerRequestAsync"/>); unclaimed requests are declined at once.</summary>
    public Func<GatewayServerRequest, bool>? ServerRequestReceived { get; set; }

    public Task AnswerServerRequestAsync(JsonNode id, JsonObject result) =>
        AnswerAsync(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result.DeepClone() });

    public Task DeclineServerRequestAsync(JsonNode id, int code, string message) =>
        AnswerAsync(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(),
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
        });

    /// <summary>Why the channel ended (null for a local dispose).</summary>
    public event Action<Exception?>? Closed;

    /// <summary>The <c>gateway.ready</c> payload once it arrives.</summary>
    public Task<JsonNode?> Ready => _ready.Task;

    public Task Completion => _closed.Task;

    public bool IsOpen => !_closed.Task.IsCompleted;

    /// <summary>Starts reading; waits for <c>gateway.ready</c>, announces this client, then starts the heartbeat.</summary>
    public async Task<JsonNode?> StartAsync(string clientName, string clientVersion, CancellationToken ct = default)
    {
        _reader = Task.Run(ReadLoopAsync, CancellationToken.None);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        JsonNode? ready;
        try { ready = await _ready.Task.WaitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new GatewayConnectException("Gateway sent no gateway.ready within 15 s");
        }
        // Without this a WebSocket peer counts as predating server requests, and every approval/clarify fails at once.
        await RequestAsync("client.capabilities", new JsonObject { ["server_requests"] = true }, ct: ct).ConfigureAwait(false);
        try
        {
            await RequestAsync("client.capabilities", new JsonObject
            {
                ["client"] = new JsonObject { ["name"] = clientName, ["version"] = clientVersion, ["kind"] = "desktop" },
            }, ct: ct).ConfigureAwait(false);
        }
        catch (GatewayRpcException) { } // An older gateway refuses the client label; attribution only.
        _wakeWatch = Task.Run(WakeWatchAsync, CancellationToken.None);
        if (ready?["heartbeat"]?.GetValueKind() == JsonValueKind.True)
            _heartbeat = Task.Run(HeartbeatLoopAsync, CancellationToken.None);
        return ready;
    }

    /// <summary>Test seam: runs between the open check and the request's registration, where a close can land.</summary>
    internal Action? BeforeRegister { get; set; }

    public async Task<JsonNode?> RequestAsync(string method, JsonObject? parameters = null, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        if (!IsOpen) throw new GatewayConnectException("Gateway disconnected before the request was sent; nothing was sent.");
        BeforeRegister?.Invoke();
        var id = $"m{Interlocked.Increment(ref _sequence)}";
        var answer = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = (method, answer);
        try
        {
            // A close that landed before the registration never saw this request, so it fails here instead of waiting out its timeout.
            if (!IsOpen) throw new GatewayConnectException("Gateway disconnected before the request was sent; nothing was sent.");
            var frame = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters ?? new JsonObject() };
            try { await _transport.SendAsync(frame.ToJsonString(), ct).ConfigureAwait(false); }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                throw new GatewayDisconnectedException("Gateway disconnected; the request's outcome is unknown.", e);
            }
            var result = await answer.Task.WaitAsync(timeout ?? DefaultRequestTimeout, ct).ConfigureAwait(false);
            return result;
        }
        catch (TimeoutException)
        {
            throw new GatewayRpcException(method, null, "request_timeout");
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task ReadLoopAsync()
    {
        Exception? reason = null;
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var message = await _transport.ReceiveAsync(_stop.Token).ConfigureAwait(false);
                if (message is null) { reason = new GatewayDisconnectedException("Gateway closed the connection"); break; }
                Interlocked.Exchange(ref _lastAliveTicks, Environment.TickCount64);
                // One frame per line: a message may carry several (JSON strings escape their newlines).
                foreach (var line in message.Split('\n'))
                    if (line.Length > 0) await HandleFrameAsync(line).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception e) { reason = e; }
        Close(reason);
    }

    internal async Task HandleFrameAsync(string line)
    {
        JsonObject frame;
        try { frame = JsonNode.Parse(line) as JsonObject ?? throw new JsonException("not an object"); }
        catch (JsonException) { return; }

        var id = frame["id"] is JsonValue idValue ? idValue.ToString() : null;
        var method = frame["method"]?.GetValue<string>();

        if (method is "event" && frame["params"] is JsonObject p && p["type"]?.GetValue<string>() is { } type)
        {
            var ev = new GatewayEvent(type, p["session_id"]?.GetValue<string>(), p["payload"], p);
            if (type == "gateway.ready") _ready.TrySetResult(ev.Payload);
            EventReceived?.Invoke(ev);
            return;
        }
        if (method is not null && id is not null)
        {
            var request = new GatewayServerRequest(frame["id"]!.DeepClone(), method, frame["params"] as JsonObject ?? []);
            // A shown session claims it and answers later; otherwise decline at once so another window can answer
            // (4404 for a prompt meant for a person, method-not-found for anything else).
            if (ServerRequestReceived?.Invoke(request) == true) return;
            var (code, message) = GatewayServerRequest.AsksAPerson(method) || GatewayServerRequest.IsWindowBridge(method) ? (GatewayServerRequest.NotShownCode, "not_shown") : (-32601, "unknown_method");
            await AnswerAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = request.Id.DeepClone(),
                ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
            }).ConfigureAwait(false);
            return;
        }
        if (id is not null && _pending.TryGetValue(id, out var waiting))
        {
            if (frame["error"] is JsonObject error)
            {
                var code = error["code"] is JsonValue c && c.TryGetValue<int>(out var n) ? n : (int?)null;
                var reason = error["message"]?.ToString() ?? "request_failed";
                waiting.Answer.TrySetException(new GatewayRpcException(waiting.Method, code, reason, error["data"]?.DeepClone()));
            }
            else waiting.Answer.TrySetResult(frame["result"]?.DeepClone());
        }
    }

    private async Task AnswerAsync(JsonObject frame)
    {
        try { await _transport.SendAsync(frame.ToJsonString(), _stop.Token).ConfigureAwait(false); }
        catch (Exception e) when (e is not OperationCanceledException) { }
    }

    private async Task HeartbeatLoopAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                await Task.Delay(_heartbeatInterval, _stop.Token).ConfigureAwait(false);
                var silent = TimeSpan.FromMilliseconds(Environment.TickCount64 - Interlocked.Read(ref _lastAliveTicks));
                if (silent >= _heartbeatDeadline)
                {
                    Close(new GatewayDisconnectedException($"Gateway silent for {silent.TotalSeconds:0} s"));
                    return;
                }
                _ = RequestAsync("gateway.ping", timeout: _heartbeatDeadline).ContinueWith(
                    t => _ = t.Exception, TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) { }
    }

    // A short tick whose wall-clock gap says the machine slept: the socket is dead (the peer gave up on it or the
    // network changed), so end the channel now instead of waiting up to the heartbeat deadline to notice.
    private async Task WakeWatchAsync()
    {
        try
        {
            var last = _wallClock();
            while (!_stop.IsCancellationRequested)
            {
                await Task.Delay(_wakeTick, _stop.Token).ConfigureAwait(false);
                var now = _wallClock();
                var gap = now - last;
                last = now;
                if (gap > _wakeTick + _sleepGap)
                {
                    Close(new GatewayDisconnectedException($"Machine slept for about {gap.TotalSeconds:0} s"));
                    return;
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private void Close(Exception? reason)
    {
        if (!_closed.TrySetResult()) return;
        _stop.Cancel();
        var failure = reason as GatewayDisconnectedException
            ?? new GatewayDisconnectedException("Gateway disconnected; the request's outcome is unknown.", reason);
        foreach (var pending in _pending.Values) pending.Answer.TrySetException(failure);
        _ready.TrySetException(new GatewayConnectException("Gateway closed before gateway.ready", reason));
        _ = _ready.Task.Exception;
        Closed?.Invoke(reason);
    }

    public async ValueTask DisposeAsync()
    {
        Close(null);
        await _transport.DisposeAsync().ConfigureAwait(false);
        if (_reader is not null) await _reader.ConfigureAwait(false);
        if (_heartbeat is not null) await _heartbeat.ConfigureAwait(false);
        if (_wakeWatch is not null) await _wakeWatch.ConfigureAwait(false);
        _stop.Dispose();
    }
}
