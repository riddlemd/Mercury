using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;
using Mercury.Core.Sessions;
using Mercury.Core.Tabs;

namespace Mercury.Tests;

/// <summary>
/// A local gateway whose every dial is a fresh fake peer: its ready frame may advertise <c>resumed_handshake</c>, and each
/// peer answers through <see cref="Answer"/> (or fails through <see cref="Fail"/>), told which dial it is (0 = first).
/// </summary>
internal sealed class HelloGateway
{
    public List<FakeTransport> Peers { get; } = [];

    /// <summary>What the ready frame of dial N advertises; by default every dial serves the fold and pages replays.</summary>
    public Func<int, bool> ResumedHandshake { get; set; } = _ => true;

    public Func<int, JsonObject, JsonNode?>? Answer { get; set; }

    public Func<int, JsonObject, JsonObject?>? Fail { get; set; }

    public GatewayService Service()
    {
        var connector = new GatewayConnector(null,
            ensure: (_, _) => Task.FromResult(new GatewayEnsureResult
            {
                State = "ready",
                Endpoint = new GatewayEndpoint { ApiOrigin = "http://127.0.0.1:1", InstanceId = "i", ProfileId = "/p", RuntimeProtocol = 1, Capabilities = ["session-authority-v1"] },
            }),
            dialLocal: (_, _) =>
            {
                var peer = new FakeTransport();
                int index;
                lock (Peers) { index = Peers.Count; Peers.Add(peer); }
                peer.AutoFail(frame => Fail?.Invoke(index, frame));
                peer.AutoAnswer(frame => Answer?.Invoke(index, frame) ?? Default(frame));
                peer.Push(Ready(ResumedHandshake(index)));
                return Task.FromResult<IMessageTransport>(peer);
            });
        return new GatewayService(new GatewayTarget.Local(), connector, async (_, _) => await Task.Yield());
    }

    public static JsonObject Ready(bool resumed) => new()
    {
        ["jsonrpc"] = "2.0", ["method"] = "event",
        ["params"] = new JsonObject
        {
            ["type"] = "gateway.ready",
            ["payload"] = new JsonObject { ["replay_epoch"] = "e1", ["resumed_handshake"] = resumed, ["replay_paging"] = resumed, ["session_authority"] = true },
        },
    };

    public static string? Method(JsonObject frame) => frame["method"]?.GetValue<string>();

    /// <summary>The chat everyone opens: runtime rt-1 for stored chat-1, idle at seq 5 in epoch ep.</summary>
    public static JsonObject Snapshot(long lastSeq = 5, string runtime = "rt-1", string epoch = "ep", JsonArray? openRequests = null)
    {
        var snap = new JsonObject
        {
            ["session_id"] = runtime, ["stored_session_id"] = "chat-1", ["subscription_id"] = "sub-" + Guid.NewGuid().ToString("N")[..6],
            ["replay_epoch"] = epoch, ["last_sequence"] = lastSeq, ["execution_generation"] = 1, ["running"] = false,
        };
        if (openRequests is not null) snap["open_requests"] = openRequests;
        return snap;
    }

    public static JsonNode? Default(JsonObject frame) => Method(frame) switch
    {
        "session.resume" => Snapshot(),
        "session.transcript" => new JsonObject { ["rows"] = new JsonArray(new JsonObject { ["role"] = "user", ["text"] = "hello", ["row_id"] = 1 }) },
        _ => new JsonObject(),
    };

    public static JsonObject Event(string type, long seq, JsonObject payload) => new()
    {
        ["type"] = type, ["session_id"] = "rt-1", ["seq"] = seq, ["replay_epoch"] = "ep", ["execution_generation"] = 1, ["payload"] = payload,
    };

