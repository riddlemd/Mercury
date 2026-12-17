using System.Text.Json.Nodes;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

public class GatewayChannelTests
{
    private static async Task<(FakeTransport Peer, GatewayChannel Channel)> StartedAsync(bool heartbeat = false,
        TimeSpan? interval = null, TimeSpan? deadline = null)
    {
        var peer = new FakeTransport();
        peer.AutoAnswer();
        peer.PushReady(heartbeat);
        var channel = new GatewayChannel(peer, interval, deadline);
        await channel.StartAsync("mercury", "0.1.0");
        return (peer, channel);
    }

    [Fact]
    public async Task Given_the_gateway_sends_ready_When_starting_Then_the_client_announces_server_requests_and_itself()
    {
        // Given
        var peer = new FakeTransport();
        peer.AutoAnswer();
        peer.PushReady();
        await using var channel = new GatewayChannel(peer);

        // When
        var ready = await channel.StartAsync("mercury", "0.1.0");

        // Then
        Assert.Equal("e1", ready?["replay_epoch"]?.GetValue<string>());
        var sent = peer.AllSent.ToArray();
        Assert.Contains(sent, f => f["method"]?.GetValue<string>() == "client.capabilities" && f["params"]?["server_requests"]?.GetValue<bool>() == true);
        Assert.Contains(sent, f => f["method"]?.GetValue<string>() == "client.capabilities" && f["params"]?["client"]?["name"]?.GetValue<string>() == "mercury");
    }

