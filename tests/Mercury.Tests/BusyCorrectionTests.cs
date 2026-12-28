using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

public class BusyCorrectionTests
{
    private static JsonObject J(string json) => (JsonObject)JsonNode.Parse(json)!;

    private static long s_seq = 500;

    private static GatewayEvent Ev(string type, string payload) =>
        new(type, "s1", JsonNode.Parse(payload), new JsonObject { ["seq"] = Interlocked.Increment(ref s_seq), ["session_id"] = "s1", ["type"] = type });

    // A chat with a turn running and the reply part-written, under the given busy setting.
    private static async Task<(FakeRpc Rpc, ChatSession Session)> RunningAsync(string busy = "interrupt", long generation = 3)
    {
        var rpc = new FakeRpc();
        rpc.Answers["session.resume"] = _ => FakeRpc.Snapshot(generation: generation);
        rpc.Answers["session.transcript"] = _ => FakeRpc.Page(null, "q1", "a1");
        rpc.Answers["config.get"] = _ => J($$"""{"key":"busy","value":"{{busy}}"}""");
        var session = new ChatSession(rpc, "default", "s1", true);
        await session.OpenAsync();
        await session.RefreshBusyModeAsync();
        session.HandleEvent(Ev("message.start", """{"turn_id":"t1"}"""));
        session.HandleEvent(Ev("message.delta", """{"turn_id":"t1","segment":0,"offset":0,"text":"Working on it"}"""));
        return (rpc, session);
    }

    private static string[] Shape(ChatSession s) =>
        [.. s.Messages.Select(m => $"{m.Role}{(m.Pending ? "*" : "")}{(m.Unconfirmed ? "?" : "")}:{m.PlainText}")];

    [Theory]
    [InlineData("""{"key":"busy","value":"queue"}""", BusyInputMode.Queue)]
    [InlineData("""{"value":"Steer "}""", BusyInputMode.Steer)]
    [InlineData("""{"value":"interrupt"}""", BusyInputMode.Interrupt)]
    [InlineData("""{"value":"something-new"}""", BusyInputMode.Interrupt)]
    [InlineData("""{}""", BusyInputMode.Interrupt)]
    public void Given_a_busy_setting_answer_When_parsed_Then_unknown_values_are_the_gateway_default(string json, BusyInputMode mode)
    {
        // Given / When / Then
        Assert.Equal(mode, BusyInput.Parse(J(json)));
    }

    [Theory]
    [InlineData("""{"status":"redirected"}""", BusyInputMode.Interrupt, CorrectionOutcome.Joined)]
    [InlineData("""{"status":"queued"}""", BusyInputMode.Steer, CorrectionOutcome.Joined)]
    [InlineData("""{"status":"queued"}""", BusyInputMode.Interrupt, CorrectionOutcome.NextTurn)]
    [InlineData("""{"status":"rejected","delivered":false}""", BusyInputMode.Interrupt, CorrectionOutcome.Undelivered)]
    [InlineData("""{"status":"rejected"}""", BusyInputMode.Steer, CorrectionOutcome.Refused)]
    [InlineData("""{"status":"rejected","delivered":true}""", BusyInputMode.Interrupt, CorrectionOutcome.Refused)]
    [InlineData("""{"voice_stopped":true}""", BusyInputMode.Interrupt, CorrectionOutcome.Dropped)]
    public void Given_a_correction_answer_When_read_Then_it_says_where_the_message_went(string json, BusyInputMode mode, CorrectionOutcome outcome)
    {
        // Given / When / Then
        Assert.Equal(outcome, BusyInput.Outcome(J(json), mode));
    }

    [Fact]
    public async Task Given_interrupt_mode_and_a_running_turn_When_sending_Then_the_turn_is_redirected_and_the_reply_splits_around_the_message()
    {
        // Given
        var (rpc, session) = await RunningAsync("interrupt", generation: 3);
        rpc.Answers["session.redirect"] = _ => J("""{"status":"redirected","execution_generation":3}""");

        // When
        await session.SendAsync("actually do X");
        session.HandleEvent(Ev("message.delta", """{"turn_id":"t1","segment":1,"offset":0,"text":"Doing X"}"""));

        // Then
        var sent = rpc.Last("session.redirect");
        Assert.Equal(("s1", 3L, "actually do X"), (sent["session_id"]!.GetValue<string>(), sent["execution_generation"]!.GetValue<long>(), sent["text"]!.GetValue<string>()));
        Assert.DoesNotContain(rpc.Calls, c => c.Method == "prompt.submit");
        Assert.Equal(["User:q1", "Assistant:a1", "Assistant:Working on it", "User:actually do X", "Assistant*:Doing X"], Shape(session));
        Assert.Empty(session.Queued);
        Assert.True(session.TurnLive);
    }

