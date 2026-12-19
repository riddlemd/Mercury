using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

internal sealed class BridgeRpc : IGatewayRpc
{
    public FakeRpc Inner { get; } = new();
    public List<(JsonNode Id, JsonObject Result)> Answers { get; } = [];
    public List<(JsonNode Id, int Code, string Message)> Declines { get; } = [];
    private readonly SemaphoreSlim _sent = new(0);

    public Task<JsonNode?> RequestAsync(string method, JsonObject? parameters = null, TimeSpan? timeout = null, CancellationToken ct = default) =>
        Inner.RequestAsync(method, parameters, timeout, ct);

    public Task AnswerServerRequestAsync(JsonNode id, JsonObject result)
    {
        lock (Answers) Answers.Add((id.DeepClone(), (JsonObject)result.DeepClone()));
        _sent.Release();
        return Task.CompletedTask;
    }

    public Task DeclineServerRequestAsync(JsonNode id, int code, string message)
    {
        lock (Declines) Declines.Add((id.DeepClone(), code, message));
        _sent.Release();
        return Task.CompletedTask;
    }

    public Task<bool> SentAsync() => _sent.WaitAsync(TimeSpan.FromSeconds(5));
}

public class PreviewDriveWiringTests
{
    private static async Task<(BridgeRpc Rpc, ChatSession Session)> OpenAsync()
    {
        var rpc = new BridgeRpc();
        rpc.Inner.Answers["session.resume"] = _ => FakeRpc.Snapshot();
        rpc.Inner.Answers["session.transcript"] = _ => FakeRpc.Page(null, "q", "a");
        var session = new ChatSession(rpc, "default", "s1", true);
        await session.OpenAsync();
        return (rpc, session);
    }

    private static GatewayServerRequest Frame(string method, string id = "srq-1") =>
        new(JsonValue.Create(id), method, (JsonObject)JsonNode.Parse("""{"session_id":"s1","action":"elements"}""")!);

    [Fact]
    public async Task Given_a_window_that_answers_When_the_gateway_sends_preview_act_Then_the_chat_claims_it_and_answers_the_frame_with_the_value()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        GatewayServerRequest? seen = null;
        session.Bridge.Handler = (r, _) => { seen = r; return Task.FromResult<JsonObject?>(new JsonObject { ["value"] = "{\"success\":true}" }); };

        // When
        var claimed = session.ClaimRequest(Frame("preview.act"));
        await rpc.SentAsync();

        // Then
        Assert.True(claimed);
        Assert.Equal("preview.act", seen!.Method);
        var (id, result) = Assert.Single(rpc.Answers);
        Assert.Equal(("srq-1", "{\"success\":true}"), (id.GetValue<string>(), result["value"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Given_no_handler_When_the_gateway_sends_preview_read_Then_the_chat_leaves_it_unclaimed_for_the_channel_to_decline()
    {
        // Given
        var (rpc, session) = await OpenAsync();

        // When
        var claimed = session.ClaimRequest(Frame("preview.read"));

        // Then
        Assert.False(claimed);
        Assert.Empty(rpc.Answers);
    }

    [Fact]
    public async Task Given_a_handler_that_declines_When_a_frame_arrives_Then_the_frame_is_answered_not_shown()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        session.Bridge.Handler = (_, _) => Task.FromResult<JsonObject?>(null);

        // When
        session.ClaimRequest(Frame("preview.act"));
        await rpc.SentAsync();

        // Then
        var (_, code, _) = Assert.Single(rpc.Declines);
        Assert.Equal(GatewayServerRequest.NotShownCode, code);
    }

    [Fact]
    public async Task Given_a_handler_that_throws_When_a_frame_arrives_Then_the_agent_hears_the_failure_instead_of_waiting_out_its_deadline()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        session.Bridge.Handler = (_, _) => throw new InvalidOperationException("boom");

        // When
        session.ClaimRequest(Frame("preview.act"));
        await rpc.SentAsync();

        // Then
        var value = Assert.Single(rpc.Answers).Result["value"]!.GetValue<string>();
        Assert.Contains("boom", value);
        Assert.Contains("\"success\":false", value);
    }

    [Fact]
    public async Task Given_a_frame_in_flight_When_the_gateway_withdraws_it_Then_the_work_is_cancelled_and_no_answer_is_sent()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        var started = new TaskCompletionSource();
        var cancelled = new TaskCompletionSource();
        session.Bridge.Handler = async (_, ct) =>
        {
            started.SetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { cancelled.SetResult(); throw; }
            return null;
        };
        session.ClaimRequest(Frame("preview.act", "srq-9"));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // When
        session.HandleEvent(new GatewayEvent("request.cancel", "s1", JsonNode.Parse("""{"id":"srq-9","method":"preview.act","reason":"timeout"}"""), new JsonObject { ["session_id"] = "s1", ["type"] = "request.cancel" }));

        // Then
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(rpc.Answers);
        Assert.Empty(rpc.Declines);
    }

