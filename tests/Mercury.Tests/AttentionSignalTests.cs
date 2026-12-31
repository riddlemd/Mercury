using System.Text.Json.Nodes;
using Mercury.Core.Attention;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

public class AttentionSignalTests
{
    private static async Task<(AnsweringRpc Rpc, ChatSession Session, List<AttentionSignal> Signals)> OpenAsync(JsonArray? prompts = null, JsonArray? ring = null)
    {
        var rpc = new AnsweringRpc();
        rpc.Inner.Answers["session.resume"] = _ =>
        {
            var snap = FakeRpc.Snapshot(running: true);
            if (prompts is not null) snap["prompts"] = prompts.DeepClone();
            return snap;
        };
        rpc.Inner.Answers["session.transcript"] = _ => FakeRpc.Page(null, "q", "a");
        rpc.Inner.Answers["session.events.since"] = _ => new JsonObject { ["events"] = ring?.DeepClone() ?? new JsonArray() };
        var session = new ChatSession(rpc, "default", "s1", true);
        var signals = new List<AttentionSignal>();
        session.NeedsUser += signals.Add;
        await session.OpenAsync();
        return (rpc, session, signals);
    }

    private static GatewayEvent Ev(string type, string payload, long seq) =>
        new(type, "s1", JsonNode.Parse(payload), new JsonObject { ["seq"] = seq, ["session_id"] = "s1", ["type"] = type });

    private const string Approval = """{"kind":"approval","prompt_id":"p1","command":"rm -rf build","description":"recursive delete","choices":["once","deny"]}""";
    private const string Clarify = """{"kind":"clarify","prompt_id":"q1","question":"Which branch?","choices":["main","dev"]}""";

    [Fact]
    public async Task Given_an_open_chat_When_an_approval_event_arrives_Then_it_signals_approval_with_the_command()
    {
        // Given
        var (_, session, signals) = await OpenAsync();

        // When
        session.HandleEvent(Ev("approval.request", Approval, 11));

        // Then
        Assert.Equal([new AttentionSignal(AttentionKind.Approval, "rm -rf build")], signals);
    }

    [Fact]
    public async Task Given_an_open_chat_When_a_question_arrives_Then_it_signals_a_question_with_its_text()
    {
        // Given
        var (_, session, signals) = await OpenAsync();

        // When
        session.HandleEvent(Ev("clarify.request", Clarify, 11));

        // Then
        Assert.Equal([new AttentionSignal(AttentionKind.Question, "Which branch?")], signals);
    }

    [Fact]
    public async Task Given_an_approval_already_shown_When_the_same_approval_is_delivered_again_Then_no_second_signal()
    {
        // Given
        var (_, session, signals) = await OpenAsync();
        session.HandleEvent(Ev("approval.request", Approval, 11));

        // When
        session.HandleEvent(Ev("approval.request", Approval, 12));

        // Then
        Assert.Single(signals);
    }

    [Fact]
    public async Task Given_an_approval_pending_when_the_chat_opens_When_it_loads_Then_no_signal_for_the_replayed_card()
    {
        // When
        var (_, session, signals) = await OpenAsync(new JsonArray { JsonNode.Parse(Approval) });

        // Then
        Assert.Single(session.Prompts);
        Assert.Empty(signals);
    }

    [Fact]
    public async Task Given_an_approval_and_a_finished_turn_in_the_replay_ring_When_the_chat_opens_Then_no_signal_for_history()
    {
        // Given
        var ring = new JsonArray
        {
            new JsonObject { ["type"] = "message.start", ["seq"] = 7, ["execution_generation"] = 3, ["session_id"] = "s1", ["payload"] = new JsonObject { ["turn_id"] = "t0" } },
            new JsonObject { ["type"] = "message.complete", ["seq"] = 8, ["execution_generation"] = 3, ["session_id"] = "s1", ["payload"] = new JsonObject { ["text"] = "old", ["status"] = "complete" } },
            new JsonObject { ["type"] = "approval.request", ["seq"] = 9, ["execution_generation"] = 3, ["session_id"] = "s1", ["payload"] = JsonNode.Parse(Approval) },
        };

        // When
        var (_, _, signals) = await OpenAsync(ring: ring);

        // Then
        Assert.Empty(signals);
    }

