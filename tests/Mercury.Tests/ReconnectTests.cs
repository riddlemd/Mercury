using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;
using Mercury.Core.Sessions;
using Mercury.Core.Tabs;

namespace Mercury.Tests;

/// <summary>A local gateway whose every dial is scripted: succeed with a fresh fake peer, or fail with what the script says.</summary>
internal sealed class ScriptedGateway
{
    private readonly Queue<Exception?> _script;
    private int _inFlight;

    public ScriptedGateway(params Exception?[] attempts) => _script = new Queue<Exception?>(attempts);

    public List<FakeTransport> Peers { get; } = [];
    public List<TimeSpan> Pauses { get; } = [];
    public int Attempts;
    public int MaxInFlight;
    public void FailNext(Exception failure) => _script.Enqueue(failure);

    public TaskCompletionSource? DialGate { get; set; }

    /// <summary>When set, a pause waits for its token (a real timer that never fires) instead of passing at once.</summary>
    public bool PausesBlock { get; set; }

    public GatewayService Service()
    {
        var connector = new GatewayConnector(null,
            ensure: async (_, _) =>
            {
                Interlocked.Increment(ref Attempts);
                var now = Interlocked.Increment(ref _inFlight);
                MaxInFlight = Math.Max(MaxInFlight, now);
                try
                {
                    if (DialGate is { } gate) await gate.Task;
                    if (_script.Count > 0 && _script.Dequeue() is { } failure) throw failure;
                    return new GatewayEnsureResult { State = "ready", Endpoint = Endpoint() };
                }
                finally { Interlocked.Decrement(ref _inFlight); }
            },
            dialLocal: (_, _) =>
            {
                var peer = new FakeTransport();
                peer.AutoAnswer(frame => AnswerFor(frame));
                peer.PushReady();
                lock (Peers) Peers.Add(peer);
                return Task.FromResult<IMessageTransport>(peer);
            });
        return new GatewayService(new GatewayTarget.Local(), connector, async (pause, ct) =>
        {
            lock (Pauses) Pauses.Add(pause);
            if (PausesBlock) await Task.Delay(Timeout.Infinite, ct);
            else await Task.Yield();
        });
    }

    private static JsonNode? AnswerFor(JsonObject frame) => frame["method"]?.GetValue<string>() switch
    {
        "session.resume" => new JsonObject
        {
            ["session_id"] = "rt-1", ["stored_session_id"] = "chat-1", ["subscription_id"] = "sub-" + Guid.NewGuid().ToString("N")[..4],
            ["replay_epoch"] = "ep", ["last_sequence"] = 1, ["execution_generation"] = 1, ["running"] = false,
        },
        "session.transcript" => new JsonObject
        {
            ["rows"] = new JsonArray(new JsonObject { ["role"] = "user", ["text"] = "hello", ["row_id"] = 1 }),
        },
        _ => new JsonObject(),
    };

    private static GatewayEndpoint Endpoint() => new()
    {
        ApiOrigin = "http://127.0.0.1:1", InstanceId = "i", ProfileId = "/p", RuntimeProtocol = 1, Capabilities = ["session-authority-v1"],
    };

    public static async Task<bool> UntilAsync(Func<bool> condition, int milliseconds = 5000)
    {
        for (var waited = 0; waited < milliseconds; waited += 10)
        {
            if (condition()) return true;
            await Task.Delay(10);
        }
        return condition();
    }
}

