using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

public class SubagentTrackerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    private static JsonObject P(string json) => (JsonObject)JsonNode.Parse(json)!;

    // The live event shape (keys as the gateway sent them in a real delegation).
    private static JsonObject Ev(string extra = "") => P($$"""{"goal":"Reply with: pong","task_count":1,"task_index":0,"subagent_id":"sa-0-1","child_session_id":"c1","depth":0,"model":"opus"{{extra}}}""");

    [Fact]
    public void Given_a_child_spawning_then_running_When_its_events_arrive_Then_it_moves_from_queued_to_running_with_its_details()
    {
        // Given
        var tracker = new SubagentTracker(() => T0);

        // When
        var queued = tracker.Apply("subagent.spawn_requested", Ev(), "tool-1")!.Status;
        tracker.Apply("subagent.start", Ev(""","delegation_id":"deleg_1" """), "tool-2");
        var row = tracker.Apply("subagent.progress", Ev(""","text":"a line" """))!;

        // Then
        Assert.Equal(SubagentStatus.Queued, queued);
        Assert.Equal((SubagentStatus.Running, "deleg_1", "opus", T0, "tool-1"), (row.Status, row.DelegationId, row.Model, row.StartedAt, row.ToolId));
        Assert.Single(tracker.All);
    }

    [Fact]
    public void Given_activity_When_it_arrives_Then_tools_read_as_the_reference_and_a_run_of_thinking_is_one_line()
    {
        // Given
        var tracker = new SubagentTracker();

        // When
        tracker.Apply("subagent.thinking", Ev(""","text":"Let me   think" """));
        tracker.Apply("subagent.thinking", Ev(""","text":"Let me think harder" """));
        tracker.Apply("subagent.tool", Ev(""","tool_name":"read_file","tool_preview":"src/app.cs" """));
        tracker.Apply("subagent.progress", Ev(""","text":"🔀 read_file, terminal" """));
        var row = tracker.Apply("subagent.thinking", Ev(""","text":"Now I know" """))!;

        // Then
        Assert.Equal(["Let me think harder", "Read File(\"src/app.cs\")", "🔀 read_file, terminal", "Now I know"], row.Lines);
    }

    [Theory]
    [InlineData("completed", SubagentStatus.Completed)]
    [InlineData("failed", SubagentStatus.Failed)]
    [InlineData("error", SubagentStatus.Failed)]
    [InlineData("cancelled", SubagentStatus.Interrupted)]
    [InlineData("interrupted", SubagentStatus.Interrupted)]
    [InlineData("running", SubagentStatus.Failed)]
    [InlineData("", SubagentStatus.Failed)]
    public void Given_a_completion_When_applied_Then_a_status_it_cannot_place_fails_closed(string status, SubagentStatus expected)
    {
        // Given
        var tracker = new SubagentTracker();

        // When
        var row = tracker.Apply("subagent.complete", Ev($$""","status":"{{status}}" """))!;

        // Then
        Assert.Equal(expected, row.Status);
    }

    [Fact]
    public void Given_a_completion_When_applied_Then_it_keeps_the_summary_and_duration()
    {
        // Given
        var tracker = new SubagentTracker();
        tracker.Apply("subagent.start", Ev());

        // When
        var row = tracker.Apply("subagent.complete", Ev(""","status":"completed","summary":"pong","duration_seconds":1.4,"input_tokens":100,"output_tokens":5"""))!;

        // Then
        Assert.Equal(("pong", 1.4, "pong"), (row.Summary, row.DurationSeconds!.Value, row.LastLine));
        Assert.False(row.Live);
    }

    [Fact]
    public void Given_a_timeout_without_a_summary_When_applied_Then_the_line_says_how_long_it_ran()
    {
        // Given / When
        var row = new SubagentTracker().Apply("subagent.complete", Ev(""","status":"timeout","duration_seconds":12.4"""))!;

        // Then
        Assert.Equal((SubagentStatus.Failed, "Timed out after 12s"), (row.Status, row.LastLine));
    }

    [Fact]
    public void Given_a_finished_child_When_later_events_arrive_Then_they_change_nothing()
    {
        // Given
        var tracker = new SubagentTracker();
        tracker.Apply("subagent.complete", Ev(""","status":"completed","summary":"done" """));

        // When
        var late = tracker.Apply("subagent.thinking", Ev(""","text":"stray" """));

        // Then
        Assert.Null(late);
        Assert.Equal((SubagentStatus.Completed, "done"), (tracker.All[0].Status, tracker.All[0].LastLine));
    }

    [Fact]
    public void Given_a_start_whose_text_is_the_goal_When_applied_Then_no_line_repeats_the_goal()
    {
        // Given
        var tracker = new SubagentTracker();

        // When: as the live gateway sends it
        var row = tracker.Apply("subagent.start", Ev(""","text":"Reply with: pong" """))!;
        tracker.Apply("subagent.start", P("""{"goal":"g2","subagent_id":"sa-1","text":"warming up"}"""));

        // Then
        Assert.Empty(row.Lines);
        Assert.Equal("warming up", tracker.Find("sa-1")!.LastLine);
    }

    [Fact]
    public void Given_events_without_a_subagent_id_When_applied_Then_parent_index_and_goal_name_the_child()
    {
        // Given
        var tracker = new SubagentTracker();

        // When
        tracker.Apply("subagent.start", P("""{"goal":"a","task_index":1,"parent_id":"sa-0-9"}"""));
        tracker.Apply("subagent.start", P("""{"goal":"a","task_index":1,"parent_id":"sa-0-9"}"""));
        tracker.Apply("subagent.start", P("""{"goal":"b","task_index":2,"parent_id":"sa-0-9"}"""));

        // Then
        Assert.Equal(["sa-0-9:1:a", "sa-0-9:2:b"], tracker.All.Select(r => r.Id));
    }

    [Fact]
    public void Given_a_chatty_child_When_it_passes_the_line_cap_Then_only_the_latest_lines_stay()
    {
        // Given
        var tracker = new SubagentTracker();

        // When
        for (var i = 0; i < 30; i++) tracker.Apply("subagent.progress", Ev($$""","text":"line {{i}}" """));

        // Then
        Assert.Equal(SubagentState.MaxLines, tracker.All[0].Lines.Count);
        Assert.Equal(("line 6", "line 29"), (tracker.All[0].Lines[0], tracker.All[0].LastLine));
    }

    [Fact]
    public void Given_other_events_When_applied_Then_they_are_ignored()
    {
        // Given / When / Then
        Assert.Null(new SubagentTracker().Apply("message.delta", Ev()));
        Assert.Null(new SubagentTracker().Apply("subagent.start", null));
    }

    [Fact]
    public void Given_long_text_When_compacted_Then_whitespace_folds_and_it_ends_with_an_ellipsis()
    {
        // Given / When / Then
        Assert.Equal("a b", SubagentTracker.Compact(" a \n\t b ", 10));
        Assert.Equal("abcd…", SubagentTracker.Compact("abcdefgh", 5));
        Assert.Equal("abcde", SubagentTracker.Compact("abcde", 5));
        Assert.Equal("Web Search", SubagentTracker.ToolLine("web_search", null));
    }
}