    /// <summary>One whole reply (start, one delta, complete) at seqs from..from+2.</summary>
    public static JsonObject[] Reply(long from, string text) =>
    [
        Event("message.start", from, new JsonObject { ["turn_id"] = "t" + from }),
        Event("message.delta", from + 1, new JsonObject { ["text"] = text, ["turn_id"] = "t" + from, ["segment"] = 0, ["offset"] = 0 }),
        Event("message.complete", from + 2, new JsonObject { ["text"] = text, ["status"] = "complete", ["turn_id"] = "t" + from }),
    ];

    public static JsonObject Window(long latest, IEnumerable<JsonObject> events, string sid = "rt-1", bool more = false, string? error = null, bool snapshotRequired = false)
    {
        var w = new JsonObject
        {
            ["session_id"] = sid, ["events"] = new JsonArray([.. events.Select(e => e.DeepClone())]), ["latest_seq"] = latest, ["last_sequence"] = latest,
            ["epoch"] = "ep", ["replay_epoch"] = "ep", ["truncated"] = false, ["snapshot_required"] = snapshotRequired, ["count"] = 0,
        };
        if (more) w["more"] = true;
        w["error"] = error;
        return w;
    }

    public static JsonObject HelloAnswer(JsonArray? openRequests = null, params JsonObject[] windows) => new()
    {
        ["capabilities_result"] = new JsonObject(), ["skin_etag"] = "", ["per_session_replay"] = new JsonArray([.. windows]),
        ["open_requests"] = openRequests ?? [],
    };

    public static JsonObject ApprovalFrame(string id) => new()
    {
        ["id"] = id, ["method"] = "approval",
        ["params"] = new JsonObject { ["session_id"] = "rt-1", ["request_id"] = "q-" + id, ["command"] = "rm -rf build" },
    };

    public static JsonObject NoSuchMethod() => new() { ["code"] = -32601, ["message"] = "unknown_method" };
}

public class ClientHelloChannelTests
{
    private static JsonObject[] Sent(FakeTransport peer) => [.. peer.AllSent];

    [Fact]
    public async Task Given_a_ready_that_serves_the_fold_and_chats_to_catch_up_When_starting_Then_the_first_frame_is_one_client_hello_with_every_cursor_and_no_capabilities_call()
    {
        // Given
        var peer = new FakeTransport();
        peer.AutoAnswer(f => HelloGateway.Method(f) == "client.hello" ? HelloGateway.HelloAnswer(null, HelloGateway.Window(7, [])) : new JsonObject());
        peer.Push(HelloGateway.Ready(resumed: true));
        await using var channel = new GatewayChannel(peer);
        ReplayCursor[] cursors = [new("rt-1", 7, "ep", null), new("rt-2", 3, null, "work")];

        // When
        await channel.StartAsync("mercury", "1.0", cursors: () => cursors);

        // Then
        var first = Sent(peer)[0];
        Assert.Equal("client.hello", HelloGateway.Method(first));
        Assert.DoesNotContain(Sent(peer), f => HelloGateway.Method(f) == "client.capabilities");
        var p = first["params"]!;
        Assert.Equal(7, p["watermarks"]!["rt-1"]!.GetValue<long>());
        Assert.Equal(3, p["watermarks"]!["rt-2"]!.GetValue<long>());
        Assert.Equal("ep", p["session_epochs"]!["rt-1"]!.GetValue<string>());
        Assert.Null(p["session_epochs"]!["rt-2"]);
        Assert.Equal("work", p["session_profiles"]!["rt-2"]!.GetValue<string>());
        Assert.True(p["capabilities"]!["server_requests"]!.GetValue<bool>());
        Assert.Equal("desktop", p["capabilities"]!["client"]!["kind"]!.GetValue<string>());
        Assert.Equal(GatewayHello.ReplayBudgetBytes, p["replay_budget_bytes"]!.GetValue<int>());
        Assert.True(channel.HelloAnswered);
        Assert.NotNull(channel.TakeHello()?.WindowFor("rt-1"));
        Assert.Null(channel.TakeHello());
    }

