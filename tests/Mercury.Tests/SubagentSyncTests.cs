using System.Text.Json.Nodes;
using Mercury.Core;
using Mercury.Core.Chat;

namespace Mercury.Tests;

public class SubagentReconcileTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    private static JsonArray List(string json) => (JsonArray)JsonNode.Parse(json)!;

    // A subagent.list row as the live gateway answered it (fields from gateway/session_ancillary.py _SUBAGENT_FIELDS).
    private const string Row = """{"subagent_id":"sa-0-1","parent_id":null,"depth":0,"goal":"Run sleep","delegation_id":"deleg_1","model":"opus","started_at":1797531740.5,"status":"running","tool_count":1,"last_tool":"terminal","accepting_steer":true,"child_session_id":"c1"}""";

    [Fact]
    public void Given_a_child_first_heard_of_in_the_list_When_reconciled_Then_it_is_added_running_with_its_real_start_and_call()
    {
        // Given
        var tracker = new SubagentTracker(() => T0);
        string? asked = null;

        // When
        var changed = tracker.Reconcile(List($"[{Row}]"), goal => { asked = goal; return "tool-7"; });

        // Then
        var row = Assert.Single(tracker.All);
        Assert.True(changed);
        Assert.Equal((SubagentStatus.Running, "c1", "opus", "tool-7", "Run sleep", "Terminal", true),
            (row.Status, row.ChildSessionId, row.Model, row.ToolId, asked, row.LastLine, row.AcceptingSteer));
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1797531740500), row.StartedAt);
    }

    [Theory]
    [InlineData("queued", SubagentStatus.Queued)]
    [InlineData("running", SubagentStatus.Running)]
    [InlineData("completed", SubagentStatus.Completed)]
    [InlineData("timeout", SubagentStatus.Failed)]
    public void Given_a_listed_status_When_reconciled_Then_it_maps_like_the_events_do(string status, SubagentStatus expected)
    {
        // Given / When
        var tracker = new SubagentTracker();
        tracker.Reconcile(List($"[{Row.Replace("\"running\"", $"\"{status}\"")}]"));

        // Then
        Assert.Equal(expected, tracker.All[0].Status);
    }

    [Fact]
    public void Given_a_child_past_its_last_checkpoint_When_reconciled_Then_it_takes_no_instructions_and_a_nested_one_is_not_bound_to_a_call()
    {
        // Given
        var tracker = new SubagentTracker();

        // When
        tracker.Reconcile(List($"[{Row.Replace("\"accepting_steer\":true", "\"accepting_steer\":false").Replace("\"depth\":0", "\"depth\":1")}]"), _ => "tool-7");

        // Then
        Assert.Equal((false, (string?)null), (tracker.All[0].AcceptingSteer, tracker.All[0].ToolId));
    }

    [Fact]
    public void Given_a_live_row_the_list_no_longer_names_When_reconciled_Then_it_ran_unwatched_and_leaves_the_live_set()
    {
        // Given
        var tracker = new SubagentTracker();
        tracker.Apply("subagent.start", (JsonObject)JsonNode.Parse("""{"goal":"gone","subagent_id":"sa-9"}""")!);
        tracker.Apply("subagent.complete", (JsonObject)JsonNode.Parse("""{"goal":"done","subagent_id":"sa-8","status":"completed"}""")!);

        // When
        var changed = tracker.Reconcile(List("[]"));

        // Then
        Assert.True(changed);
        Assert.Equal((SubagentStatus.Dispatched, SubagentStatus.Completed), (tracker.Find("sa-9")!.Status, tracker.Find("sa-8")!.Status));
    }

    [Fact]
    public void Given_a_row_lost_track_of_When_its_events_or_the_list_come_back_Then_it_is_live_again()
    {
        // Given
        var tracker = new SubagentTracker();
        tracker.Apply("subagent.start", (JsonObject)JsonNode.Parse("""{"goal":"g","subagent_id":"sa-0-1"}""")!);
        tracker.Reconcile(List("[]"));
        tracker.Apply("subagent.start", (JsonObject)JsonNode.Parse("""{"goal":"g2","subagent_id":"sa-2"}""")!);
        tracker.Reconcile(List($"[{Row}]"));

        // When
        var revived = tracker.Apply("subagent.thinking", (JsonObject)JsonNode.Parse("""{"goal":"g2","subagent_id":"sa-2","text":"back"}""")!);

        // Then
        Assert.Equal((SubagentStatus.Running, "back"), (revived!.Status, revived.LastLine));
        Assert.Equal(SubagentStatus.Running, tracker.Find("sa-0-1")!.Status);
    }

    [Fact]
    public void Given_a_finished_row_When_the_list_still_names_it_running_Then_its_completion_stands()
    {
        // Given
        var tracker = new SubagentTracker();
        tracker.Apply("subagent.complete", (JsonObject)JsonNode.Parse("""{"goal":"Run sleep","subagent_id":"sa-0-1","status":"completed","summary":"ok"}""")!);

        // When
        var changed = tracker.Reconcile(List($"[{Row}]"));

        // Then
        Assert.False(changed);
        Assert.Equal((SubagentStatus.Completed, "ok"), (tracker.All[0].Status, tracker.All[0].LastLine));
    }

    [Fact]
    public void Given_nothing_listed_and_nothing_live_When_reconciled_Then_nothing_changed()
    {
        // Given / When / Then
        Assert.False(new SubagentTracker().Reconcile(null));
        Assert.False(new SubagentTracker().Reconcile(List("""[{"goal":"no id"}]""")));
    }

    [Fact]
    public void Given_a_live_child_When_the_answer_holds_no_list_Then_it_stays_live()
    {
        // Given
        var tracker = new SubagentTracker();
        tracker.Apply("subagent.start", (JsonObject)JsonNode.Parse("""{"goal":"g","subagent_id":"sa-1"}""")!);

        // When
        var changed = tracker.Reconcile(null);

        // Then
        Assert.False(changed);
        Assert.Equal(SubagentStatus.Running, tracker.All[0].Status);
    }

    [Fact]
    public void Given_nested_children_When_ordered_Then_each_parent_is_followed_by_its_own_children()
    {
        // Given
        SubagentState S(string id, string? parent) => new() { Id = id, ParentId = parent };
        SubagentState[] rows = [S("c2", "b"), S("a", null), S("b", null), S("c1", "a"), S("g", "c1"), S("orphan", "gone")];

        // When
        var tree = SubagentTracker.Tree(rows);

        // Then
        Assert.Equal(["a:0", "c1:1", "g:2", "b:0", "c2:1", "orphan:0"], tree.Select(t => $"{t.Row.Id}:{t.Level}"));
    }

    [Fact]
    public void Given_a_call_When_its_goals_are_read_Then_tasks_or_the_single_goal_come_back_and_actions_have_none()
    {
        // Given
        ToolPart Call(string args, string name = DelegateCard.ToolName) => new() { ToolId = "t", Name = name, Args = args };

        // When / Then
        Assert.Equal(["a", "Task 2"], DelegateCard.GoalsOf(Call("""{"tasks":[{"goal":"a"},{}]}""")));
        Assert.Equal(["solo"], DelegateCard.GoalsOf(Call("""{"goal":"solo"}""")));
        Assert.Empty(DelegateCard.GoalsOf(Call("""{"action":"list"}""")));
        Assert.Empty(DelegateCard.GoalsOf(Call("""{"goal":"solo"}""", "terminal")));
    }
}