    [Fact]
    public async Task Given_steer_mode_When_sending_mid_turn_Then_session_steer_takes_it_and_a_running_tool_keeps_running()
    {
        // Given
        var (rpc, session) = await RunningAsync("steer");
        session.HandleEvent(Ev("tool.start", """{"tool_id":"k1","name":"terminal"}"""));
        rpc.Answers["session.steer"] = _ => J("""{"status":"queued"}""");

        // When
        await session.SendAsync("also check Y");
        session.HandleEvent(Ev("tool.complete", """{"tool_id":"k1","name":"terminal","result_text":"ok"}"""));

        // Then
        Assert.Equal("also check Y", rpc.Last("session.steer")["text"]!.GetValue<string>());
        var reply = session.Messages[^2];
        var tool = Assert.Single(reply.Parts.OfType<ToolPart>());
        Assert.Equal((ToolStatus.Done, false), (tool.Status, reply.Pending));
        Assert.Equal("User:also check Y", Shape(session)[^1]);
    }

    [Fact]
    public async Task Given_queue_mode_When_sending_mid_turn_Then_it_queues_and_no_correction_is_sent()
    {
        // Given
        var (rpc, session) = await RunningAsync("queue");
        rpc.Answers["prompt.submit"] = _ => J("""{"admission_id":"a1","status":"queued"}""");

        // When
        await session.SendAsync("later please");

        // Then
        Assert.Contains(rpc.Calls, c => c.Method == "prompt.submit");
        Assert.DoesNotContain(rpc.Calls, c => c.Method is "session.redirect" or "session.steer");
    }

    [Fact]
    public async Task Given_no_turn_running_When_sending_in_interrupt_mode_Then_it_is_an_ordinary_prompt()
    {
        // Given
        var (rpc, session) = await RunningAsync("interrupt");
        session.HandleEvent(Ev("message.complete", """{"text":"Working on it","status":"complete"}"""));

        // When
        await session.SendAsync("next thing");

        // Then
        Assert.Contains(rpc.Calls, c => c.Method == "prompt.submit");
        Assert.DoesNotContain(rpc.Calls, c => c.Method == "session.redirect");
    }

    [Fact]
    public async Task Given_an_approval_card_open_When_sending_mid_turn_Then_it_queues_because_the_turn_cannot_read_it()
    {
        // Given
        var (rpc, session) = await RunningAsync("interrupt");
        session.HandleEvent(Ev("approval.request", """{"prompt_id":"p1","command":"rm -rf x","description":"delete","choices":["once","deny"]}"""));
        Assert.True(session.NeedsInput);

        // When
        await session.SendAsync("wait");

        // Then
        Assert.DoesNotContain(rpc.Calls, c => c.Method == "session.redirect");
        Assert.Contains(rpc.Calls, c => c.Method == "prompt.submit");
    }

    [Theory]
    [InlineData("stale_generation")]
    [InlineData("execution_not_ready")]
    [InlineData("unsupported_control")]
    public async Task Given_a_refusal_before_any_agent_saw_it_When_sending_Then_the_message_is_queued_instead(string reason)
    {
        // Given
        var (rpc, session) = await RunningAsync("interrupt");
        rpc.Failures["session.redirect"] = new GatewayRpcException("session.redirect", 4001, reason, J($$"""{"reason":"{{reason}}"}"""));
        rpc.Answers["prompt.submit"] = _ => J("""{"admission_id":"a1","status":"queued"}""");

        // When
        await session.SendAsync("fix that");

        // Then
        Assert.Equal("fix that", rpc.Last("prompt.submit")["text"]!.GetValue<string>());
        Assert.DoesNotContain(session.Messages, m => m.Role == ChatRole.User && m.PlainText == "fix that" && m.Unconfirmed);
    }

    [Fact]
    public async Task Given_an_undelivered_rejection_When_sending_Then_it_is_queued_instead()
    {
        // Given
        var (rpc, session) = await RunningAsync("interrupt");
        rpc.Answers["session.redirect"] = _ => J("""{"status":"rejected","delivered":false}""");

        // When
        await session.SendAsync("fix that");

        // Then
        Assert.Contains(rpc.Calls, c => c.Method == "prompt.submit");
    }

