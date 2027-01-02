using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

/// <summary>An in-memory gateway peer: tests push frames in and read what the client sent.</summary>
internal sealed class FakeTransport : IMessageTransport
{
    private readonly Channel<string?> _incoming = Channel.CreateUnbounded<string?>();
    private readonly Channel<JsonObject> _sent = Channel.CreateUnbounded<JsonObject>();

    public ConcurrentQueue<JsonObject> AllSent { get; } = new();

    public void Push(string message) => _incoming.Writer.TryWrite(message);

    public void Push(JsonObject frame) => Push(frame.ToJsonString());

    public void PushReady(bool heartbeat = false) => Push(new JsonObject
    {
        ["jsonrpc"] = "2.0", ["method"] = "event",
        ["params"] = new JsonObject { ["type"] = "gateway.ready", ["payload"] = new JsonObject { ["heartbeat"] = heartbeat, ["replay_epoch"] = "e1" } },
    });

    public void CloseFromPeer() => _incoming.Writer.TryWrite(null);

    /// <summary>The next frame the client sent, within 5 s.</summary>
    public async Task<JsonObject> NextSentAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        return await _sent.Reader.ReadAsync(timeout.Token);
    }

    /// <summary>Answers every request the client sends with an empty result, until told to stop.</summary>
    public void AutoAnswer(Func<JsonObject, JsonNode?>? result = null) => _autoAnswer = result ?? (_ => new JsonObject());

    public void AutoAnswerOff() => _autoAnswer = null;

    private Func<JsonObject, JsonNode?>? _autoAnswer;

    /// <summary>Answers a request with a JSON-RPC error instead when <paramref name="error"/> returns one (e.g. -32601 for a method an older gateway lacks).</summary>
    public void AutoFail(Func<JsonObject, JsonObject?> error) => _autoFail = error;

    private Func<JsonObject, JsonObject?>? _autoFail;

    public Task SendAsync(string message, CancellationToken ct)
    {
        var frame = (JsonObject)JsonNode.Parse(message)!;
        AllSent.Enqueue(frame);
        if (_autoFail?.Invoke(frame) is { } error && frame["id"] is not null)
            Push(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = frame["id"]!.DeepClone(), ["error"] = error });
        else if (_autoAnswer is { } answer && frame["method"] is not null && frame["id"] is not null)
            Push(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = frame["id"]!.DeepClone(), ["result"] = answer(frame) });
        else _sent.Writer.TryWrite(frame);
        return Task.CompletedTask;
    }

    public async Task<string?> ReceiveAsync(CancellationToken ct) => await _incoming.Reader.ReadAsync(ct);

    public ValueTask DisposeAsync()
    {
        _incoming.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }
}