    [Fact]
    public async Task Given_a_reopened_chat_mid_notice_turn_When_that_turn_completes_live_Then_no_finished_signal()
    {
        // Given
        var ring = new JsonArray
        {
            new JsonObject { ["type"] = "message.start", ["seq"] = 9, ["execution_generation"] = 3, ["session_id"] = "s1", ["payload"] = JsonNode.Parse("""{"turn_id":"t1","display_kind":"process_complete","text":"Process finished"}""") },
        };
        var (_, session, signals) = await OpenAsync(ring: ring);

        // When
        session.HandleEvent(Ev("message.complete", """{"text":"Noted.","status":"complete"}""", 11));

        // Then
        Assert.Empty(signals);
    }

    [Fact]
    public async Task Given_an_open_chat_When_an_approval_request_frame_arrives_Then_it_signals_once()
    {
        // Given
        var (_, session, signals) = await OpenAsync();

        // When
        session.ClaimRequest(new GatewayServerRequest(JsonValue.Create("srv-1"), "approval", (JsonObject)JsonNode.Parse("""{"command":"git push","request_id":"r1"}""")!));

        // Then
        Assert.Equal([new AttentionSignal(AttentionKind.Approval, "git push")], signals);
    }

    [Fact]
    public async Task Given_an_approval_event_When_its_request_frame_copy_arrives_Then_no_second_signal()
    {
        // Given
        var (_, session, signals) = await OpenAsync();
        session.HandleEvent(Ev("approval.request", """{"kind":"approval","prompt_id":"r1","command":"git push"}""", 11));

        // When
        session.ClaimRequest(new GatewayServerRequest(JsonValue.Create("srv-1"), "approval", (JsonObject)JsonNode.Parse("""{"command":"git push","request_id":"r1"}""")!));

        // Then
        Assert.Single(signals);
    }

    [Fact]
    public async Task Given_a_live_turn_When_it_completes_Then_it_signals_finished_with_the_reply()
    {
        // Given
        var (_, session, signals) = await OpenAsync();
        session.HandleEvent(Ev("message.start", """{"turn_id":"t1"}""", 11));
        session.HandleEvent(Ev("message.delta", """{"text":"All tests pass.\nDetails follow."}""", 12));

        // When
        session.HandleEvent(Ev("message.complete", """{"text":"All tests pass.\nDetails follow.","status":"complete"}""", 13));

        // Then
        Assert.Equal([new AttentionSignal(AttentionKind.Finished, "All tests pass.\nDetails follow.")], signals);
    }

    [Fact]
    public async Task Given_a_live_turn_When_it_ends_with_an_error_Then_it_signals_failed_with_the_error()
    {
        // Given
        var (_, session, signals) = await OpenAsync();
        session.HandleEvent(Ev("message.start", """{"turn_id":"t1"}""", 11));

        // When
        session.HandleEvent(Ev("message.complete", """{"status":"error","error":"Provider refused the request"}""", 12));

        // Then
        Assert.Equal([new AttentionSignal(AttentionKind.Failed, "Provider refused the request")], signals);
    }

    [Fact]
    public async Task Given_a_live_turn_When_the_user_stops_it_Then_no_signal()
    {
        // Given
        var (_, session, signals) = await OpenAsync();
        session.HandleEvent(Ev("message.start", """{"turn_id":"t1"}""", 11));

        // When
        session.HandleEvent(Ev("message.complete", """{"text":"partial","status":"interrupted"}""", 12));

        // Then
        Assert.Empty(signals);
    }

    [Fact]
    public async Task Given_a_settled_turn_When_its_completion_is_delivered_again_Then_no_second_signal()
    {
        // Given
        var (_, session, signals) = await OpenAsync();
        session.HandleEvent(Ev("message.start", """{"turn_id":"t1"}""", 11));
        session.HandleEvent(Ev("message.complete", """{"text":"done","status":"complete"}""", 12));

        // When
        session.HandleEvent(Ev("message.complete", """{"text":"done","status":"complete"}""", 13));

        // Then
        Assert.Single(signals);
    }

