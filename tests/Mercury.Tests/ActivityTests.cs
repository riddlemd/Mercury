using System.Text.Json.Nodes;
using Mercury.Core.Chat;

namespace Mercury.Tests;

public class ActivityTrackerTests
{
    private static JsonObject P(string json) => (JsonObject)JsonNode.Parse(json)!;

    [Fact]
    public void Given_a_live_turn_When_session_info_names_the_turns_start_Then_the_clock_uses_it()
    {
        // Given
        var tracker = new ActivityTracker();
        tracker.Apply("message.start", P("""{"turn_id":"t"}"""));
        var gatewayStart = DateTimeOffset.FromUnixTimeSeconds(1_797_000_000);

        // When
        var changed = tracker.Apply("session.info", new JsonObject { ["turn_started_at"] = gatewayStart.ToUnixTimeSeconds() });

        // Then
        Assert.True(changed);
        Assert.Equal(gatewayStart, tracker.Started);
    }

    [Fact]
    public void Given_the_captured_real_turn_When_tracked_frame_by_frame_Then_the_line_walks_through_what_happened()
    {
        // Given
        var tracker = new ActivityTracker();
        var seen = new List<string>();

        // When
        foreach (var e in ChatFixtures.Turn())
            if (tracker.Apply(e.Type, e.Payload as JsonObject) && tracker.Current is { } a)
                seen.Add(a.Detail is null ? a.Text : $"{a.Text}: {a.Detail}");

        // Then
        Assert.Equal(
            ["Waiting for response", "Deliberating", "Preparing terminal", "Running command: echo mercury-probe", "Reviewing tool output", "Writing"],
            seen.Distinct());
        Assert.Null(tracker.Current);
    }

    [Fact]
    public void Given_spinner_text_with_a_face_When_cleaned_Then_only_the_capitalised_verb_is_kept()
    {
        // Given
        var raw = "(⌐■_■) deliberating...";

        // When
        var label = ActivityTracker.CleanThinking(raw);

        // Then
        Assert.Equal("Deliberating", label);
        Assert.Equal("Synthesizing", ActivityTracker.CleanThinking(">⌐■-■ synthesizing..."));
        Assert.Equal("Thinking hard", ActivityTracker.CleanThinking("(o_O) thinking hard…"));
        Assert.Null(ActivityTracker.CleanThinking(""));
        Assert.Null(ActivityTracker.CleanThinking("(°ロ°) ..."));
    }

    [Fact]
    public void Given_a_running_tool_When_it_reports_progress_Then_the_message_and_percent_show()
    {
        // Given
        var tracker = new ActivityTracker();
        tracker.Apply("tool.start", P("""{"tool_id":"t","name":"mcp__browser__navigate","context":"example.com"}"""));

        // When
        tracker.Apply("tool.progress", P("""{"tool_id":"t","name":"mcp__browser__navigate","progress":3,"total":4,"message":"loading page"}"""));

        // Then
        Assert.Equal(new TurnActivity(ActivityKind.RunningTool, "Running navigate", "loading page", 75), tracker.Current! with { Since = null });
    }

    [Fact]
    public void Given_a_second_model_call_When_the_step_advances_Then_the_line_waits_and_names_the_step()
    {
        // Given
        var tracker = new ActivityTracker();
        tracker.Apply("message.start", P("""{"turn_id":"t"}"""));
        tracker.Apply("tool.complete", P("""{"tool_id":"x","name":"terminal"}"""));

        // When
        tracker.Apply("agent.step", P("""{"iteration":3}"""));

        // Then
        Assert.Equal((ActivityKind.Reviewing, 3), (tracker.Current!.Kind, tracker.Current.Step));
    }