public class ReconnectSupervisorTests
{
    [Fact]
    public async Task Given_a_connected_gateway_When_the_socket_drops_and_the_next_dials_fail_Then_it_retries_with_doubling_pauses_and_connects()
    {
        // Given
        var gateway = new ScriptedGateway(null, new GatewayConnectException("down"), new GatewayConnectException("down"), null);
        await using var service = gateway.Service();
        service.KeepConnected();
        Assert.True(await ScriptedGateway.UntilAsync(() => service.State == GatewayState.Connected));
        var first = service.Channel;

        // When
        gateway.Peers[0].CloseFromPeer();
        Assert.True(await ScriptedGateway.UntilAsync(() => service.State == GatewayState.Connected && !ReferenceEquals(service.Channel, first)));

        // Then
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)], gateway.Pauses);
        Assert.True(service.Channel!.IsOpen);
        Assert.Equal(2, gateway.Peers.Count);
    }

    [Fact]
    public async Task Given_a_gateway_that_stays_down_When_retried_Then_the_pause_stops_growing_at_thirty_seconds()
    {
        // Given
        var gateway = new ScriptedGateway([.. Enumerable.Repeat<Exception?>(new GatewayConnectException("down"), 7), null]);
        await using var service = gateway.Service();

        // When
        service.KeepConnected();
        Assert.True(await ScriptedGateway.UntilAsync(() => service.State == GatewayState.Connected));

        // Then
        Assert.Equal([1, 2, 4, 8, 16, 30, 30], gateway.Pauses.Select(p => p.TotalSeconds));
    }

    [Fact]
    public async Task Given_a_connect_in_flight_When_another_is_asked_for_Then_it_does_not_start_a_second_attempt()
    {
        // Given
        var gateway = new ScriptedGateway { DialGate = new TaskCompletionSource() };
        await using var service = gateway.Service();
        var running = service.ConnectAsync();
        Assert.True(await ScriptedGateway.UntilAsync(() => gateway.Attempts == 1));

        // When
        service.KeepConnected();
        await service.ConnectAsync();
        await Task.Delay(50);
        gateway.DialGate.SetResult();
        await running;

        // Then
        Assert.Equal(1, gateway.Attempts);
        Assert.Equal(1, gateway.MaxInFlight);
        Assert.Equal(GatewayState.Connected, service.State);
    }

    [Fact]
    public async Task Given_a_refused_token_When_kept_connected_Then_it_retries_after_the_long_pause()
    {
        // Given
        var gateway = new ScriptedGateway(new GatewayAuthException("401"), null);
        await using var service = gateway.Service();

        // When
        service.KeepConnected();
        Assert.True(await ScriptedGateway.UntilAsync(() => service.State == GatewayState.Connected));

        // Then
        Assert.Equal(2, gateway.Attempts);
        Assert.Equal([TimeSpan.FromMinutes(2)], gateway.Pauses);
        Assert.False(service.AuthRejected);
    }

    [Fact]
    public async Task Given_a_refused_token_waiting_to_retry_When_nudged_Then_it_tries_again_at_once()
    {
        // Given
        var gateway = new ScriptedGateway(new GatewayAuthException("401"), null) { PausesBlock = true };
        await using var service = gateway.Service();
        service.KeepConnected();
        Assert.True(await ScriptedGateway.UntilAsync(() => gateway.Pauses.Count == 1 && service.AuthRejected));

        // When
        service.Nudge();

        // Then
        Assert.True(await ScriptedGateway.UntilAsync(() => service.State == GatewayState.Connected));
        Assert.Equal(2, gateway.Attempts);
    }

    [Fact]
    public async Task Given_a_gateway_waiting_to_retry_When_disposed_Then_the_retries_stop()
    {
        // Given
        var gateway = new ScriptedGateway([.. Enumerable.Repeat<Exception?>(new GatewayConnectException("down"), 50)]) { PausesBlock = true };
        var service = gateway.Service();
        service.KeepConnected();
        Assert.True(await ScriptedGateway.UntilAsync(() => gateway.Pauses.Count == 1));

        // When
        await service.DisposeAsync();
        var attempts = gateway.Attempts;
        await Task.Delay(100);
        await service.ConnectAsync();

        // Then
        Assert.Equal(attempts, gateway.Attempts);
        Assert.Single(gateway.Pauses);
    }

    [Fact]
    public async Task Given_a_gateway_waiting_out_a_long_pause_When_nudged_by_a_wake_Then_it_retries_at_once()
    {
        // Given
        var gateway = new ScriptedGateway(new GatewayConnectException("down"), null) { PausesBlock = true };
        await using var service = gateway.Service();
        service.KeepConnected();
        Assert.True(await ScriptedGateway.UntilAsync(() => gateway.Pauses.Count == 1));
        Assert.Equal(GatewayState.Failed, service.State);

        // When
        service.Nudge();

        // Then
        Assert.True(await ScriptedGateway.UntilAsync(() => service.State == GatewayState.Connected));
        Assert.Equal(2, gateway.Attempts);
    }

    [Fact]
    public async Task Given_a_wake_nudge_during_a_failing_attempt_When_the_attempt_fails_Then_the_pause_is_skipped()
    {
        // Given
        var gateway = new ScriptedGateway(new GatewayConnectException("down"), null) { DialGate = new TaskCompletionSource(), PausesBlock = true };
        await using var service = gateway.Service();
        service.KeepConnected();
        Assert.True(await ScriptedGateway.UntilAsync(() => gateway.Attempts == 1));

        // When
        service.Nudge();
        gateway.DialGate.SetResult();

        // Then
        Assert.True(await ScriptedGateway.UntilAsync(() => service.State == GatewayState.Connected));
        Assert.Equal(2, gateway.Attempts);
    }

    [Fact]
    public async Task Given_a_connected_gateway_When_a_second_connect_replaces_the_channel_Then_the_old_one_closes_and_its_close_does_not_mark_the_gateway_down()
    {
        // Given
        var gateway = new ScriptedGateway();
        await using var service = gateway.Service();
        await service.ConnectAsync();
        var old = service.Channel!;

        // When
        await service.ConnectAsync();
        await Task.Delay(100);

        // Then
        Assert.NotSame(old, service.Channel);
        Assert.False(old.IsOpen);
        Assert.Equal(GatewayState.Connected, service.State);
    }

    [Fact]
    public async Task Given_a_connected_channel_When_the_clock_moves_less_than_the_sleep_gap_Then_it_stays_open()
    {
        // Given
        var peer = new FakeTransport();
        peer.AutoAnswer();
        peer.PushReady();
        var now = DateTimeOffset.UtcNow;
        await using var channel = new GatewayChannel(peer, wakeTick: TimeSpan.FromMilliseconds(10), sleepGap: TimeSpan.FromSeconds(30), wallClock: () => now);
        await channel.StartAsync("mercury", "0.1.0");

        // When
        now += TimeSpan.FromSeconds(10);
        await Task.Delay(100);

        // Then
        Assert.True(channel.IsOpen);
    }

    [Fact]
    public async Task Given_a_connected_channel_When_the_wall_clock_jumps_far_ahead_Then_it_closes_at_once_as_a_sleep()
    {
        // Given
        var peer = new FakeTransport();
        peer.AutoAnswer();
        peer.PushReady();
        var now = DateTimeOffset.UtcNow;
        await using var channel = new GatewayChannel(peer, wakeTick: TimeSpan.FromMilliseconds(10), sleepGap: TimeSpan.FromSeconds(30), wallClock: () => now);
        await channel.StartAsync("mercury", "0.1.0");
        Exception? reason = null;
        channel.Closed += r => reason = r;
        await Task.Delay(60);
        Assert.True(channel.IsOpen);

        // When
        now += TimeSpan.FromHours(8);
        var finished = await ScriptedGateway.UntilAsync(() => reason is not null, 2000);

        // Then
        Assert.True(finished);
        Assert.IsType<GatewayDisconnectedException>(reason);
        Assert.Contains("slept", reason!.Message, StringComparison.Ordinal);
    }
}