    [Fact]
    public async Task Given_a_rejection_that_may_have_been_delivered_When_sending_Then_it_is_not_resent_and_the_bubble_says_so()
    {
        // Given
        var (rpc, session) = await RunningAsync("steer");
        rpc.Answers["session.steer"] = _ => J("""{"status":"rejected"}""");

        // When
        await session.SendAsync("fix that");

        // Then
        Assert.DoesNotContain(rpc.Calls, c => c.Method == "prompt.submit");
        Assert.NotNull(session.Messages.Single(m => m.PlainText == "fix that").Error);
    }

    [Fact]
    public async Task Given_a_refused_message_When_the_person_sends_it_again_Then_it_goes_out_once_more_and_the_failed_bubble_goes()
    {
        // Given
        var (rpc, session) = await RunningAsync("steer");
        rpc.Answers["session.steer"] = _ => J("""{"status":"rejected"}""");
        await session.SendAsync("fix that");
        var failed = session.Messages.Single(m => m.PlainText == "fix that");
        rpc.Answers["session.steer"] = _ => J("""{"status":"queued"}""");

        // When
        await session.ResendAsync(failed);

        // Then
        Assert.Equal(2, rpc.Calls.Count(c => c.Method == "session.steer"));
        var now = Assert.Single(session.Messages, m => m.PlainText == "fix that");
        Assert.Null(now.Error);
        Assert.NotSame(failed, now);
    }

    [Fact]
    public async Task Given_a_message_that_went_through_When_resend_is_asked_Then_nothing_is_sent()
    {
        // Given
        var (rpc, session) = await RunningAsync("steer");
        rpc.Answers["session.steer"] = _ => J("""{"status":"queued"}""");
        await session.SendAsync("fine");

        // When
        await session.ResendAsync(session.Messages.Single(m => m.PlainText == "fine"));

        // Then
        Assert.Single(rpc.Calls, c => c.Method == "session.steer");
    }

    [Fact]
    public async Task Given_a_redirect_kept_for_the_next_turn_When_that_turn_starts_Then_the_message_is_confirmed_above_it()
    {
        // Given
        var (rpc, session) = await RunningAsync("interrupt");
        rpc.Answers["session.redirect"] = _ => J("""{"status":"queued"}""");

        // When
        await session.SendAsync("then do Z");
        var waiting = session.Messages[^1].Unconfirmed;
        session.HandleEvent(Ev("message.complete", """{"text":"Working on it","status":"complete"}"""));
        session.HandleEvent(Ev("message.start", """{"turn_id":"t2"}"""));

        // Then
        Assert.True(waiting);
        Assert.Equal(["User:then do Z", "Assistant*:"], Shape(session)[^2..]);
    }

    [Fact]
    public async Task Given_the_reply_opens_while_the_correction_awaits_its_answer_When_the_turn_takes_it_Then_it_moves_below_that_reply()
    {
        // Given: a sent prompt whose turn has not shown any text yet
        var (rpc, session) = await RunningAsync("interrupt");
        session.HandleEvent(Ev("message.complete", """{"text":"Working on it","status":"complete"}"""));
        rpc.Answers["prompt.submit"] = _ => J("""{"admission_id":"a1","status":"started"}""");
        await session.SendAsync("first ask");
        var gate = rpc.Gates["session.redirect"] = new TaskCompletionSource();
        rpc.Answers["session.redirect"] = _ => J("""{"status":"redirected"}""");

        // When: the correction is in flight as the turn's first words arrive
        var correcting = session.SendAsync("no, second ask");
        session.HandleEvent(Ev("message.delta", """{"turn_id":"t9","segment":0,"offset":0,"text":"Starting"}"""));
        gate.SetResult();
        await correcting;

        // Then
        Assert.Equal(["User?:first ask", "Assistant:Starting", "User:no, second ask"], Shape(session)[^3..]);
    }

    [Fact]
    public async Task Given_the_redirect_fails_outright_When_sending_Then_the_bubble_shows_the_error()
    {
        // Given
        var (rpc, session) = await RunningAsync("interrupt");
        rpc.Failures["session.redirect"] = new GatewayDisconnectedException("gone");

        // When
        await session.SendAsync("fix that");

        // Then
        Assert.Equal("gone", session.Messages.Single(m => m.PlainText == "fix that").Error);
        Assert.DoesNotContain(rpc.Calls, c => c.Method == "prompt.submit");
    }
}