    [Fact]
    public void Given_sub_agents_When_two_start_and_one_calls_a_tool_Then_the_line_counts_them_and_shows_the_tool()
    {
        // Given
        var tracker = new ActivityTracker();
        tracker.Apply("subagent.start", P("""{"goal":"read the docs"}"""));
        tracker.Apply("subagent.start", P("""{"goal":"scan the repo"}"""));
        var afterStarts = tracker.Current!.Text;

        // When
        tracker.Apply("subagent.tool", P("""{"goal":"scan the repo","tool_name":"search_files"}"""));

        // Then
        Assert.Equal("Delegating · 2 sub-agents", afterStarts);
        Assert.Equal(("Delegating · 2 sub-agents", "scan the repo → search_files"), (tracker.Current!.Text, tracker.Current.Detail));
    }

    [Fact]
    public void Given_the_last_sub_agent_finishes_When_tracked_Then_the_line_reviews_their_reports()
    {
        // Given
        var tracker = new ActivityTracker();
        tracker.Apply("subagent.start", P("""{"goal":"a"}"""));

        // When
        tracker.Apply("subagent.complete", P("""{"goal":"a"}"""));

        // Then
        Assert.Equal(("Reviewing tool output", "the sub-agents' reports"), (tracker.Current!.Text, tracker.Current.Detail));
    }

    [Fact]
    public void Given_a_compacting_status_When_tracked_Then_it_reads_as_compacting_with_the_gateways_words_as_detail()
    {
        // Given
        var tracker = new ActivityTracker();

        // When
        tracker.Apply("status.update", P("""{"kind":"compacting","text":"summarising 240 messages"}"""));

        // Then
        Assert.Equal(new TurnActivity(ActivityKind.Status, ActivityTracker.CompactingLabel, "summarising 240 messages"), tracker.Current! with { Since = null });
        Assert.True(tracker.Compacting);
    }

    [Fact]
    public void Given_compaction_running_When_the_turn_sends_other_work_Then_the_line_holds_until_the_gateway_reports_it_done()
    {
        // Given
        var tracker = new ActivityTracker();
        tracker.Apply("status.update", P("""{"kind":"compacting","text":"summarising"}"""));

        // When
        tracker.Apply("tool.start", P("""{"tool_id":"t0","name":"read_file","context":"a.cs"}"""));
        tracker.Apply("status.update", P("""{"kind":"lifecycle","text":"retrying the provider"}"""));
        var during = tracker.Current!.Text;
        tracker.Apply("status.update", P("""{"kind":"compacted","text":"✓ Context compaction complete — continuing turn..."}"""));
        var done = (tracker.Current!.Text, tracker.Compacting);
        tracker.Apply("tool.start", P("""{"tool_id":"t","name":"terminal","context":"make"}"""));

        // Then
        Assert.Equal(ActivityTracker.CompactingLabel, during);
        Assert.Equal(("Context compacted", false), done);
        Assert.Equal(ActivityKind.RunningTool, tracker.Current!.Kind);
    }

    [Fact]
    public void Given_a_manual_compress_When_it_ends_with_ready_Then_the_hold_lifts_and_a_stray_ready_changes_nothing()
    {
        // Given
        var tracker = new ActivityTracker();
        tracker.Apply("tool.start", P("""{"tool_id":"t","name":"terminal","context":"make"}"""));

        // When
        tracker.Apply("status.update", P("""{"kind":"ready","text":"ready"}"""));
        var untouched = tracker.Current!.Kind;
        tracker.Apply("status.update", P("""{"kind":"compressing","text":"compressing"}"""));
        var held = tracker.Compacting;
        tracker.Apply("status.update", P("""{"kind":"ready","text":"ready"}"""));

        // Then
        Assert.Equal(ActivityKind.RunningTool, untouched);
        Assert.True(held);
        Assert.False(tracker.Compacting);
    }

    [Fact]
    public void Given_compaction_running_When_the_turn_ends_Then_nothing_is_left_holding()
    {
        // Given
        var tracker = new ActivityTracker();
        tracker.Apply("status.update", P("""{"kind":"compacting","text":"summarising"}"""));

        // When
        tracker.Apply("message.complete", P("""{}"""));

        // Then
        Assert.False(tracker.Compacting);
        Assert.Null(tracker.Current);
    }