    [Fact]
    public async Task Given_a_turn_a_background_process_notice_started_When_it_completes_Then_no_finished_signal()
    {
        // Given
        var (_, session, signals) = await OpenAsync();
        session.HandleEvent(Ev("message.start", """{"turn_id":"t1","display_kind":"process_complete","text":"Process finished"}""", 11));

        // When
        session.HandleEvent(Ev("message.complete", """{"text":"Noted.","status":"complete"}""", 12));

        // Then
        Assert.Empty(signals);
    }

    [Fact]
    public async Task Given_a_turn_a_subagent_completion_notice_started_When_it_completes_Then_no_finished_signal()
    {
        // Given
        var (_, session, signals) = await OpenAsync();
        session.HandleEvent(Ev("message.start", """{"turn_id":"t1","display_kind":"async_delegation_complete","text":"Subagent finished"}""", 11));

        // When
        session.HandleEvent(Ev("message.complete", """{"text":"Merged its result.","status":"complete"}""", 12));

        // Then
        Assert.Empty(signals);
    }

    [Fact]
    public async Task Given_a_notice_turn_When_it_fails_Then_the_error_still_signals()
    {
        // Given
        var (_, session, signals) = await OpenAsync();
        session.HandleEvent(Ev("message.start", """{"turn_id":"t1","display_kind":"process_complete","text":"Process finished"}""", 11));

        // When
        session.HandleEvent(Ev("message.complete", """{"status":"error","error":"Out of credits"}""", 12));

        // Then
        Assert.Equal([new AttentionSignal(AttentionKind.Failed, "Out of credits")], signals);
    }

    [Fact]
    public async Task Given_a_hidden_turn_When_it_completes_Then_no_finished_signal()
    {
        // Given
        var (_, session, signals) = await OpenAsync();
        session.HandleEvent(Ev("message.start", """{"turn_id":"t1","display_kind":"hidden"}""", 11));

        // When
        session.HandleEvent(Ev("message.complete", """{"text":"ok","status":"complete"}""", 12));

        // Then
        Assert.Empty(signals);
    }

    [Fact]
    public async Task Given_a_notice_turn_then_a_normal_turn_When_the_normal_one_completes_Then_it_signals_finished()
    {
        // Given
        var (_, session, signals) = await OpenAsync();
        session.HandleEvent(Ev("message.start", """{"turn_id":"t1","display_kind":"process_complete","text":"Process finished"}""", 11));
        session.HandleEvent(Ev("message.complete", """{"text":"Noted.","status":"complete"}""", 12));
        session.HandleEvent(Ev("message.start", """{"turn_id":"t2"}""", 13));

        // When
        session.HandleEvent(Ev("message.complete", """{"text":"Real answer","status":"complete"}""", 14));

        // Then
        Assert.Equal([new AttentionSignal(AttentionKind.Finished, "Real answer")], signals);
    }

    [Fact]
    public async Task Given_a_live_turn_When_a_subagent_completes_inside_it_Then_no_signal()
    {
        // Given
        var (_, session, signals) = await OpenAsync();
        session.HandleEvent(Ev("message.start", """{"turn_id":"t1"}""", 11));

        // When
        session.HandleEvent(Ev("subagent.complete", """{"subagent_id":"sa1","status":"completed","summary":"done"}""", 12));

        // Then
        Assert.Empty(signals);
    }

    [Fact]
    public async Task Given_a_listener_When_events_signal_Then_the_listener_runs_outside_the_session_lock()
    {
        // Given
        var (_, session, _) = await OpenAsync();
        var readPrompts = -1;
        session.NeedsUser += _ => readPrompts = Task.Run(() => session.Prompts.Count).Wait(2000) ? session.Prompts.Count : -2;

        // When
        session.HandleEvent(Ev("approval.request", Approval, 11));

        // Then
        Assert.Equal(1, readPrompts);
    }
}

public class WaitingWatchTests
{
    private static Mercury.Core.Tabs.SessionRef Chat(string id) => new("default", id, "local");