    [Fact]
    public async Task Given_a_ready_without_resumed_handshake_When_starting_with_cursors_Then_no_hello_is_sent_and_the_capabilities_calls_go_out()
    {
        // Given
        var peer = new FakeTransport();
        peer.AutoAnswer();
        peer.Push(HelloGateway.Ready(resumed: false));
        await using var channel = new GatewayChannel(peer);

        // When
        await channel.StartAsync("mercury", "1.0", cursors: () => [new("rt-1", 7, "ep", null)]);

        // Then
        Assert.DoesNotContain(Sent(peer), f => HelloGateway.Method(f) == "client.hello");
        Assert.Equal(2, Sent(peer).Count(f => HelloGateway.Method(f) == "client.capabilities"));
        Assert.False(channel.HelloAnswered);
        Assert.Null(channel.TakeHello());
    }

    [Fact]
    public async Task Given_a_gateway_that_refuses_client_hello_When_starting_Then_it_falls_back_to_the_capabilities_calls_on_the_same_socket()
    {
        // Given
        var peer = new FakeTransport();
        peer.AutoFail(f => HelloGateway.Method(f) == "client.hello" ? HelloGateway.NoSuchMethod() : null);
        peer.AutoAnswer();
        peer.Push(HelloGateway.Ready(resumed: true));
        await using var channel = new GatewayChannel(peer);

        // When
        await channel.StartAsync("mercury", "1.0", cursors: () => [new("rt-1", 7, "ep", null)]);

        // Then
        Assert.Equal(["client.hello", "client.capabilities", "client.capabilities"], Sent(peer).Select(HelloGateway.Method).Take(3));
        Assert.True(channel.IsOpen);
        Assert.False(channel.HelloAnswered);
        Assert.Null(channel.TakeHello());
    }

    [Fact]
    public async Task Given_no_chat_to_catch_up_When_starting_against_a_gateway_that_serves_the_fold_Then_it_announces_itself_the_old_way()
    {
        // Given
        var peer = new FakeTransport();
        peer.AutoAnswer();
        peer.Push(HelloGateway.Ready(resumed: true));
        await using var channel = new GatewayChannel(peer);

        // When
        await channel.StartAsync("mercury", "1.0", cursors: () => []);

        // Then
        Assert.DoesNotContain(Sent(peer), f => HelloGateway.Method(f) == "client.hello");
        Assert.Equal(2, Sent(peer).Count(f => HelloGateway.Method(f) == "client.capabilities"));
    }

    [Fact]
    public void Given_more_cursors_than_a_hello_carries_When_building_its_params_Then_the_first_256_go_in_order_and_a_repeat_keeps_the_first()
    {
        // Given
        var cursors = Enumerable.Range(0, 300).Select(i => new ReplayCursor($"s{i}", i, null, null)).Prepend(new ReplayCursor("s5", 1, null, null));

        // When
        var p = GatewayHello.Params(cursors, new JsonObject(), paging: false);

        // Then
        var watermarks = (JsonObject)p["watermarks"]!;
        Assert.Equal(GatewayHello.MaxSessions, watermarks.Count);
        Assert.Equal("s5", watermarks.First().Key);
        Assert.Equal(1, watermarks["s5"]!.GetValue<long>());
        Assert.False(p.ContainsKey("replay_budget_bytes"));
        Assert.False(p.ContainsKey("session_epochs"));
    }

    [Fact]
    public void Given_a_hello_answer_with_a_request_listed_twice_When_parsed_Then_it_is_redelivered_once()
    {
        // Given
        var answer = HelloGateway.HelloAnswer([HelloGateway.ApprovalFrame("r1"), HelloGateway.ApprovalFrame("r1"), HelloGateway.ApprovalFrame("r2")]);

        // When
        var hello = GatewayHello.Parse(answer, paging: false);

        // Then
        Assert.Equal(["r1", "r2"], hello!.OpenRequests.Select(r => r.Id.ToString()));
    }
}