public class DelegateCardTests
{
    private static ToolPart Call(string args, ToolStatus status = ToolStatus.Done, string? result = null, string id = "t1") =>
        new() { ToolId = id, Name = DelegateCard.ToolName, Args = args, Status = status, Result = result };

    private static SubagentState Child(string id, int index, string goal, SubagentStatus status, string tool = "t1", int depth = 0)
    {
        var s = new SubagentState { Id = id, TaskIndex = index, Goal = goal, Status = status, ToolId = tool, Depth = depth, StartedAt = DateTimeOffset.UnixEpoch, Model = "opus" };
        s.Lines.Add($"{goal} working");
        return s;
    }

    private static string Shape(IEnumerable<DelegateRow>? rows) => string.Join(" | ", rows?.Select(r => $"{r.Goal}:{r.Status}") ?? ["null"]);

    [Fact]
    public void Given_a_stored_call_with_tasks_and_nothing_live_When_carded_Then_each_task_ran_in_the_background()
    {
        // Given: the stored row keeps only the arguments
        var call = Call("""{"tasks":[{"goal":"one"},{"goal":"two"},{}]}""");

        // When / Then
        Assert.Equal("one:Dispatched | two:Dispatched | Task 3:Dispatched", Shape(DelegateCard.Rows(call, [])));
    }