    [Fact]
    public void Given_a_first_reading_When_a_chat_is_already_waiting_Then_nothing_arrives()
    {
        // Given
        var watch = new WaitingWatch();

        // When
        var arrived = watch.Update("local", [(Chat("a"), Mercury.Core.Sessions.SessionStatus.Waiting)]);

        // Then
        Assert.Empty(arrived);
    }

    [Fact]
    public void Given_a_working_chat_When_it_starts_waiting_Then_it_arrives_once()
    {
        // Given
        var watch = new WaitingWatch();
        watch.Update("local", [(Chat("a"), Mercury.Core.Sessions.SessionStatus.Working)]);

        // When
        var first = watch.Update("local", [(Chat("a"), Mercury.Core.Sessions.SessionStatus.Waiting)]);
        var second = watch.Update("local", [(Chat("a"), Mercury.Core.Sessions.SessionStatus.Waiting)]);

        // Then
        Assert.Equal([Chat("a")], first);
        Assert.Empty(second);
    }

    [Fact]
    public void Given_an_idle_chat_missing_from_the_reading_When_it_appears_waiting_Then_it_arrives()
    {
        // Given
        var watch = new WaitingWatch();
        watch.Update("local", []);

        // When
        var arrived = watch.Update("local", [(Chat("b"), Mercury.Core.Sessions.SessionStatus.Waiting)]);

        // Then
        Assert.Equal([Chat("b")], arrived);
    }

    [Fact]
    public void Given_a_chat_that_waited_and_was_answered_When_it_waits_again_Then_it_arrives_again()
    {
        // Given
        var watch = new WaitingWatch();
        watch.Update("local", []);
        watch.Update("local", [(Chat("a"), Mercury.Core.Sessions.SessionStatus.Waiting)]);
        watch.Update("local", [(Chat("a"), Mercury.Core.Sessions.SessionStatus.Working)]);

        // When
        var arrived = watch.Update("local", [(Chat("a"), Mercury.Core.Sessions.SessionStatus.Waiting)]);

        // Then
        Assert.Equal([Chat("a")], arrived);
    }

    [Fact]
    public void Given_two_machines_When_the_second_is_read_first_time_Then_its_waiting_chats_are_its_baseline()
    {
        // Given
        var watch = new WaitingWatch();
        watch.Update("local", []);

        // When
        var arrived = watch.Update("remote", [(new Mercury.Core.Tabs.SessionRef("default", "r", "remote"), Mercury.Core.Sessions.SessionStatus.Waiting)]);

        // Then
        Assert.Empty(arrived);
    }
}

public class AttentionHubTests
{
    private static GatewayService Gateway()
    {
        var transport = new FakeTransport();
        transport.AutoAnswer();
        transport.PushReady();
        var connector = new GatewayConnector(null,
            ensure: (_, _) => Task.FromResult(new GatewayEnsureResult
            {
                State = "ready",
                Endpoint = new GatewayEndpoint { ApiOrigin = "http://127.0.0.1:1", InstanceId = "i", ProfileId = "/p", RuntimeProtocol = 1, Capabilities = ["session-authority-v1"] },
            }),
            dialLocal: (_, _) => Task.FromResult<IMessageTransport>(transport));
        return new GatewayService(new GatewayTarget.Local(), connector);
    }

    [Fact]
    public async Task Given_an_open_tab_When_its_chat_needs_the_user_Then_the_hub_reports_it_with_the_tab()
    {
        // Given
        var tabs = new Mercury.Core.Tabs.TabStore();
        var local = Gateway();
        await local.ConnectAsync();
        using var hub = new ChatHub(local, tabs);
        var tab = tabs.OpenSession(new Mercury.Core.Tabs.SessionRef("default", "s1", "local"), "Fix the build");
        var heard = new List<(Guid Tab, AttentionSignal Signal)>();
        hub.NeedsUser += (id, signal) => heard.Add((id, signal));
        var session = hub.Get(tab.Id)!;

        // When
        session.ApplySynthetic([new GatewayEvent("clarify.request", "s1", JsonNode.Parse("""{"kind":"clarify","prompt_id":"q1","question":"Which branch?"}"""), null)]);

        // Then
        Assert.Equal([(tab.Id, new AttentionSignal(AttentionKind.Question, "Which branch?"))], heard);
    }
}