public class ClientHelloReconnectTests
{
    private static async Task<(HelloGateway Gateway, GatewayService Service, TabStore Tabs, ChatHub Hub, ChatSession Session)> OpenChatAsync(HelloGateway gateway)
    {
        var service = gateway.Service();
        await service.ConnectAsync();
        var tabs = new TabStore();
        var hub = new ChatHub(service, tabs);
        var tab = tabs.OpenSession(new SessionRef("default", "chat-1"), "Chat");
        var session = hub.Get(tab.Id)!;
        await session.OpenAsync();
        return (gateway, service, tabs, hub, session);
    }

    private static int Count(FakeTransport peer, string method) => peer.AllSent.Count(f => HelloGateway.Method(f) == method);

    private static async Task ReconnectAsync(HelloGateway gateway, GatewayService service, ChatSession session)
    {
        var before = session.SubscriptionId;
        service.KeepConnected();
        gateway.Peers[0].CloseFromPeer();
        Assert.True(await ScriptedGateway.UntilAsync(() => gateway.Peers.Count == 2 && service.State == GatewayState.Connected));
        Assert.True(await ScriptedGateway.UntilAsync(() => session.SubscriptionId is { } s && s != before && session.State == ChatLoadState.Ready));
    }

    private static string[] Texts(ChatSession session) => [.. session.Messages.Select(m => m.PlainText)];

    [Fact]
    public async Task Given_an_open_chat_When_the_gateway_reconnects_with_client_hello_Then_the_missed_reply_is_applied_once_without_re_reading_the_transcript()
    {
        // Given
        var gateway = new HelloGateway();
        gateway.Answer = (dial, f) => (dial, HelloGateway.Method(f)) switch
        {
            (1, "client.hello") => HelloGateway.HelloAnswer(null, HelloGateway.Window(8, HelloGateway.Reply(6, "missed reply"))),
            (1, "session.resume") => HelloGateway.Snapshot(lastSeq: 8),
            _ => null,
        };
        var (_, service, _, hub, session) = await OpenChatAsync(gateway);
        using var _ = hub;
        await using var __ = service;

        var shown = session.Messages[0];

        // When
        await ReconnectAsync(gateway, service, session);

        // Then
        var hello = gateway.Peers[1].AllSent.First();
        Assert.Equal("client.hello", HelloGateway.Method(hello));
        Assert.Equal(5, hello["params"]!["watermarks"]!["rt-1"]!.GetValue<long>());
        Assert.Equal("ep", hello["params"]!["session_epochs"]!["rt-1"]!.GetValue<string>());
        Assert.Equal(0, Count(gateway.Peers[1], "client.capabilities"));
        // A caught-up chat keeps the bubbles it showed; a re-read builds new ones (a reply with no prompt here may still
        // read the newest page to merge the person's row in, as it does live).
        Assert.Same(shown, session.Messages[0]);
        Assert.Equal(0, Count(gateway.Peers[1], "session.events.since"));
        Assert.Equal(1, Count(gateway.Peers[1], "session.resume"));
        Assert.Equal(["hello", "missed reply"], Texts(session));
        Assert.Equal(new ReplayCursor("rt-1", 8, "ep", null), session.ReconnectCursor());
    }

    [Fact]
    public async Task Given_a_gateway_that_refuses_client_hello_When_it_reconnects_Then_the_chat_is_re_read_and_resumed_as_before_and_shows_once()
    {
        // Given
        var gateway = new HelloGateway { Fail = (dial, f) => dial == 1 && HelloGateway.Method(f) == "client.hello" ? HelloGateway.NoSuchMethod() : null };
        var (_, service, _, hub, session) = await OpenChatAsync(gateway);
        using var _ = hub;
        await using var __ = service;

        var shown = session.Messages[0];

        // When
        await ReconnectAsync(gateway, service, session);

        // Then
        Assert.Equal(1, Count(gateway.Peers[1], "client.hello"));
        Assert.Equal(2, Count(gateway.Peers[1], "client.capabilities"));
        Assert.Equal(1, Count(gateway.Peers[1], "session.transcript"));
        Assert.NotSame(shown, session.Messages[0]);
        Assert.Equal(1, Count(gateway.Peers[1], "session.resume"));
        Assert.Equal(["hello"], Texts(session));
    }