public class ReconnectChatTests
{
    private static async Task<(ScriptedGateway Gateway, GatewayService Service, TabStore Tabs, ChatHub Hub, ChatTab Tab, ChatSession Session)> OpenChatAsync()
    {
        var gateway = new ScriptedGateway();
        var service = gateway.Service();
        await service.ConnectAsync();
        var tabs = new TabStore();
        var hub = new ChatHub(service, tabs);
        var tab = tabs.OpenSession(new SessionRef("default", "chat-1"), "Chat");
        var session = hub.Get(tab.Id)!;
        await session.OpenAsync();
        return (gateway, service, tabs, hub, tab, session);
    }

    private static bool Sent(FakeTransport peer, string method) => peer.AllSent.Any(f => f["method"]?.GetValue<string>() == method);

    [Fact]
    public async Task Given_an_open_tab_When_the_gateway_drops_and_reconnects_Then_the_same_session_resumes_on_the_new_channel_and_sends_go_out_there()
    {
        // Given
        var (gateway, service, tabs, hub, tab, session) = await OpenChatAsync();
        using var _ = hub;
        await using var __ = service;
        tabs.SetDraft(tab.Id, "half-typed");
        service.KeepConnected();
        var oldSubscription = session.SubscriptionId;
        var firstChannel = service.Channel;

        // When
        gateway.Peers[0].CloseFromPeer();
        Assert.True(await ScriptedGateway.UntilAsync(() => gateway.Peers.Count == 2 && service.State == GatewayState.Connected && Sent(gateway.Peers[1], "session.resume")));
        Assert.True(await ScriptedGateway.UntilAsync(() => session.SubscriptionId is { } s && s != oldSubscription));
        await session.SendAsync("after the nap");

        // Then
        Assert.Same(session, hub.Get(tab.Id));
        Assert.NotSame(firstChannel, service.Channel);
        Assert.True(Sent(gateway.Peers[1], "session.transcript"));
        Assert.True(Sent(gateway.Peers[1], "prompt.submit"));
        Assert.False(Sent(gateway.Peers[0], "prompt.submit"));
        Assert.Equal(ChatLoadState.Ready, session.State);
        Assert.Single(session.Messages, m => m.PlainText == "hello");
        Assert.Equal("half-typed", tabs.Find(tab.Id)!.Draft);
        Assert.Null(session.ConnectionNote);
    }