    [Fact]
    public async Task Given_a_started_channel_When_the_gateway_sends_preview_act_and_no_chat_claims_it_Then_the_client_declines_as_not_shown()
    {
        // Given
        var peer = new FakeTransport();
        peer.AutoAnswer();
        peer.PushReady();
        await using var channel = new GatewayChannel(peer);
        await channel.StartAsync("mercury", "0.1.0");
        peer.AutoAnswerOff();
        channel.ServerRequestReceived = _ => false;

        // When
        peer.Push("""{"jsonrpc":"2.0","id":"srq-5","method":"preview.act","params":{"session_id":"s1","action":"elements"}}""");

        // Then
        var answer = await peer.NextSentAsync();
        Assert.Equal(("srq-5", 4404), (answer["id"]?.GetValue<string>(), answer["error"]?["code"]?.GetValue<int>()));
    }

    [Fact]
    public async Task Given_a_started_channel_When_a_claimed_frame_is_declined_through_it_Then_one_error_frame_goes_back_with_the_id()
    {
        // Given
        var peer = new FakeTransport();
        peer.AutoAnswer();
        peer.PushReady();
        await using var channel = new GatewayChannel(peer);
        await channel.StartAsync("mercury", "0.1.0");
        peer.AutoAnswerOff();

        // When
        await channel.DeclineServerRequestAsync(JsonValue.Create("srq-6"), GatewayServerRequest.NotShownCode, "not_shown");

        // Then
        var answer = await peer.NextSentAsync();
        Assert.Equal(("srq-6", 4404, "not_shown"), (answer["id"]?.GetValue<string>(), answer["error"]?["code"]?.GetValue<int>(), answer["error"]?["message"]?.GetValue<string>()));
    }

    [Fact]
    public async Task Given_a_window_that_answers_When_the_gateway_sends_preview_read_Then_the_chat_claims_it_too()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        session.Bridge.Handler = (_, _) => Task.FromResult<JsonObject?>(new JsonObject { ["value"] = "" });

        // When
        var claimed = session.ClaimRequest(Frame("preview.read"));
        await rpc.SentAsync();

        // Then
        Assert.True(claimed);
        Assert.Equal("", Assert.Single(rpc.Answers).Result["value"]!.GetValue<string>());
    }

    [Fact]
    public async Task Given_a_frame_that_ignores_cancellation_When_the_gateway_withdraws_it_Then_its_late_answer_is_dropped()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        var release = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        session.Bridge.Handler = async (_, _) =>
        {
            started.SetResult();
            await release.Task;
            return new JsonObject { ["value"] = "late" };
        };
        session.ClaimRequest(Frame("preview.act", "srq-3"));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        session.HandleEvent(new GatewayEvent("request.cancel", "s1", JsonNode.Parse("""{"id":"srq-3"}"""), new JsonObject { ["session_id"] = "s1", ["type"] = "request.cancel" }));

        // When
        release.SetResult();
        await Task.Delay(300);

        // Then
        Assert.Empty(rpc.Answers);
    }

    [Fact]
    public async Task Given_a_frame_in_flight_When_the_same_request_id_arrives_again_Then_the_first_is_cancelled()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        var cancelledFirst = new TaskCompletionSource();
        var calls = 0;
        session.Bridge.Handler = async (_, ct) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) { cancelledFirst.SetResult(); throw; }
            }
            return new JsonObject { ["value"] = "second" };
        };
        session.ClaimRequest(Frame("preview.act", "srq-4"));
        for (var waited = 0; Volatile.Read(ref calls) == 0 && waited < 500; waited++) await Task.Delay(10);

        // When
        session.ClaimRequest(Frame("preview.act", "srq-4"));

        // Then
        await cancelledFirst.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await rpc.SentAsync();
        Assert.Equal("second", Assert.Single(rpc.Answers).Result["value"]!.GetValue<string>());
    }
}