    [Fact]
    public async Task Given_a_ready_without_resumed_handshake_When_it_reconnects_Then_no_hello_goes_out_and_the_chat_is_re_read()
    {
        // Given
        var gateway = new HelloGateway { ResumedHandshake = dial => false };
        var (_, service, _, hub, session) = await OpenChatAsync(gateway);
        using var _ = hub;
        await using var __ = service;

        var shown = session.Messages[0];

        // When
        await ReconnectAsync(gateway, service, session);

        // Then
        Assert.Equal(0, Count(gateway.Peers[1], "client.hello"));
        Assert.Equal(1, Count(gateway.Peers[1], "session.transcript"));
        Assert.NotSame(shown, session.Messages[0]);
        Assert.Equal(["hello"], Texts(session));
    }

    [Fact]
    public async Task Given_a_hello_window_cut_by_the_byte_budget_When_it_reconnects_Then_the_rest_is_read_with_events_since_from_the_last_seq()
    {
        // Given
        var reply = HelloGateway.Reply(6, "long reply");
        var gateway = new HelloGateway();
        gateway.Answer = (dial, f) => (dial, HelloGateway.Method(f)) switch
        {
            (1, "client.hello") => HelloGateway.HelloAnswer(null, HelloGateway.Window(8, reply.Take(1), more: true)),
            (1, "session.events.since") => HelloGateway.Window(8, reply.Skip(1)),
            (1, "session.resume") => HelloGateway.Snapshot(lastSeq: 8),
            _ => null,
        };
        var (_, service, _, hub, session) = await OpenChatAsync(gateway);
        using var _ = hub;
        await using var __ = service;

        var shown = session.Messages[0];

        // When
        await ReconnectAsync(gateway, service, session);

        // Then
        var since = gateway.Peers[1].AllSent.Single(f => HelloGateway.Method(f) == "session.events.since")["params"]!;
        Assert.Equal(6, since["last_sequence"]!.GetValue<long>());
        Assert.Equal("ep", since["replay_epoch"]!.GetValue<string>());
        Assert.Equal(GatewayHello.ReplayBudgetBytes, since["max_bytes"]!.GetValue<int>());
        // A caught-up chat keeps the bubbles it showed; a re-read builds new ones (a reply with no prompt here may still
        // read the newest page to merge the person's row in, as it does live).
        Assert.Same(shown, session.Messages[0]);
        Assert.Equal(["hello", "long reply"], Texts(session));
    }

    [Fact]
    public async Task Given_events_after_the_hello_answered_When_the_resume_is_ahead_Then_the_gap_is_read_once_and_nothing_is_painted_twice()
    {
        // Given
        var reply = HelloGateway.Reply(6, "racing reply");
        var gateway = new HelloGateway();
        gateway.Answer = (dial, f) => (dial, HelloGateway.Method(f)) switch
        {
            (1, "client.hello") => HelloGateway.HelloAnswer(null, HelloGateway.Window(6, reply.Take(1))),
            // The gap read repeats seq 6 too: a replay of a frame already applied is fenced by its seq.
            (1, "session.events.since") => HelloGateway.Window(8, reply),
            (1, "session.resume") => HelloGateway.Snapshot(lastSeq: 8),
            _ => null,
        };
        var (_, service, _, hub, session) = await OpenChatAsync(gateway);
        using var _ = hub;
        await using var __ = service;

        var shown = session.Messages[0];

        // When
        await ReconnectAsync(gateway, service, session);

        // Then
        Assert.Equal(1, Count(gateway.Peers[1], "session.events.since"));
        Assert.Equal(6, gateway.Peers[1].AllSent.Single(f => HelloGateway.Method(f) == "session.events.since")["params"]!["last_sequence"]!.GetValue<long>());
        Assert.Equal(["hello", "racing reply"], Texts(session));
        // A caught-up chat keeps the bubbles it showed; a re-read builds new ones (a reply with no prompt here may still
        // read the newest page to merge the person's row in, as it does live).
        Assert.Same(shown, session.Messages[0]);
    }