    [Fact]
    public void Given_a_background_call_whose_tasks_finished_after_a_reload_When_outcomes_arrive_Then_its_card_settles()
    {
        // Given: a split background call (units), its children gone from the live list after a process reload
        var call = Call("""{"tasks":[{"goal":"one"},{"goal":"two"},{"goal":"three"}]}""",
            result: """{"status":"dispatched","delegation_id":"d1","units":[{"delegation_id":"d1","task_indexes":[0,1]},{"delegation_id":"d2","task_indexes":[2]}]}""");
        var tracker = new SubagentTracker();

        // When
        var changed = tracker.Settle(
            System.Text.Json.Nodes.JsonNode.Parse("""[{"delegation_id":"d1","task_index":0,"status":"completed"},{"delegation_id":"d2","task_index":2,"status":"interrupted"}]""") as System.Text.Json.Nodes.JsonArray,
            System.Text.Json.Nodes.JsonNode.Parse("""[{"delegation_id":"d1","task_index":1,"status":"failed","error":"model refused"}]""") as System.Text.Json.Nodes.JsonArray);
        var rows = DelegateCard.Rows(call, [], tracker.Outcome)!;

        // Then
        Assert.True(changed);
        Assert.Equal("one:Completed | two:Failed | three:Interrupted", Shape(rows));
        Assert.Equal("model refused", rows[1].LastLine);
        Assert.False(tracker.Settle(null, null));
    }

    [Fact]
    public void Given_a_call_still_running_When_carded_Then_its_tasks_show_running_before_any_child_reports()
    {
        // Given / When / Then
        Assert.Equal("solo:Running", Shape(DelegateCard.Rows(Call("""{"goal":"solo"}""", ToolStatus.Running), [])));
    }

    [Fact]
    public void Given_live_children_When_carded_Then_each_task_shows_its_own_child_and_others_calls_children_are_not_adopted()
    {
        // Given
        var call = Call("""{"tasks":[{"goal":"one"},{"goal":"two"}]}""");
        SubagentState[] children =
        [
            Child("x", 0, "one", SubagentStatus.Failed, tool: "t9"),
            Child("n", 0, "one", SubagentStatus.Failed, depth: 1),
            Child("b", 1, "two", SubagentStatus.Completed),
            Child("a", 0, "one", SubagentStatus.Running),
        ];

        // When
        var rows = DelegateCard.Rows(call, children)!;

        // Then
        Assert.Equal("one:Running | two:Completed", Shape(rows));
        Assert.Equal(("one working", "opus", "a"), (rows[0].LastLine, rows[0].Model, rows[0].SubagentId));
    }

    [Fact]
    public void Given_a_child_whose_index_differs_When_carded_Then_it_still_joins_its_task_by_goal()
    {
        // Given
        var call = Call("""{"tasks":[{"goal":"one"},{"goal":"two"}]}""");

        // When
        var rows = DelegateCard.Rows(call, [Child("b", 5, "two", SubagentStatus.Completed)])!;

        // Then
        Assert.Equal("one:Dispatched | two:Completed", Shape(rows));
    }