    [Fact]
    public async Task Given_the_peer_closes_before_ready_When_starting_Then_it_fails_to_connect_at_once()
    {
        // Given
        var peer = new FakeTransport();
        peer.CloseFromPeer();
        await using var channel = new GatewayChannel(peer);

        // When
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var error = await Record.ExceptionAsync(() => channel.StartAsync("mercury", "0.1.0"));

        // Then
        Assert.IsType<GatewayConnectException>(error);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"a closed socket fails at once, not at the ready timeout ({clock.Elapsed})");
    }

    [Fact]
    public async Task Given_a_request_in_flight_When_its_answer_arrives_Then_the_request_returns_the_result()
    {
        // Given
        var (peer, channel) = await StartedAsync();
        await using var _ = channel;
        peer.AutoAnswer(f => f["method"]?.GetValue<string>() == "session.list"
            ? new JsonObject { ["sessions"] = new JsonArray(new JsonObject { ["id"] = "s1" }) } : new JsonObject());

        // When
        var result = await channel.RequestAsync("session.list", new JsonObject { ["limit"] = 1 });

        // Then
        Assert.Equal("s1", result?["sessions"]?[0]?["id"]?.GetValue<string>());
        Assert.Contains(peer.AllSent, f => f["method"]?.GetValue<string>() == "session.list" && f["params"]?["limit"]?.GetValue<int>() == 1);
    }

    [Fact]
    public async Task Given_a_request_in_flight_When_the_gateway_answers_an_error_Then_the_request_throws_its_code_and_reason()
    {
        // Given
        var (peer, channel) = await StartedAsync();
        await using var _ = channel;
        peer.AutoAnswerOff();
        var request = channel.RequestAsync("session.resume");
        var sent = await peer.NextSentAsync();

        // When
        peer.Push(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = sent["id"]!.DeepClone(), ["error"] = new JsonObject { ["code"] = 4004, ["message"] = "session_not_found" } });

        // Then
        var error = await Assert.ThrowsAsync<GatewayRpcException>(() => request);
        Assert.Equal(("session.resume", 4004, "session_not_found"), (error.Method, error.Code, error.Reason));
    }

    [Fact]
    public async Task Given_a_started_channel_When_an_event_arrives_Then_it_is_raised_with_type_session_and_payload()
    {
        // Given
        var (peer, channel) = await StartedAsync();
        await using var _ = channel;
        var received = new TaskCompletionSource<GatewayEvent>();
        channel.EventReceived += e => { if (e.Type == "message.delta") received.TrySetResult(e); };

        // When
        peer.Push("""{"jsonrpc":"2.0","method":"event","params":{"type":"message.delta","session_id":"s1","payload":{"text":"hi"}}}""");

        // Then
        var ev = await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(("s1", "hi"), (ev.SessionId, ev.Payload?["text"]?.GetValue<string>()));
    }

    [Fact]
    public async Task Given_one_message_holding_two_frames_When_it_arrives_Then_both_events_are_raised()
    {
        // Given
        var (peer, channel) = await StartedAsync();
        await using var _ = channel;
        var types = new List<string>();
        var both = new TaskCompletionSource();
        channel.EventReceived += e => { lock (types) { types.Add(e.Type); if (types.Count == 2) both.TrySetResult(); } };

        // When
        peer.Push("""{"jsonrpc":"2.0","method":"event","params":{"type":"a"}}""" + "\n" + """{"jsonrpc":"2.0","method":"event","params":{"type":"b"}}""");

        // Then
        await both.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(["a", "b"], types);
    }

    [Fact]
    public async Task Given_a_started_channel_When_the_gateway_sends_an_unknown_request_Then_the_client_answers_method_not_found_with_its_id()
    {
        // Given
        var (peer, channel) = await StartedAsync();
        await using var _ = channel;
        peer.AutoAnswerOff();

        // When
        peer.Push("""{"jsonrpc":"2.0","id":"srv-7","method":"preview.open","params":{}}""");

        // Then
        var answer = await peer.NextSentAsync();
        Assert.Equal(("srv-7", -32601), (answer["id"]?.GetValue<string>(), answer["error"]?["code"]?.GetValue<int>()));
    }

    [Fact]
    public async Task Given_no_shown_session_claims_it_When_an_approval_request_arrives_Then_the_client_declines_as_not_shown()
    {
        // Given
        var (peer, channel) = await StartedAsync();
        await using var _ = channel;
        peer.AutoAnswerOff();
        channel.ServerRequestReceived = _ => false;

        // When
        peer.Push("""{"jsonrpc":"2.0","id":"srv-8","method":"approval","params":{"session_id":"s1","request_id":"q1"}}""");

        // Then
        var answer = await peer.NextSentAsync();
        Assert.Equal(("srv-8", 4404), (answer["id"]?.GetValue<string>(), answer["error"]?["code"]?.GetValue<int>()));
    }

    [Fact]
    public async Task Given_a_session_claims_an_approval_When_it_answers_Then_one_result_frame_goes_back_with_the_requests_id()
    {
        // Given
        var (peer, channel) = await StartedAsync();
        await using var _ = channel;
        peer.AutoAnswerOff();
        var claimed = new TaskCompletionSource<GatewayServerRequest>();
        channel.ServerRequestReceived = r => claimed.TrySetResult(r);
        peer.Push("""{"jsonrpc":"2.0","id":"srv-9","method":"approval","params":{"session_id":"s1","request_id":"q1"}}""");
        var request = await claimed.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // When
        await channel.AnswerServerRequestAsync(request.Id, new JsonObject { ["choice"] = "once" });

        // Then
        var answer = await peer.NextSentAsync();
        Assert.Equal(("srv-9", "once", false), (answer["id"]?.GetValue<string>(), answer["result"]?["choice"]?.GetValue<string>(), answer.ContainsKey("error")));
        Assert.Equal(("approval", "s1"), (request.Method, request.SessionId));
    }

    [Fact]
    public async Task Given_a_request_in_flight_When_the_peer_closes_Then_the_request_fails_as_disconnected()
    {
        // Given
        var (peer, channel) = await StartedAsync();
        await using var _ = channel;
        peer.AutoAnswerOff();
        var request = channel.RequestAsync("prompt.submit");
        await peer.NextSentAsync();

        // When
        peer.CloseFromPeer();

        // Then
        await Assert.ThrowsAsync<GatewayDisconnectedException>(() => request);
        Assert.False(channel.IsOpen);
    }

    [Fact]
    public async Task Given_a_heartbeat_gateway_that_goes_silent_When_the_deadline_passes_Then_the_channel_closes()
    {
        // Given
        var (peer, channel) = await StartedAsync(heartbeat: true, interval: TimeSpan.FromMilliseconds(50), deadline: TimeSpan.FromMilliseconds(300));
        await using var _ = channel;
        peer.AutoAnswerOff();

        // When
        await channel.Completion.WaitAsync(TimeSpan.FromSeconds(5));

        // Then
        Assert.False(channel.IsOpen);
        Assert.Contains(peer.AllSent, f => f["method"]?.GetValue<string>() == "gateway.ping");
    }

    [Fact]
    public async Task Given_a_heartbeat_gateway_that_answers_pings_When_the_deadline_passes_Then_the_channel_stays_open()
    {
        // Given
        var (peer, channel) = await StartedAsync(heartbeat: true, interval: TimeSpan.FromMilliseconds(50), deadline: TimeSpan.FromMilliseconds(300));
        await using var _ = channel;

        // When
        await Task.Delay(800);

        // Then
        Assert.True(channel.IsOpen);
    }
}