    [Theory]
    [InlineData("not_found")]
    [InlineData("permission_denied")]
    [InlineData("profile_mismatch")]
    [InlineData("invalid_params")]
    public async Task Given_a_hello_window_refused_for_this_chat_When_it_reconnects_Then_only_that_chat_takes_the_per_session_path(string error)
    {
        // Given
        var gateway = new HelloGateway();
        gateway.Answer = (dial, f) => (dial, HelloGateway.Method(f)) switch
        {
            (1, "client.hello") => HelloGateway.HelloAnswer(null, HelloGateway.Window(0, [], error: error)),
            _ => null,
        };
        var (_, service, _, hub, session) = await OpenChatAsync(gateway);
        using var _ = hub;
        await using var __ = service;

        var shown = session.Messages[0];

        // When
        await ReconnectAsync(gateway, service, session);

        // Then
        Assert.Equal(1, Count(gateway.Peers[1], "client.hello"));
        Assert.Equal(1, Count(gateway.Peers[1], "session.transcript"));
        Assert.NotSame(shown, session.Messages[0]);
        Assert.Equal(1, Count(gateway.Peers[1], "session.resume"));
        Assert.Equal(["hello"], Texts(session));
    }

    [Fact]
    public async Task Given_a_chat_whose_session_is_gone_When_the_hello_says_not_found_and_the_resume_fails_Then_it_shows_the_attach_error_and_holds_no_cursor()
    {
        // Given
        var gateway = new HelloGateway();
        gateway.Answer = (dial, f) => dial == 1 && HelloGateway.Method(f) == "client.hello" ? HelloGateway.HelloAnswer(null, HelloGateway.Window(0, [], error: "not_found")) : null;
        gateway.Fail = (dial, f) => dial == 1 && HelloGateway.Method(f) == "session.resume" ? new JsonObject { ["code"] = 4004, ["message"] = "not_found" } : null;
        var (_, service, _, hub, session) = await OpenChatAsync(gateway);
        using var _ = hub;
        await using var __ = service;

        // When
        service.KeepConnected();
        gateway.Peers[0].CloseFromPeer();
        Assert.True(await ScriptedGateway.UntilAsync(() => gateway.Peers.Count == 2 && session.Error is not null && Count(gateway.Peers[1], "session.resume") >= 1));

        // Then
        Assert.Contains("Couldn't attach", session.Error);
        Assert.Null(session.ReconnectCursor());
        Assert.Equal(["hello"], Texts(session));
    }

    [Fact]
    public async Task Given_a_hello_window_that_needs_a_snapshot_When_it_reconnects_Then_the_chat_is_re_read()
    {
        // Given
        var gateway = new HelloGateway();
        gateway.Answer = (dial, f) => dial == 1 && HelloGateway.Method(f) == "client.hello" ? HelloGateway.HelloAnswer(null, HelloGateway.Window(900, [], snapshotRequired: true)) : null;
        var (_, service, _, hub, session) = await OpenChatAsync(gateway);
        using var _ = hub;
        await using var __ = service;

        var shown = session.Messages[0];

        // When
        await ReconnectAsync(gateway, service, session);

        // Then
        Assert.Equal(1, Count(gateway.Peers[1], "session.transcript"));
        Assert.NotSame(shown, session.Messages[0]);
        Assert.Equal(["hello"], Texts(session));
    }