    [Fact]
    public void Given_two_tasks_with_the_same_goal_and_one_child_When_carded_Then_the_child_fills_one_row_only()
    {
        // Given
        var call = Call("""{"tasks":[{"goal":"same"},{"goal":"same"}]}""");

        // When / Then
        Assert.Equal("same:Completed | same:Dispatched", Shape(DelegateCard.Rows(call, [Child("a", 0, "same", SubagentStatus.Completed)])));
    }

    [Fact]
    public void Given_a_synchronous_result_When_carded_Then_rows_settle_from_it()
    {
        // Given
        var call = Call("""{"tasks":[{"goal":"one"},{"goal":"two"}]}""",
            result: """{"results":[{"status":"ok","summary":"fine","duration_seconds":3,"model":"m"},{"status":"timeout"}]}""");

        // When
        var rows = DelegateCard.Rows(call, [])!;

        // Then
        Assert.Equal("one:Completed | two:Failed", Shape(rows));
        Assert.Equal(("fine", 3.0, "m"), (rows[0].LastLine, rows[0].DurationSeconds!.Value, rows[0].Model));
    }

    [Fact]
    public void Given_goals_only_in_the_dispatch_handle_When_carded_Then_the_handle_names_them()
    {
        // Given: the handle as a stored tool row keeps it (a JSON string)
        var handle = JsonValue.Create("""{"status":"dispatched","goals":["from handle"],"delegation_id":"deleg_1"}""")!.ToJsonString();

        // When / Then
        Assert.Equal("from handle:Dispatched", Shape(DelegateCard.Rows(Call("{}", result: handle), [])));
    }

    [Theory]
    [InlineData("""{"action":"list"}""")]
    [InlineData("""{"action":"steer","subagent_id":"sa-0-1","message":"hi"}""")]
    [InlineData("not json")]
    [InlineData(null)]
    public void Given_a_call_naming_no_task_When_carded_Then_it_is_no_card(string? args)
    {
        // Given / When / Then
        Assert.Null(DelegateCard.Rows(Call(args!), []));
    }

    [Fact]
    public void Given_another_tool_When_carded_Then_it_is_no_card()
    {
        // Given / When / Then
        Assert.Null(DelegateCard.Rows(new ToolPart { ToolId = "t", Name = "terminal", Args = """{"goal":"x"}""" }, []));
    }
}

public class SubagentSessionTests
{
    private static long s_seq = 2000;

    private static GatewayEvent Ev(string type, string payload) =>
        new(type, "s1", JsonNode.Parse(payload), new JsonObject { ["seq"] = Interlocked.Increment(ref s_seq), ["session_id"] = "s1", ["type"] = type });

    private static async Task<(FakeRpc Rpc, ChatSession Session)> OpenAsync()
    {
        var rpc = new FakeRpc();
        rpc.Answers["session.resume"] = _ => FakeRpc.Snapshot();
        rpc.Answers["session.transcript"] = _ => FakeRpc.Page(null, "q1", "a1");
        var session = new ChatSession(rpc, "default", "s1", true);
        await session.OpenAsync();
        return (rpc, session);
    }

    private const string Child = """{"goal":"Reply: pong","task_count":1,"task_index":0,"subagent_id":"sa-0-1","depth":0""";

    [Fact]
    public async Task Given_a_delegate_call_When_its_child_reports_Then_the_child_belongs_to_that_call_and_its_bubble_repaints()
    {
        // Given
        var (_, session) = await OpenAsync();
        session.HandleEvent(Ev("message.start", """{"turn_id":"t1"}"""));
        session.HandleEvent(Ev("tool.start", """{"tool_id":"d1","name":"delegate_task","args":{"goal":"Reply: pong"}}"""));
        var bubble = session.Messages[^1];
        var before = bubble.Version;
        var changes = 0;
        session.Changed += structural => { if (structural) changes++; };

        // When
        session.HandleEvent(Ev("subagent.spawn_requested", Child + "}"));
        session.HandleEvent(Ev("subagent.thinking", Child + ""","text":"hmm"}"""));

        // Then
        var child = Assert.Single(session.Subagents);
        Assert.Equal(("d1", SubagentStatus.Running, "hmm"), (child.ToolId, child.Status, child.LastLine));
        Assert.True(bubble.Version > before);
        Assert.Equal(2, changes);
    }

