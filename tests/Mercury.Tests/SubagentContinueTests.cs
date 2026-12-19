using System.Text.Json.Nodes;
using Mercury.Core.Chat;

namespace Mercury.Tests;

/// <summary><c>delegate_task action='continue'</c> runs a finished child again under the SAME subagent_id and a NEW
/// delegation_id (<c>agent/subagents/continuation.py</c>): its spawn_requested carries no delegation_id (the id is
/// stamped after the build), start/tool/complete carry the new one.</summary>
public class SubagentContinueTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

    private static JsonObject P(string json) => (JsonObject)JsonNode.Parse(json)!;

    private static JsonObject Ev(string? delegation, string extra = "", string id = "sa-0-1", int index = 0, int count = 1) =>
        P($$"""{"goal":"Reply with the word ready","task_count":{{count}},"task_index":{{index}},"subagent_id":"{{id}}","depth":0,"model":"opus"{{(delegation is null ? "" : $",\"delegation_id\":\"{delegation}\"")}}{{extra}}}""");

    private static JsonArray List(string json) => (JsonArray)JsonNode.Parse(json)!;

    private static SubagentTracker Finished(out Func<DateTimeOffset> now, string summary = "ready")
    {
        var clock = T0;
        now = () => clock;
        var tracker = new SubagentTracker(() => clock);
        tracker.Apply("subagent.spawn_requested", Ev(null), "tool-1");
        tracker.Apply("subagent.start", Ev("deleg_1"), "tool-1");
        tracker.Apply("subagent.complete", Ev("deleg_1", $$""","status":"completed","summary":"{{summary}}","duration_seconds":1.5"""), "tool-1");
        return tracker;
    }

    [Fact]
    public void Given_a_finished_child_When_its_continue_starts_under_a_new_delegation_Then_it_runs_again_with_a_divider()
    {
        // Given
        var tracker = Finished(out _);

        // When
        var row = tracker.Apply("subagent.start", Ev("deleg_2"), "tool-9")!;

        // Then
        Assert.Equal((SubagentStatus.Running, "deleg_2", (double?)null, (string?)null), (row.Status, row.DelegationId, row.DurationSeconds, row.Summary));
        Assert.Equal(["ready", SubagentTracker.ContinuedLine], row.Lines);
        Assert.True(row.Live);
        Assert.Single(tracker.All);
    }

    [Fact]
    public void Given_a_finished_child_When_the_continues_spawn_request_arrives_without_a_delegation_Then_it_is_queued_as_a_new_run()
    {
        // Given
        var tracker = Finished(out _);

        // When
        var row = tracker.Apply("subagent.spawn_requested", Ev(null), "tool-9")!;

        // Then
        Assert.Equal((SubagentStatus.Queued, (string?)null), (row.Status, row.DelegationId));
        Assert.Equal(["ready", SubagentTracker.ContinuedLine], row.Lines);
        Assert.Null(row.Summary);
    }

    [Fact]
    public void Given_a_spawn_request_already_revived_the_row_When_the_start_follows_Then_the_divider_is_not_repeated()
    {
        // Given
        var tracker = Finished(out _);
        tracker.Apply("subagent.spawn_requested", Ev(null), "tool-9");

        // When
        var row = tracker.Apply("subagent.start", Ev("deleg_2"), "tool-9")!;

        // Then
        Assert.Equal((SubagentStatus.Running, "deleg_2"), (row.Status, row.DelegationId));
        Assert.Equal(["ready", SubagentTracker.ContinuedLine], row.Lines);
    }

    [Fact]
    public void Given_a_revived_child_When_its_second_run_completes_Then_it_is_completed_with_the_new_summary()
    {
        // Given
        var tracker = Finished(out _);
        tracker.Apply("subagent.spawn_requested", Ev(null), "tool-9");
        tracker.Apply("subagent.start", Ev("deleg_2"), "tool-9");

        // When
        var row = tracker.Apply("subagent.complete", Ev("deleg_2", ",\"status\":\"completed\",\"summary\":\"again\",\"duration_seconds\":2"), "tool-9")!;

        // Then
        Assert.Equal((SubagentStatus.Completed, "again", 2.0, "deleg_2"), (row.Status, row.Summary, row.DurationSeconds, row.DelegationId));
        Assert.Equal(["ready", SubagentTracker.ContinuedLine, "again"], row.Lines);
    }

    [Fact]
    public void Given_a_revived_child_When_a_tool_of_the_new_run_arrives_Then_it_is_running_with_that_line()
    {
        // Given
        var tracker = Finished(out _);

        // When
        var row = tracker.Apply("subagent.tool", Ev("deleg_2", ",\"tool_name\":\"terminal\""))!;

        // Then
        Assert.Equal(SubagentStatus.Running, row.Status);
        Assert.Equal(["ready", SubagentTracker.ContinuedLine, "Terminal"], row.Lines);
    }

    [Fact]
    public void Given_a_finished_child_When_trailing_events_of_the_same_delegation_arrive_Then_it_stays_completed()
    {
        // Given
        var tracker = Finished(out _);

        // When
        var thinking = tracker.Apply("subagent.thinking", Ev("deleg_1", ",\"text\":\"late\""));
        var start = tracker.Apply("subagent.start", Ev("deleg_1"));
        var tool = tracker.Apply("subagent.tool", Ev(null, ",\"tool_name\":\"terminal\""));

        // Then
        Assert.Null(thinking);
        Assert.Null(start);
        Assert.Null(tool);
        var row = tracker.Find("sa-0-1")!;
        Assert.Equal((SubagentStatus.Completed, "ready"), (row.Status, row.Summary));
        Assert.Equal(["ready"], row.Lines);
    }

    [Fact]
    public void Given_a_revived_child_When_a_late_event_of_the_old_delegation_arrives_Then_the_run_is_not_disturbed()
    {
        // Given
        var tracker = Finished(out _);
        tracker.Apply("subagent.start", Ev("deleg_2"));

        // When: the old run's trailing frame names the old delegation, which is not the row's now
        var late = tracker.Apply("subagent.thinking", Ev("deleg_1", ",\"text\":\"late\""));

        // Then
        Assert.Equal("deleg_2", tracker.Find("sa-0-1")!.DelegationId);
        Assert.True(tracker.Find("sa-0-1")!.Live);
        Assert.DoesNotContain("late", tracker.Find("sa-0-1")!.Lines);
        _ = late;
    }

    [Fact]
    public void Given_a_continued_run_that_finished_again_When_its_trailing_frame_arrives_Then_it_stays_completed()
    {
        // Given
        var tracker = Finished(out _);
        tracker.Apply("subagent.start", Ev("deleg_2"));
        tracker.Apply("subagent.complete", Ev("deleg_2", ",\"status\":\"completed\",\"summary\":\"again\""));

        // When
        var late = tracker.Apply("subagent.thinking", Ev("deleg_2", ",\"text\":\"late\""));

        // Then
        Assert.Null(late);
        Assert.Equal(SubagentStatus.Completed, tracker.Find("sa-0-1")!.Status);
    }

    [Fact]
    public void Given_a_finished_child_When_it_is_revived_Then_the_elapsed_timer_restarts()
    {
        // Given
        var clock = T0;
        var tracker = new SubagentTracker(() => clock);
        tracker.Apply("subagent.start", Ev("deleg_1"));
        tracker.Apply("subagent.complete", Ev("deleg_1", ",\"status\":\"completed\""));
        clock = T0.AddMinutes(5);

        // When
        var row = tracker.Apply("subagent.start", Ev("deleg_2"))!;

        // Then
        Assert.Equal(T0.AddMinutes(5), row.StartedAt);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("interrupted")]
    public void Given_a_failed_or_interrupted_child_When_continued_Then_it_runs_again(string status)
    {
        // Given
        var tracker = new SubagentTracker(() => T0);
        tracker.Apply("subagent.start", Ev("deleg_1"));
        tracker.Apply("subagent.complete", Ev("deleg_1", $$""","status":"{{status}}","summary":"x" """));

        // When
        var row = tracker.Apply("subagent.start", Ev("deleg_2"))!;

        // Then
        Assert.Equal(SubagentStatus.Running, row.Status);
    }

    [Fact]
    public void Given_a_live_child_When_a_start_names_a_different_delegation_Then_it_is_just_updated_with_no_divider()
    {
        // Given
        var tracker = new SubagentTracker(() => T0);
        tracker.Apply("subagent.spawn_requested", Ev(null));

        // When
        var row = tracker.Apply("subagent.start", Ev("deleg_1"))!;

        // Then
        Assert.Equal(SubagentStatus.Running, row.Status);
        Assert.Empty(row.Lines);
    }

    [Fact]
    public void Given_a_finished_child_When_the_list_shows_it_running_under_a_new_delegation_Then_it_is_revived()
    {
        // Given
        var tracker = Finished(out _);

        // When
        var changed = tracker.Reconcile(List("""[{"subagent_id":"sa-0-1","goal":"Reply with the word ready","delegation_id":"deleg_2","status":"running","depth":0,"tool_count":0,"accepting_steer":true}]"""));

        // Then
        var row = tracker.Find("sa-0-1")!;
        Assert.True(changed);
        Assert.Equal((SubagentStatus.Running, "deleg_2", (string?)null), (row.Status, row.DelegationId, row.Summary));
        Assert.Equal(["ready", SubagentTracker.ContinuedLine], row.Lines);
    }

    [Fact]
    public void Given_a_finished_child_When_the_list_shows_it_queued_under_a_new_delegation_Then_it_is_queued_again()
    {
        // Given
        var tracker = Finished(out _);

        // When
        tracker.Reconcile(List("""[{"subagent_id":"sa-0-1","goal":"g","delegation_id":"deleg_2","status":"queued"}]"""));

        // Then
        Assert.Equal(SubagentStatus.Queued, tracker.Find("sa-0-1")!.Status);
    }

    [Theory]
    [InlineData("running")]
    [InlineData("completed")]
    public void Given_a_finished_child_When_the_list_names_the_same_delegation_Then_it_is_unchanged(string listed)
    {
        // Given
        var tracker = Finished(out _);

        // When
        var changed = tracker.Reconcile(List($$"""[{"subagent_id":"sa-0-1","goal":"g","delegation_id":"deleg_1","status":"{{listed}}"}]"""));

        // Then
        var row = tracker.Find("sa-0-1")!;
        Assert.False(changed);
        Assert.Equal((SubagentStatus.Completed, "ready"), (row.Status, row.Summary));
    }

    [Fact]
    public void Given_a_finished_child_When_the_list_shows_it_finished_under_a_new_delegation_Then_it_stays_finished()
    {
        // Given
        var tracker = Finished(out _);

        // When
        var changed = tracker.Reconcile(List("""[{"subagent_id":"sa-0-1","goal":"g","delegation_id":"deleg_2","status":"completed"}]"""));

        // Then
        Assert.False(changed);
        Assert.Equal("deleg_1", tracker.Find("sa-0-1")!.DelegationId);
    }

    [Fact]
    public void Given_a_finished_child_When_the_list_omits_a_delegation_Then_it_is_unchanged()
    {
        // Given
        var tracker = Finished(out _);

        // When
        var changed = tracker.Reconcile(List("""[{"subagent_id":"sa-0-1","goal":"g","status":"running"}]"""));

        // Then
        Assert.False(changed);
        Assert.Equal(SubagentStatus.Completed, tracker.Find("sa-0-1")!.Status);
    }

    [Fact]
    public void Given_a_finished_child_whose_delegation_was_never_heard_When_a_start_names_one_Then_it_stays_finished()
    {
        // Given
        var tracker = new SubagentTracker(() => T0);
        tracker.Apply("subagent.complete", Ev(null, ",\"status\":\"completed\",\"summary\":\"done\""));

        // When
        var start = tracker.Apply("subagent.start", Ev("deleg_9"));

        // Then
        Assert.Null(start);
        Assert.Equal(SubagentStatus.Completed, tracker.Find("sa-0-1")!.Status);
    }

    [Fact]
    public void Given_a_revived_child_When_a_stale_list_still_shows_the_old_delegation_Then_the_run_keeps_its_own()
    {
        // Given
        var tracker = Finished(out _);
        tracker.Apply("subagent.start", Ev("deleg_2"));

        // When
        var changed = tracker.Reconcile(List("""[{"subagent_id":"sa-0-1","goal":"g","delegation_id":"deleg_1","status":"running"}]"""));

        // Then
        Assert.False(changed);
        Assert.Equal("deleg_2", tracker.Find("sa-0-1")!.DelegationId);
    }

    [Fact]
    public void Given_a_child_the_list_finished_When_the_list_names_the_same_run_running_Then_it_stays_finished()
    {
        // Given
        var tracker = new SubagentTracker(() => T0);
        tracker.Reconcile(List("""[{"subagent_id":"sa-0-1","goal":"g","delegation_id":"deleg_1","status":"running"}]"""));
        tracker.Reconcile(List("""[{"subagent_id":"sa-0-1","goal":"g","delegation_id":"deleg_1","status":"completed"}]"""));

        // When
        var late = tracker.Apply("subagent.start", Ev("deleg_1"));
        var changed = tracker.Reconcile(List("""[{"subagent_id":"sa-0-1","goal":"g","delegation_id":"deleg_1","status":"running"}]"""));

        // Then
        Assert.Null(late);
        Assert.False(changed);
        Assert.Equal(SubagentStatus.Completed, tracker.Find("sa-0-1")!.Status);
    }

    [Fact]
    public void Given_a_list_revival_that_carries_a_start_time_When_applied_Then_the_timer_uses_it()
    {
        // Given
        var tracker = Finished(out _);
        var at = T0.AddMinutes(-3).ToUnixTimeSeconds();

        // When
        tracker.Reconcile(List($$"""[{"subagent_id":"sa-0-1","goal":"g","delegation_id":"deleg_2","status":"running","started_at":{{at}}}]"""));

        // Then
        Assert.Equal(T0.AddMinutes(-3), tracker.Find("sa-0-1")!.StartedAt);
    }

    [Fact]
    public void Given_a_finished_child_with_counts_and_a_refused_steer_When_it_runs_again_Then_both_start_afresh()
    {
        // Given
        var tracker = new SubagentTracker(() => T0);
        tracker.Apply("subagent.start", Ev("deleg_1", ",\"tool_count\":3"));
        tracker.Reconcile(List("""[{"subagent_id":"sa-0-1","goal":"g","delegation_id":"deleg_1","status":"running","accepting_steer":false,"tool_count":3}]"""));
        tracker.Apply("subagent.complete", Ev("deleg_1", ",\"status\":\"completed\",\"tool_count\":3"));

        // When
        var row = tracker.Apply("subagent.spawn_requested", Ev(null))!;

        // Then
        Assert.Equal((0, true), (row.ToolCount, row.AcceptingSteer));
    }

    [Fact]
    public void Given_a_child_continued_twice_before_saying_anything_When_revived_again_Then_there_is_one_divider()
    {
        // Given
        var tracker = new SubagentTracker(() => T0);
        tracker.Apply("subagent.start", Ev("deleg_1"));
        tracker.Apply("subagent.tool", Ev("deleg_1", ",\"tool_name\":\"terminal\""));
        tracker.Apply("subagent.complete", Ev("deleg_1", ",\"status\":\"completed\""));
        tracker.Apply("subagent.start", Ev("deleg_2"));
        tracker.Apply("subagent.complete", Ev("deleg_2", ",\"status\":\"failed\""));

        // When
        var row = tracker.Apply("subagent.start", Ev("deleg_3"))!;

        // Then
        Assert.Equal(["Terminal", SubagentTracker.ContinuedLine], row.Lines);
    }

    [Fact]
    public void Given_a_child_that_ended_mid_thought_When_it_is_continued_and_thinks_Then_the_divider_is_not_overwritten()
    {
        // Given
        var tracker = new SubagentTracker(() => T0);
        tracker.Apply("subagent.start", Ev("deleg_1"));
        tracker.Apply("subagent.thinking", Ev("deleg_1", ",\"text\":\"first thought\""));
        tracker.Apply("subagent.complete", Ev("deleg_1", ",\"status\":\"completed\""));

        // When
        tracker.Apply("subagent.spawn_requested", Ev(null));
        var row = tracker.Apply("subagent.thinking", Ev("deleg_2", ",\"text\":\"second thought\""))!;

        // Then
        Assert.Equal(["first thought", SubagentTracker.ContinuedLine, "second thought"], row.Lines);
    }

    [Fact]
    public void Given_ten_children_spawned_in_one_call_When_their_events_arrive_Then_all_ten_are_rows_in_task_order()
    {
        // Given
        var tracker = new SubagentTracker(() => T0);

        // When
        for (var i = 0; i < 10; i++) tracker.Apply("subagent.spawn_requested", Ev(null, id: $"sa-{i}-x", index: i, count: 10), "tool-1");
        for (var i = 0; i < 10; i++) tracker.Apply("subagent.start", Ev("deleg_1", id: $"sa-{i}-x", index: i, count: 10), "tool-1");

        // Then
        Assert.Equal(10, tracker.All.Count);
        Assert.All(tracker.All, r => Assert.Equal(SubagentStatus.Running, r.Status));
        Assert.Equal(Enumerable.Range(0, 10), tracker.All.Select(r => r.TaskIndex));
        Assert.Equal(10, SubagentTracker.Tree(tracker.All).Count);
    }

    [Fact]
    public void Given_a_child_continued_When_the_activity_line_is_tracked_Then_it_counts_it_running_again_and_idle_after()
    {
        // Given
        var activity = new ActivityTracker();
        activity.Apply("message.start", P("""{"turn_id":"t"}"""));

        // When
        activity.Apply("subagent.start", Ev("deleg_1"));
        activity.Apply("subagent.complete", Ev("deleg_1", ",\"status\":\"completed\""));
        activity.Apply("subagent.start", Ev("deleg_2"));

        // Then
        Assert.Equal("Delegating", activity.Current!.Text);
    }
}