    [Fact]
    public async Task Given_a_page_refused_while_catching_up_When_it_reconnects_Then_the_chat_is_re_read_and_the_partial_replay_is_not_kept()
    {
        // Given
        var reply = HelloGateway.Reply(6, "half");
        var gateway = new HelloGateway();
        gateway.Answer = (dial, f) => dial == 1 && HelloGateway.Method(f) == "client.hello" ? HelloGateway.HelloAnswer(null, HelloGateway.Window(8, reply.Take(2), more: true)) : null;
        gateway.Fail = (dial, f) => dial == 1 && HelloGateway.Method(f) == "session.events.since" ? new JsonObject { ["code"] = 5000, ["message"] = "storage_unavailable" } : null;
        var (_, service, _, hub, session) = await OpenChatAsync(gateway);
        using var _ = hub;
        await using var __ = service;

        var shown = session.Messages[0];

        // When
        await ReconnectAsync(gateway, service, session);

        // Then
        Assert.NotSame(shown, session.Messages[0]);
        Assert.Equal(["hello"], Texts(session));
    }

    [Fact]
    public async Task Given_a_resume_that_lands_on_another_runtime_When_catching_up_Then_the_chat_is_re_read_reusing_that_resume()
    {
        // Given
        var gateway = new HelloGateway();
        gateway.Answer = (dial, f) => (dial, HelloGateway.Method(f)) switch
        {
            (1, "client.hello") => HelloGateway.HelloAnswer(null, HelloGateway.Window(5, [])),
            (1, "session.resume") => HelloGateway.Snapshot(lastSeq: 2, runtime: "rt-9"),
            _ => null,
        };
        var (_, service, _, hub, session) = await OpenChatAsync(gateway);
        using var _ = hub;
        await using var __ = service;

        var shown = session.Messages[0];

        // When
        await ReconnectAsync(gateway, service, session);

        // Then
        Assert.Equal(1, Count(gateway.Peers[1], "session.resume"));
        Assert.Equal(1, Count(gateway.Peers[1], "session.transcript"));
        Assert.NotSame(shown, session.Messages[0]);
        Assert.Equal("rt-9", session.RuntimeId);
        Assert.Equal(["hello"], Texts(session));
    }

    [Fact]
    public async Task Given_an_approval_card_already_shown_When_the_hello_redelivers_its_frame_Then_the_card_shows_once()
    {
        // Given
        var frame = HelloGateway.ApprovalFrame("r1");
        var gateway = new HelloGateway();
        gateway.Answer = (dial, f) => (dial, HelloGateway.Method(f)) switch
        {
            (1, "client.hello") => HelloGateway.HelloAnswer([frame.DeepClone()], HelloGateway.Window(5, [])),
            (1, "session.resume") => HelloGateway.Snapshot(openRequests: [frame.DeepClone()]),
            _ => null,
        };
        var (_, service, _, hub, session) = await OpenChatAsync(gateway);
        using var _ = hub;
        await using var __ = service;
        gateway.Peers[0].Push(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = "r1", ["method"] = "approval", ["params"] = frame["params"]!.DeepClone() });
        Assert.True(await ScriptedGateway.UntilAsync(() => session.Prompts.Count == 1));

        var shown = session.Messages[0];

        // When
        await ReconnectAsync(gateway, service, session);