public class SubagentRefreshTests
{
    private const string Listed = """{"subagents":[{"subagent_id":"sa-0-1","depth":0,"goal":"Run sleep","status":"running","child_session_id":"c1","accepting_steer":true}],"delegations":[]}""";

    private static async Task<(FakeRpc Rpc, ChatSession Session)> OpenAsync(string? listed = Listed)
    {
        var rpc = new FakeRpc();
        rpc.Answers["session.resume"] = _ => FakeRpc.Snapshot();
        rpc.Answers["session.transcript"] = _ => new JsonObject
        {
            ["rows"] = new JsonArray
            {
                new JsonObject { ["role"] = "user", ["text"] = "go", ["row_id"] = 1 },
                new JsonObject { ["role"] = "tool", ["name"] = "delegate_task", ["tool_call_id"] = "d1", ["args"] = JsonNode.Parse("""{"tasks":[{"goal":"Run sleep"}]}"""), ["row_id"] = 2 },
            },
        };
        if (listed is not null) rpc.Answers["subagent.list"] = _ => JsonNode.Parse(listed);
        var session = new ChatSession(rpc, "default", "s1", true);
        await session.OpenAsync();
        return (rpc, session);
    }

    [Fact]
    public async Task Given_a_reopened_chat_with_a_child_still_working_When_it_opens_Then_the_list_brings_it_back_on_its_call()
    {
        // Given / When
        var (rpc, session) = await OpenAsync();
        for (var i = 0; i < 50 && session.Subagents.Count == 0; i++) await Task.Delay(20);

        // Then
        var child = Assert.Single(session.Subagents);
        Assert.Equal(("d1", SubagentStatus.Running, "c1"), (child.ToolId, child.Status, child.ChildSessionId));
        Assert.Equal("""{"session_id":"s1"}""", rpc.Last("subagent.list").ToJsonString());
        var call = session.Messages.SelectMany(m => m.Parts.OfType<ToolPart>()).Single();
        Assert.Equal("Run sleep:Running", string.Join(",", DelegateCard.Rows(call, session.Subagents)!.Select(r => $"{r.Goal}:{r.Status}")));
    }