    [Fact]
    public async Task Given_a_step_running_When_only_its_progress_changes_Then_its_step_clock_keeps_counting_from_the_start()
    {
        // Given
        var tracker = new ActivityTracker();
        tracker.Apply("tool.start", P("""{"tool_id":"t","name":"terminal","context":"make"}"""));
        var started = tracker.Current!.Since;
        await Task.Delay(20);

        // When
        tracker.Apply("tool.progress", P("""{"tool_id":"t","name":"terminal","percent":40,"message":"compiling"}"""));

        // Then
        Assert.NotNull(started);
        Assert.Equal(started, tracker.Current!.Since);
    }

    [Fact]
    public async Task Given_a_step_running_When_the_next_step_begins_Then_the_step_clock_restarts()
    {
        // Given
        var tracker = new ActivityTracker();
        tracker.Apply("tool.start", P("""{"tool_id":"t","name":"terminal"}"""));
        var first = tracker.Current!.Since;
        await Task.Delay(20);

        // When
        tracker.Apply("tool.complete", P("""{"tool_id":"t","name":"terminal"}"""));

        // Then
        Assert.True(tracker.Current!.Since > first);
    }

    [Fact]
    public void Given_a_heartbeat_status_When_tracked_Then_the_line_does_not_change()
    {
        // Given
        var tracker = new ActivityTracker();
        tracker.Apply("tool.start", P("""{"tool_id":"t","name":"terminal"}"""));

        // When
        var changed = tracker.Apply("status.update", P("""{"kind":"heartbeat","text":"still working"}"""));

        // Then
        Assert.False(changed);
        Assert.Equal("Running command", tracker.Current!.Text);
    }

    [Fact]
    public void Given_the_model_reviewing_a_tools_output_When_its_spinner_word_arrives_Then_the_line_keeps_reviewing()
    {
        // Given
        var tracker = new ActivityTracker();
        tracker.Apply("tool.complete", P("""{"tool_id":"t","name":"terminal"}"""));

        // When
        tracker.Apply("thinking.delta", P("""{"text":"(°ロ°) pondering..."}"""));

        // Then
        Assert.Equal(ActivityKind.Reviewing, tracker.Current!.Kind);
    }

    [Fact]
    public void Given_a_tool_running_When_spinner_text_arrives_Then_the_tool_stays_on_the_line()
    {
        // Given
        var tracker = new ActivityTracker();
        tracker.Apply("tool.start", P("""{"tool_id":"t","name":"terminal"}"""));

        // When
        tracker.Apply("thinking.delta", P("""{"text":"(°ロ°) pondering..."}"""));

        // Then
        Assert.Equal("Running command", tracker.Current!.Text);
    }

    [Fact]
    public void Given_a_long_multiline_detail_When_shown_Then_it_is_one_line_capped_at_120_characters()
    {
        // Given
        var tracker = new ActivityTracker();
        var context = string.Join("\n", Enumerable.Repeat("echo something long", 20));

        // When
        tracker.Apply("tool.start", new JsonObject { ["tool_id"] = "t", ["name"] = "terminal", ["context"] = context });

        // Then
        Assert.DoesNotContain("\n", tracker.Current!.Detail);
        Assert.Equal(120, tracker.Current.Detail!.Length);
    }

    [Fact]
    public void Given_the_turn_completes_When_tracked_Then_the_line_and_clock_clear()
    {
        // Given
        var tracker = new ActivityTracker();
        tracker.Sending();

        // When
        tracker.Apply("message.complete", P("""{"status":"complete"}"""));

        // Then
        Assert.Null(tracker.Current);
        Assert.Null(tracker.Started);
    }

    [Fact]
    public void Given_a_turn_running_When_another_message_is_queued_Then_the_line_keeps_its_work_and_says_so()
    {
        // Given
        var tracker = new ActivityTracker();
        tracker.Apply("tool.start", P("""{"tool_id":"t","name":"terminal","context":"make"}"""));

        // When
        tracker.Queued();

        // Then
        Assert.Equal(("Running command", "Your next message is queued behind this turn"), (tracker.Current!.Text, tracker.Current.Detail));
    }
}