        // Then
        Assert.Single(session.Prompts);
        Assert.Equal("r1", session.Prompts[0].FrameId?.ToString());
        Assert.DoesNotContain(gateway.Peers[1].AllSent, f => f["error"] is not null);
    }

    [Fact]
    public async Task Given_an_approval_asked_during_the_drop_When_the_hello_redelivers_it_and_the_snapshot_omits_open_requests_Then_its_card_shows_once()
    {
        // Given
        var frame = HelloGateway.ApprovalFrame("r2");
        var gateway = new HelloGateway();
        gateway.Answer = (dial, f) => (dial, HelloGateway.Method(f)) switch
        {
            (1, "client.hello") => HelloGateway.HelloAnswer([frame.DeepClone(), frame.DeepClone()], HelloGateway.Window(5, [])),
            (1, "session.resume") => HelloGateway.Snapshot(),
            _ => null,
        };
        var (_, service, _, hub, session) = await OpenChatAsync(gateway);
        using var _ = hub;
        await using var __ = service;

        var shown = session.Messages[0];

        // When
        await ReconnectAsync(gateway, service, session);

        // Then
        Assert.Single(session.Prompts);
        Assert.Equal("r2", session.Prompts[0].FrameId?.ToString());
    }

    [Fact]
    public async Task Given_a_card_answered_elsewhere_during_the_drop_When_the_snapshot_no_longer_lists_it_Then_the_caught_up_chat_drops_it()
    {
        // Given
        var frame = HelloGateway.ApprovalFrame("r3");
        var gateway = new HelloGateway();
        gateway.Answer = (dial, f) => (dial, HelloGateway.Method(f)) switch
        {
            (1, "client.hello") => HelloGateway.HelloAnswer([], HelloGateway.Window(5, [])),
            (1, "session.resume") => HelloGateway.Snapshot(openRequests: []),
            _ => null,
        };
        var (_, service, _, hub, session) = await OpenChatAsync(gateway);
        using var _ = hub;
        await using var __ = service;
        gateway.Peers[0].Push(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = "r3", ["method"] = "approval", ["params"] = frame["params"]!.DeepClone() });
        Assert.True(await ScriptedGateway.UntilAsync(() => session.Prompts.Count == 1));

        var shown = session.Messages[0];

        // When
        await ReconnectAsync(gateway, service, session);

        // Then
        Assert.Empty(session.Prompts);
        // A caught-up chat keeps the bubbles it showed; a re-read builds new ones (a reply with no prompt here may still
        // read the newest page to merge the person's row in, as it does live).
        Assert.Same(shown, session.Messages[0]);
    }

    [Fact]
    public async Task Given_two_open_chats_When_the_gateway_reconnects_Then_one_hello_carries_both_cursors_with_the_shown_tab_first()
    {
        // Given
        var gateway = new HelloGateway();
        gateway.Answer = (dial, f) => (dial, HelloGateway.Method(f), f["params"]?["session_id"]?.GetValue<string>()) switch
        {
            (_, "session.resume", "chat-2") => new JsonObject
            {
                ["session_id"] = "rt-2", ["stored_session_id"] = "chat-2", ["subscription_id"] = "sub-" + Guid.NewGuid().ToString("N")[..6],
                ["replay_epoch"] = "ep2", ["last_sequence"] = 40, ["execution_generation"] = 1, ["running"] = false,
            },
            (1, "client.hello", _) => HelloGateway.HelloAnswer(null, HelloGateway.Window(5, []), HelloGateway.Window(40, [], sid: "rt-2")),
            _ => null,
        };
        var (_, service, tabs, hub, session) = await OpenChatAsync(gateway);
        using var _ = hub;
        await using var __ = service;
        var other = tabs.OpenSession(new SessionRef("default", "chat-2"), "Other");
        var second = hub.Get(other.Id)!;
        await second.OpenAsync();
        tabs.Activate(other.Id);

        var shown = session.Messages[0];

        // When
        await ReconnectAsync(gateway, service, session);
        Assert.True(await ScriptedGateway.UntilAsync(() => Count(gateway.Peers[1], "session.resume") == 2 && second.State == ChatLoadState.Ready && second.SubscriptionId is not null));

        // Then
        var watermarks = (JsonObject)gateway.Peers[1].AllSent.First()["params"]!["watermarks"]!;
        Assert.Equal(["rt-2", "rt-1"], watermarks.Select(w => w.Key));
        Assert.Equal(1, Count(gateway.Peers[1], "client.hello"));
        // A caught-up chat keeps the bubbles it showed; a re-read builds new ones (a reply with no prompt here may still
        // read the newest page to merge the person's row in, as it does live).
        Assert.Same(shown, session.Messages[0]);
    }
}