    [Fact]
    public async Task Given_a_background_tab_When_the_gateway_reconnects_Then_it_resumes_too_so_its_turn_keeps_streaming()
    {
        // Given
        var (gateway, service, tabs, hub, _, _) = await OpenChatAsync();
        using var _ = hub;
        await using var __ = service;
        var background = hub.Get(tabs.OpenSession(new SessionRef("default", "chat-2"), "Other").Id)!;
        await background.OpenAsync();
        var first = tabs.Tabs.First(t => t.Session?.SessionId == "chat-1");
        tabs.Activate(tabs.Tabs.Last().Id);
        service.KeepConnected();

        // When
        gateway.Peers[0].CloseFromPeer();
        Assert.True(await ScriptedGateway.UntilAsync(() => gateway.Peers.Count == 2));

        // Then
        Assert.True(await ScriptedGateway.UntilAsync(() => gateway.Peers[1].AllSent.Count(f => f["method"]?.GetValue<string>() == "session.resume") == 2));
        Assert.NotNull(first);
    }

    [Fact]
    public async Task Given_an_open_tab_When_the_gateway_is_down_Then_the_composer_refuses_sends_with_a_reconnecting_note_and_keeps_the_files()
    {
        // Given
        var (gateway, service, _, hub, _, session) = await OpenChatAsync();
        using var _ = hub;
        await using var __ = service;
        gateway.PausesBlock = true;
        gateway.FailNext(new GatewayConnectException("down"));
        gateway.Peers[0].CloseFromPeer();
        service.KeepConnected();
        Assert.True(await ScriptedGateway.UntilAsync(() => session.ConnectionNote is not null));
        var file = new ComposerAttachment { Id = "a1", Kind = AttachmentKind.File, Name = "notes.txt", Mime = "text/plain", LocalPath = "scratch-notes.txt" };
        session.AddAttachment(file);

        // When
        gateway.Peers[0].AutoAnswerOff();
        var before = gateway.Peers[0].AllSent.Count;
        await session.SendAsync("lost?");

        // Then
        Assert.Equal("Reconnecting to local gateway…", session.ConnectionNote);
        Assert.Equal(before, gateway.Peers[0].AllSent.Count);
        Assert.Single(session.DraftAttachments);
        Assert.DoesNotContain(session.Messages, m => m.PlainText == "lost?");
    }

    [Fact]
    public async Task Given_a_chats_list_When_the_gateway_reconnects_Then_the_same_catalog_stays_and_the_machine_reads_reconnecting_until_then()
    {
        // Given
        var gateway = new ScriptedGateway();
        await using var service = gateway.Service();
        await service.ConnectAsync();
        await using var chats = new ChatsService(service, new TabStore());
        var catalog = chats.Catalog;
        var host = new GatewayHost(GatewayRegistry.LocalId, "This device", service, chats, null);
        var online = MachineBadge.For(host, "default")!.State;
        gateway.PausesBlock = true;

        // When
        gateway.Peers[0].CloseFromPeer();
        service.KeepConnected();
        Assert.True(await ScriptedGateway.UntilAsync(() => service.State == GatewayState.Connected && gateway.Peers.Count == 2));
        var after = MachineBadge.For(host, "default")!.State;
        var reconnecting = new GatewayHost(GatewayRegistry.LocalId, "This device", FailedService(), chats, null);

        // Then
        Assert.NotNull(catalog);
        Assert.Same(catalog, chats.Catalog);
        Assert.Equal((MachineBadge.Online, MachineBadge.Online), (online, after));
        Assert.Equal(MachineBadge.Connecting, MachineBadge.For(reconnecting, "default")!.State);
    }

    // A service that was never connected reads Disconnected; paired with a list that exists it is a dropped machine.
    private static GatewayService FailedService() => new(new GatewayTarget.Local());
}