    [Fact]
    public async Task Given_a_refresh_that_changes_something_When_it_lands_Then_the_calls_bubble_repaints_and_the_window_hears_of_it()
    {
        // Given
        var (rpc, session) = await OpenAsync("""{"subagents":[]}""");
        var bubble = session.Messages.Single(m => m.Role == ChatRole.Assistant);
        var changes = 0;
        session.Changed += s => { if (s) changes++; };
        var before = bubble.Version;
        rpc.Answers["subagent.list"] = _ => JsonNode.Parse(Listed);

        // When
        await session.RefreshSubagentsAsync();

        // Then
        Assert.True(bubble.Version > before);
        Assert.Equal(1, changes);
    }

    [Fact]
    public async Task Given_the_list_fails_or_changes_nothing_When_refreshed_Then_nobody_is_told()
    {
        // Given
        var (rpc, session) = await OpenAsync("""{"subagents":[]}""");
        var changes = 0;
        session.Changed += _ => changes++;

        // When
        await session.RefreshSubagentsAsync();
        rpc.Failures["subagent.list"] = new Mercury.Core.Gateway.GatewayRpcException("subagent.list", 4004, "not_found");
        await session.RefreshSubagentsAsync();

        // Then
        Assert.Equal(0, changes);
        Assert.Empty(session.Subagents);
    }

    [Fact]
    public async Task Given_a_child_When_its_tail_is_read_Then_the_parent_session_names_it_and_the_answer_comes_back()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        rpc.Answers["subagent.tail"] = _ => JsonNode.Parse("""{"subagent_id":"sa-0-1","available":true,"text":"-> terminal","truncated":true}""");

        // When
        var tail = await session.SubagentTailAsync("sa-0-1");

        // Then
        Assert.Equal(new SubagentTail(true, "-> terminal", true), tail);
        Assert.Equal("""{"session_id":"s1","subagent_id":"sa-0-1"}""", rpc.Last("subagent.tail").ToJsonString());
    }

    [Fact]
    public async Task Given_the_tail_is_refused_When_read_Then_there_is_none()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        rpc.Failures["subagent.tail"] = new Mercury.Core.Gateway.GatewayRpcException("subagent.tail", 4004, "not_found");

        // When / Then
        Assert.Null(await session.SubagentTailAsync("sa-0-1"));
    }

    [Fact]
    public async Task Given_a_new_chat_not_yet_sent_When_asked_for_children_Then_nothing_is_asked_of_the_gateway()
    {
        // Given
        var rpc = new FakeRpc();
        var session = new ChatSession(rpc, "default", null, true);

        // When
        await session.RefreshSubagentsAsync();
        var tail = await session.SubagentTailAsync("sa-0-1");

        // Then
        Assert.Null(tail);
        Assert.Empty(rpc.Calls);
    }

    [Fact]
    public async Task Given_an_empty_tail_answer_When_read_Then_it_is_unavailable_and_empty()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        rpc.Answers["subagent.tail"] = _ => new JsonObject();

        // When / Then
        Assert.Equal(new SubagentTail(false, "", false), await session.SubagentTailAsync("sa-0-1"));
    }
}

public class SubagentReplayTests
{
    private static string F(long seq, string type, string payload) =>
        $$"""{"type":"{{type}}","session_id":"s1","seq":{{seq}},"execution_generation":7,"payload":{{payload}}}""";

    [Fact]
    public async Task Given_a_chat_reopened_mid_delegation_When_the_ring_replays_Then_the_child_is_rebuilt_on_its_call()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["session.resume"] = _ => FakeRpc.Snapshot(lastSeq: 1000, generation: 7, running: true);
        rpc.Answers["session.transcript"] = _ => FakeRpc.Page(null, "delegate this");
        var frames = new[]
        {
            F(950, "message.start", """{"turn_id":"t"}"""),
            F(951, "tool.start", """{"tool_id":"d1","name":"delegate_task","args":{"goal":"Run sleep"}}"""),
            F(952, "subagent.start", """{"goal":"Run sleep","subagent_id":"sa-0-1","task_index":0}"""),
            F(953, "subagent.tool", """{"goal":"Run sleep","subagent_id":"sa-0-1","tool_name":"terminal","tool_preview":"sleep 12"}"""),
        };
        rpc.Answers["session.events.since"] = _ => new JsonObject
        {
            ["events"] = new JsonArray([.. frames.Select(f => JsonNode.Parse(f))]), ["truncated"] = false, ["snapshot_required"] = false,
        };
        var session = new ChatSession(rpc, "default", "s1", true);

        // When
        await session.OpenAsync();

        // Then
        var child = Assert.Single(session.Subagents);
        Assert.Equal(("d1", SubagentStatus.Running, "Terminal(\"sleep 12\")"), (child.ToolId, child.Status, child.LastLine));
    }
}