public class ChatSessionActivityTests
{
    [Fact]
    public async Task Given_a_sent_prompt_When_the_receipt_and_turn_events_arrive_Then_the_session_reports_each_activity_then_none()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["session.resume"] = _ => FakeRpc.Snapshot();
        rpc.Answers["session.transcript"] = _ => FakeRpc.Page(null);
        rpc.Answers["prompt.submit"] = _ => JsonNode.Parse("""{"status":"started"}""");
        var session = new ChatSession(rpc, "default", "s1", true);
        await session.OpenAsync();

        // When
        await session.SendAsync("go");
        var afterSend = session.Activity?.Text;
        session.HandleEvent(new("tool.start", "s1", JsonNode.Parse("""{"tool_id":"x","name":"terminal","context":"ls"}"""), new JsonObject { ["seq"] = 11 }));
        var running = session.Activity;
        session.HandleEvent(new("message.complete", "s1", JsonNode.Parse("""{"text":"done","status":"complete"}"""), new JsonObject { ["seq"] = 12 }));

        // Then
        Assert.Equal("Waiting for response", afterSend);
        Assert.Equal(("Running command", "ls"), (running!.Text, running.Detail));
        Assert.Null(session.Activity);
        Assert.Null(session.ActivityStarted);
    }

    [Fact]
    public async Task Given_a_turn_that_ends_without_a_completion_When_the_gateway_reports_not_running_Then_the_activity_clears()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["session.resume"] = _ => FakeRpc.Snapshot();
        rpc.Answers["session.transcript"] = _ => FakeRpc.Page(null);
        rpc.Answers["prompt.submit"] = _ => JsonNode.Parse("""{"status":"started"}""");
        var session = new ChatSession(rpc, "default", "s1", true);
        await session.OpenAsync();
        await session.SendAsync("go");
        session.HandleEvent(new("message.start", "s1", JsonNode.Parse("""{"turn_id":"t"}"""), new JsonObject { ["seq"] = 11 }));

        // When
        session.HandleEvent(new("session.info", "s1", JsonNode.Parse("""{"running":false}"""), new JsonObject { ["seq"] = 12 }));

        // Then
        Assert.False(session.TurnLive);
        Assert.Null(session.Activity);
        Assert.Null(session.ActivityStarted);
    }

    [Fact]
    public async Task Given_submit_fails_When_sending_Then_no_activity_lingers()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["session.resume"] = _ => FakeRpc.Snapshot();
        rpc.Answers["session.transcript"] = _ => FakeRpc.Page(null);
        rpc.Failures["prompt.submit"] = new Mercury.Core.Gateway.GatewayRpcException("prompt.submit", 1, "busy");
        var session = new ChatSession(rpc, "default", "s1", true);
        await session.OpenAsync();

        // When
        await session.SendAsync("go");

        // Then
        Assert.Null(session.Activity);
    }

    [Fact]
    public async Task Given_an_activity_only_event_When_handled_Then_listeners_hear_a_coalescable_change()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["session.resume"] = _ => FakeRpc.Snapshot();
        rpc.Answers["session.transcript"] = _ => FakeRpc.Page(null);
        var session = new ChatSession(rpc, "default", "s1", true);
        await session.OpenAsync();
        session.HandleEvent(new("message.start", "s1", JsonNode.Parse("""{"turn_id":"t"}"""), new JsonObject { ["seq"] = 11 }));
        var heard = new List<bool>();
        session.Changed += structural => heard.Add(structural);

        // When
        session.HandleEvent(new("tool.generating", "s1", JsonNode.Parse("""{"name":"terminal"}"""), new JsonObject { ["seq"] = 12 }));

        // Then
        Assert.Equal([false], heard);
        Assert.Equal("Preparing terminal", session.Activity!.Text);
    }
}