    [Fact]
    public async Task Given_the_turn_ended_When_a_background_child_completes_Then_its_completion_still_lands()
    {
        // Given
        var (_, session) = await OpenAsync();
        session.HandleEvent(Ev("message.start", """{"turn_id":"t1"}"""));
        session.HandleEvent(Ev("tool.start", """{"tool_id":"d1","name":"delegate_task","args":{"goal":"Reply: pong"}}"""));
        session.HandleEvent(Ev("subagent.start", Child + "}"));
        session.HandleEvent(Ev("message.complete", """{"text":"dispatched","status":"interrupted"}"""));

        // When
        session.HandleEvent(Ev("subagent.complete", Child + ""","status":"completed","summary":"pong"}"""));

        // Then
        Assert.False(session.TurnLive);
        Assert.Equal((SubagentStatus.Completed, "pong"), (session.Subagents[0].Status, session.Subagents[0].LastLine));
    }

    [Fact]
    public async Task Given_a_snapshot_When_events_keep_arriving_Then_the_copy_already_read_does_not_change()
    {
        // Given
        var (_, session) = await OpenAsync();
        session.HandleEvent(Ev("subagent.start", Child + "}"));
        var read = session.Subagents[0];

        // When
        session.HandleEvent(Ev("subagent.progress", Child + ""","text":"later"}"""));

        // Then
        Assert.Empty(read.Lines);
        Assert.Equal("later", session.Subagents[0].LastLine);
    }

    [Theory]
    [InlineData("queued", "Queued for the next checkpoint")]
    [InlineData("rejected", "The subagent did not accept the request")]
    public async Task Given_a_running_child_When_steered_Then_the_parent_session_names_it_and_the_answer_is_said(string status, string note)
    {
        // Given
        var (rpc, session) = await OpenAsync();
        rpc.Answers["subagent.steer"] = _ => new JsonObject { ["status"] = status };

        // When
        var said = await session.SteerSubagentAsync("sa-0-1", "  focus on tests ");

        // Then
        Assert.Equal(note, said);
        Assert.Equal("""{"session_id":"s1","subagent_id":"sa-0-1","text":"focus on tests"}""", rpc.Last("subagent.steer").ToJsonString());
    }

    [Fact]
    public async Task Given_blank_instructions_When_steered_Then_nothing_is_sent()
    {
        // Given
        var (rpc, session) = await OpenAsync();

        // When
        var said = await session.SteerSubagentAsync("sa-0-1", "   ");

        // Then
        Assert.Equal("Nothing to send.", said);
        Assert.DoesNotContain(rpc.Calls, c => c.Method == "subagent.steer");
    }

    [Theory]
    [InlineData(true, "Stop requested")]
    [InlineData(false, "The subagent did not accept the request")]
    public async Task Given_a_child_When_stopped_Then_the_answer_says_whether_it_was_found(bool found, string note)
    {
        // Given
        var (rpc, session) = await OpenAsync();
        rpc.Answers["subagent.interrupt"] = _ => new JsonObject { ["found"] = found };

        // When
        var said = await session.StopSubagentAsync("sa-0-1");

        // Then
        Assert.Equal(note, said);
        Assert.Equal("""{"session_id":"s1","subagent_id":"sa-0-1"}""", rpc.Last("subagent.interrupt").ToJsonString());
    }

    [Fact]
    public async Task Given_the_gateway_refuses_When_stopping_Then_the_reason_is_said()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        rpc.Failures["subagent.interrupt"] = new GatewayRpcException("subagent.interrupt", 4001, "not_found");

        // When / Then
        Assert.Equal("subagent.interrupt: not_found", await session.StopSubagentAsync("sa-0-1"));
    }
}
