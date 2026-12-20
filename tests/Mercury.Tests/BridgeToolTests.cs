using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

/// <summary>Hermes's bridge tools (<c>tool_call</c>, <c>tool_search</c>, <c>tool_describe</c>) read as the tools they run.
/// Payloads follow Hermes: <c>tui_gateway/tool_progress.py</c> (labels), <c>tools/deferral.py</c> (search/describe/call),
/// <c>tools/connectors/dispatch.py</c> (batch results) and <c>terminal_backends/process_registry.py</c> (process results).</summary>
public class BridgeToolTests
{
    private const string WaitArgs = """{"calls":[{"name":"process_manage","arguments":{"action":"wait","session_id":"proc_a38aa0808bba","timeout":400}}]}""";

    private const string WaitLabels = """[{"kind":"tool","app":"Process Manage","action":"","emoji":"⚡","text":"Process Manage","name":"process_manage","preview":"wait proc_a38aa0808bb 400s"}]""";

    private static ToolPart Bridge(string name, string args, string? result = null, ToolStatus status = ToolStatus.Done, string? labels = null, double? seconds = null)
    {
        var messages = new List<ChatMessage>();
        var reducer = new TurnReducer(messages);
        var start = new JsonObject { ["tool_id"] = "t", ["name"] = name, ["context"] = "Process Manage", ["args"] = JsonNode.Parse(args) };
        if (labels is not null) start["labels"] = JsonNode.Parse(labels);
        reducer.Apply(new GatewayEvent("tool.start", "s1", start));
        if (status != ToolStatus.Running)
        {
            var complete = new JsonObject { ["tool_id"] = "t", ["name"] = name, ["is_error"] = status == ToolStatus.Failed };
            if (result is not null) complete["result_text"] = result;
            if (seconds is not null) complete["duration_s"] = seconds;
            reducer.Apply(new GatewayEvent("tool.complete", "s1", complete));
        }
        return (ToolPart)messages[0].Parts[0];
    }

    private static ToolPart Direct(string name, object args, string? result = null, ToolStatus status = ToolStatus.Done) => new()
    {
        ToolId = "d", Name = name, Status = status, Result = result, Args = System.Text.Json.JsonSerializer.Serialize(args),
    };

    private static string Wait(string status, string extra = "") => "{\"status\":\"" + status + "\",\"command\":\"make test\"" + extra + "}";

    // ---- labels

    [Fact]
    public void Given_a_tool_start_with_labels_When_reduced_Then_the_step_keeps_them_and_its_context()
    {
        // Given / When
        var tool = Bridge("tool_call", WaitArgs, status: ToolStatus.Running, labels: WaitLabels);

        // Then
        var label = Assert.Single(tool.Labels);
        Assert.Equal(("tool", "Process Manage", "Process Manage", "wait proc_a38aa0808bb 400s", "process_manage"), (label.Kind, label.App, label.Text, label.Preview, label.Name));
        Assert.Equal("Process Manage", tool.Context);
    }

    [Fact]
    public void Given_labels_only_on_the_completion_When_reduced_Then_the_step_gets_them()
    {
        // Given
        var messages = new List<ChatMessage>();
        var reducer = new TurnReducer(messages);
        reducer.Apply(new GatewayEvent("tool.start", "s1", JsonNode.Parse("""{"tool_id":"t","name":"tool_call","args":{}}""")));

        // When
        reducer.Apply(new GatewayEvent("tool.complete", "s1", JsonNode.Parse($$"""{"tool_id":"t","name":"tool_call","labels":{{WaitLabels}}}""")));

        // Then
        Assert.Equal("Process Manage", Assert.Single(((ToolPart)messages[0].Parts[0]).Labels).Text);
    }

    [Fact]
    public void Given_a_stored_tool_row_with_labels_When_building_the_transcript_Then_the_step_carries_them()
    {
        // Given
        var row = JsonNode.Parse($$"""
            [{"role":"user","text":"wait"},{"role":"tool","name":"tool_call","context":"Process Manage","tool_call_id":"call_1",
              "args":{{WaitArgs}},"labels":{{WaitLabels}}}]
            """)!.AsArray();

        // When
        var messages = TranscriptBuilder.Build(row);

        // Then
        var tool = Assert.IsType<ToolPart>(messages[1].Parts[0]);
        Assert.Equal("wait proc_a38aa0808bb 400s", Assert.Single(tool.Labels).Preview);
    }

    // ---- process_manage wording

    [Fact]
    public void Given_a_finished_bridged_wait_When_viewed_Then_it_reads_as_a_wait_with_the_short_id_and_the_outcome()
    {
        // Given
        var tool = Bridge("tool_call", WaitArgs, Wait("exited", ""","exit_code":0,"output":"all green\n" """), labels: WaitLabels, seconds: 400);

        // When
        var view = ToolViews.For(tool);

        // Then
        Assert.Equal(("Waited for a background process", "proc_a38…", "finished, exit 0"), (view.Title, view.Target, view.Meta));
        Assert.Equal("all green", view.Output);
        Assert.Equal("make test", view.Command);
        Assert.Contains(new ToolField("Waited", "6 min 40 s"), view.Fields);
    }

    [Fact]
    public void Given_a_running_bridged_wait_When_viewed_Then_it_says_it_is_waiting_up_to_the_requested_time()
    {
        // Given
        var tool = Bridge("tool_call", WaitArgs, status: ToolStatus.Running, labels: WaitLabels);

        // When
        var view = ToolViews.For(tool);

        // Then
        Assert.Equal(("Waiting for a background process", "proc_a38…", "running"), (view.Title, view.Target, view.Meta));
        Assert.Contains(new ToolField("Waiting up to", "6 min 40 s"), view.Fields);
    }

    [Fact]
    public void Given_a_wait_whose_window_elapsed_When_viewed_Then_the_outcome_is_timed_out_and_it_is_not_an_error()
    {
        // Given
        var tool = Bridge("tool_call", WaitArgs, Wait("timeout", ""","process_running":true,"output":"","timeout_note":"Wait window of 400s elapsed — the process is still running. This is not an error." """), labels: WaitLabels);

        // When
        var view = ToolViews.For(tool);

        // Then
        Assert.Equal("timed out", view.Meta);
        Assert.Null(view.Error);
        Assert.DoesNotContain(view.Fields, f => f.Label == "Note");
    }

    [Fact]
    public void Given_a_wait_clamped_by_the_configured_limit_When_viewed_Then_a_note_says_the_wait_was_capped()
    {
        // Given
        var note = "Requested wait of 400s was clamped to configured limit of 180s. Wait window of 180s elapsed — the process is still running. This is not an error.";
        var tool = Bridge("tool_call", WaitArgs, Wait("timeout", $$""","process_running":true,"output":"","timeout_note":"{{note}}" """), labels: WaitLabels);

        // When
        var view = ToolViews.For(tool);

        // Then
        Assert.Contains(new ToolField("Note", "wait capped at 180 s"), view.Fields);
    }

    [Fact]
    public void Given_a_wait_released_by_a_new_message_When_viewed_Then_the_outcome_is_still_running()
    {
        // Given
        var tool = Bridge("tool_call", WaitArgs, Wait("interrupted", ""","process_running":true,"output":"","note":"User sent a new message -- wait released" """), labels: WaitLabels);

        // When / Then
        Assert.Equal("still running", ToolViews.For(tool).Meta);
    }

    [Fact]
    public void Given_a_poll_of_a_running_process_When_viewed_Then_it_is_a_check_with_the_output_so_far()
    {
        // Given
        var args = """{"calls":[{"name":"process_manage","arguments":{"action":"poll","session_id":"proc_a38aa0808bba"}}]}""";
        var result = """{"session_id":"proc_a38aa0808bba","command":"make test","status":"running","pid":4242,"uptime_seconds":12,"output_preview":"compiling…"}""";

        // When
        var view = ToolViews.For(Bridge("tool_call", args, result));

        // Then
        Assert.Equal(("Checked a background process", "proc_a38…", "still running", "compiling…"), (view.Title, view.Target, view.Meta, view.Output));
    }

    [Fact]
    public void Given_a_log_read_When_viewed_Then_it_is_a_check_with_the_logged_output()
    {
        // Given
        var args = """{"calls":[{"name":"process_manage","arguments":{"action":"log","session_id":"proc_a38aa0808bba","limit":50}}]}""";
        var result = """{"session_id":"proc_a38aa0808bba","command":"make test","status":"exited","output":"line 1\nline 2","total_lines":2,"showing":"2 lines","exit_code":1}""";

        // When
        var view = ToolViews.For(Bridge("tool_call", args, result));

        // Then
        Assert.Equal(("Checked a background process", "line 1\nline 2", "finished, exit 1"), (view.Title, view.Output, view.Meta));
    }

    [Theory]
    [InlineData("kill", """{"status":"killed","session_id":"proc_a38aa0808bba"}""", "Stopped a background process", "stopped")]
    [InlineData("kill", """{"status":"already_exited","command":"make","exit_code":0,"output":""}""", "Stopped a background process", "already finished")]
    [InlineData("write", """{"status":"ok","bytes_written":4}""", "Sent input to a background process", null)]
    [InlineData("submit", """{"status":"ok","bytes_written":5}""", "Sent input to a background process", null)]
    public void Given_a_direct_process_action_When_viewed_Then_it_uses_the_plain_wording(string action, string result, string title, string? meta)
    {
        // Given
        var tool = Direct("process_manage", new { action, session_id = "proc_a38aa0808bba", data = "yes" }, result);

        // When
        var view = ToolViews.For(tool);

        // Then
        Assert.Equal((title, meta), (view.Title, view.Meta));
    }

    [Fact]
    public void Given_a_process_list_When_viewed_Then_each_process_is_a_line()
    {
        // Given
        var result = """{"processes":[{"session_id":"proc_a38aa0808bba","command":"make test","status":"running","uptime_seconds":9},{"session_id":"proc_77aa11bb22cc","command":"sleep 5","status":"exited","exit_code":0}]}""";
        var tool = Direct("process_manage", new { action = "list" }, result);

        // When
        var view = ToolViews.For(tool);

        // Then
        Assert.Equal(("Listed background processes", null), (view.Title, view.Target));
        Assert.Equal("proc_a38… · running · make test\nproc_77a… · exited · sleep 5", view.Output);
    }

    [Fact]
    public void Given_a_wait_on_an_unknown_process_When_viewed_Then_the_error_shows_and_the_outcome_says_not_found()
    {
        // Given
        var result = """{"status":"not_found","error":"No process with ID proc_a38aa0808bba"}""";

        // When
        var view = ToolViews.For(Bridge("tool_call", WaitArgs, result, ToolStatus.Failed, WaitLabels));

        // Then
        Assert.Equal(("not found", "No process with ID proc_a38aa0808bba"), (view.Meta, view.Error));
    }

    [Fact]
    public void Given_the_same_wait_direct_and_bridged_When_viewed_Then_both_read_the_same()
    {
        // Given
        var result = Wait("exited", ""","exit_code":0,"output":"ok" """);
        var direct = Direct("process_manage", new { action = "wait", session_id = "proc_a38aa0808bba", timeout = 400 }, result);
        var bridged = Bridge("tool_call", WaitArgs, result, labels: WaitLabels);

        // When
        var (a, b) = (ToolViews.For(direct), ToolViews.For(bridged));

        // Then
        Assert.Equal((a.Title, a.Target, a.Meta, a.Output), (b.Title, b.Target, b.Meta, b.Output));
    }

    // ---- other inner tools

    [Fact]
    public void Given_a_bridged_read_file_When_viewed_Then_it_looks_exactly_like_a_direct_one()
    {
        // Given
        var result = """{"content":"1|hello","total_lines":1}""";
        var args = """{"calls":[{"name":"read_file","arguments":{"path":"/w/a.cs","offset":3,"limit":5}}]}""";
        var direct = Direct("read_file", new { path = "/w/a.cs", offset = 3, limit = 5 }, result);

        // When
        var (a, b) = (ToolViews.For(direct), ToolViews.For(Bridge("tool_call", args, result)));

        // Then
        Assert.Equal(("Read", "a.cs", "1|hello"), (b.Title, b.Target, b.Output));
        Assert.Equal((a.Title, a.Target, a.Output), (b.Title, b.Target, b.Output));
        Assert.Equal(a.Fields, b.Fields);
        Assert.Equal(a.Files, b.Files);
    }

    [Fact]
    public void Given_a_bridged_tool_with_no_curated_view_When_viewed_Then_the_label_names_the_step_and_its_preview_is_the_target()
    {
        // Given
        var labels = """[{"kind":"mcp","app":"Calendar","action":"list events","emoji":"🔌","text":"Calendar · list events","name":"mcp__calendar__list_events","preview":"today"}]""";
        var args = """{"calls":[{"name":"mcp__calendar__list_events","arguments":{"day":"today"}}]}""";

        // When
        var view = ToolViews.For(Bridge("tool_call", args, """{"text":"2 events"}""", labels: labels));

        // Then
        Assert.Equal(("Calendar · list events", "today", "2 events"), (view.Title, view.Target, view.Output));
    }

    [Fact]
    public void Given_a_bridge_call_Hermes_refused_When_viewed_Then_the_bridge_error_stays()
    {
        // Given
        var args = """{"calls":[{"name":"vision_analyze","arguments":{}}]}""";
        var result = """{"error":"tool_call to 'vision_analyze' is missing required argument(s): image_url. The tool was NOT invoked."}""";

        // When
        var view = ToolViews.For(Bridge("tool_call", args, result, ToolStatus.Failed));

        // Then
        Assert.Contains("missing required argument(s): image_url", view.Error);
    }

    // ---- several inner calls (connector batches)

    private const string BatchArgs = """{"calls":[{"name":"connectors__github__create_issue","arguments":{"title":"A"}},{"name":"connectors__github__list_issues","arguments":{"state":"open"}}]}""";

    private const string BatchLabels = """[{"kind":"connector","app":"GitHub","action":"create issue","emoji":"🔗","text":"GitHub · create issue","name":"connectors__github__create_issue","preview":"A"},{"kind":"connector","app":"GitHub","action":"list issues","emoji":"🔗","text":"GitHub · list issues","name":"connectors__github__list_issues","preview":"open"}]""";

    private const string BatchResult = """{"results":[{"index":0,"name":"connectors__github__create_issue","response":{"number":12,"url":"https://example.test/issues/12"}},{"index":1,"name":"connectors__github__list_issues","error":{"code":"NOT_FOUND","message":"repo missing"}}],"success_count":1,"error_count":1,"total_count":2}""";

    [Fact]
    public void Given_a_two_call_batch_When_viewed_Then_one_step_titled_with_the_first_call_and_a_count_holds_a_row_per_call()
    {
        // Given
        var tool = Bridge("tool_call", BatchArgs, BatchResult, labels: BatchLabels);

        // When
        var view = ToolViews.For(tool);

        // Then
        Assert.Equal("GitHub · create issue +1", view.Title);
        Assert.Equal(["GitHub · create issue", "GitHub · list issues"], view.Steps.Select(s => s.Title));
        Assert.Equal(["A", "open"], view.Steps.Select(s => s.Target));
    }

    [Fact]
    public void Given_a_batch_with_one_failed_call_When_viewed_Then_each_row_keeps_its_own_output_and_error()
    {
        // Given
        var tool = Bridge("tool_call", BatchArgs, BatchResult, labels: BatchLabels);

        // When
        var view = ToolViews.For(tool);

        // Then
        Assert.Contains("\"number\": 12", view.Steps[0].Output);
        Assert.Null(view.Steps[0].Error);
        Assert.Equal("repo missing", view.Steps[1].Error);
        Assert.Null(view.Steps[1].Output);
        Assert.Equal("1 failed", view.Meta);
    }

    [Fact]
    public void Given_a_call_whose_label_preview_is_one_of_its_arguments_When_viewed_Then_that_value_shows_once()
    {
        // Given
        var tool = Bridge("tool_call", BatchArgs, BatchResult, labels: BatchLabels);

        // When
        var view = ToolViews.For(tool);

        // Then: "A" and "open" are the previews, so neither repeats as a field
        Assert.All(view.Steps, s => Assert.Empty(s.Fields));
    }

    [Fact]
    public void Given_a_batch_the_bridge_refused_as_a_whole_When_viewed_Then_the_step_shows_that_error_once()
    {
        // Given
        var tool = Bridge("tool_call", BatchArgs, """{"error":"too many calls: 9 > max 8. Retry with fewer calls per batch."}""", ToolStatus.Failed, BatchLabels);

        // When
        var view = ToolViews.For(tool);

        // Then
        Assert.Equal("too many calls: 9 > max 8. Retry with fewer calls per batch.", view.Error);
        Assert.All(view.Steps, s => Assert.Null(s.Error));
    }

    // ---- tool_search / tool_describe

    [Fact]
    public void Given_a_tool_search_When_viewed_Then_it_names_the_queries_and_lists_the_matched_tools()
    {
        // Given
        var args = """{"queries":["background process","calendar"]}""";
        var result = """{"queries":["background process","calendar"],"total_available":14,"results":[{"query":"background process","matches":["process_manage","terminal"]},{"query":"calendar","matches":[]}],"tools":{}}""";

        // When
        var view = ToolViews.For(Bridge("tool_search", args, result));

        // Then
        Assert.Equal(("Searched tools", "“background process”, “calendar”"), (view.Title, view.Target));
        Assert.Equal("“background process”: process_manage, terminal\n“calendar”: no matches", view.Output);
    }

    [Fact]
    public void Given_a_one_query_tool_search_When_viewed_Then_the_output_is_just_the_tools()
    {
        // Given
        var result = """{"queries":["calendar"],"total_available":14,"results":[{"query":"calendar","matches":["mcp__cal__list"]}],"tools":{}}""";

        // When
        var view = ToolViews.For(Bridge("tool_search", """{"queries":["calendar"]}""", result));

        // Then
        Assert.Equal("mcp__cal__list", view.Output);
    }

    [Fact]
    public void Given_a_tool_describe_When_viewed_Then_it_names_the_tools_and_reports_only_the_problems()
    {
        // Given
        var args = """{"names":["process_manage","nope"]}""";
        var result = """{"tools":{"process_manage":{"description":"Poll, wait","parameters":{}}},"not_found":["nope"],"hint":"Names in not_found are not currently available."}""";

        // When
        var view = ToolViews.For(Bridge("tool_describe", args, result));

        // Then
        Assert.Equal(("Loaded tool details", "process_manage, nope", "Not found: nope"), (view.Title, view.Target, view.Output));
    }

    [Fact]
    public void Given_a_running_tool_search_When_viewed_Then_the_title_is_in_the_present_tense()
    {
        // Given / When
        var view = ToolViews.For(Bridge("tool_search", """{"queries":["x"]}""", status: ToolStatus.Running));

        // Then
        Assert.Equal("Searching tools", view.Title);
    }

    // ---- activity strip

    private static string Pending(string payload) => ActivityWording.ToolPending((JsonObject)JsonNode.Parse(payload)!);

    [Fact]
    public void Given_a_bridged_wait_starting_When_worded_Then_the_strip_names_the_wait()
    {
        Assert.Equal("Waiting for a background process", Pending($$"""{"name":"tool_call","args":{{WaitArgs}},"labels":{{WaitLabels}}}"""));
    }

    [Fact]
    public void Given_a_bridged_read_file_starting_When_worded_Then_the_strip_says_what_a_direct_one_says()
    {
        Assert.Equal("Reading file", Pending("""{"name":"tool_call","args":{"calls":[{"name":"read_file","arguments":{"path":"/w/a"}}]},"labels":[{"kind":"tool","app":"Read File","action":"","emoji":"📖","text":"Read File","name":"read_file","preview":"/w/a"}]}"""));
    }

    [Fact]
    public void Given_a_bridged_tool_with_only_a_label_When_worded_Then_the_strip_uses_the_label_text()
    {
        Assert.Equal("Calendar · list events", Pending("""{"name":"tool_call","args":{"calls":[{"name":"mcp__calendar__list_events","arguments":{}}]},"labels":[{"kind":"mcp","app":"Calendar","action":"list events","emoji":"","text":"Calendar · list events","name":"mcp__calendar__list_events","preview":""}]}"""));
    }

    [Fact]
    public void Given_a_bridge_call_with_no_args_yet_When_worded_Then_the_strip_keeps_the_label_it_had()
    {
        Assert.Equal("Waiting for a background process", ActivityWording.ToolPending((JsonObject)JsonNode.Parse("""{"name":"tool_call"}""")!, "Waiting for a background process"));
    }

    [Fact]
    public void Given_tool_search_and_describe_starting_When_worded_Then_the_strip_names_them()
    {
        Assert.Equal(("Searching tools", "Loading tool details"), (Pending("""{"name":"tool_search","args":{"queries":["x"]}}"""), Pending("""{"name":"tool_describe","args":{"names":["x"]}}""")));
    }

    [Fact]
    public void Given_a_direct_process_kill_starting_When_worded_Then_the_strip_says_stopping()
    {
        Assert.Equal("Stopping a background process", Pending("""{"name":"process_manage","args":{"action":"kill","session_id":"proc_a38aa0808bba"}}"""));
    }

    [Fact]
    public void Given_a_bridged_wait_starting_When_the_tracker_applies_it_Then_the_strip_shows_the_wait_not_tool_call()
    {
        // Given
        var tracker = new ActivityTracker();
        tracker.Apply("message.start", (JsonObject)JsonNode.Parse("""{"turn_id":"t"}""")!);

        // When
        tracker.Apply("tool.start", (JsonObject)JsonNode.Parse($$"""{"tool_id":"t","name":"tool_call","context":"Process Manage","args":{{WaitArgs}}}""")!);

        // Then
        Assert.Equal("Waiting for a background process", tracker.Current!.Text);
    }

    [Fact]
    public void Given_progress_for_a_bridge_call_without_args_When_the_tracker_applies_it_Then_the_label_stays()
    {
        // Given
        var tracker = new ActivityTracker();
        tracker.Apply("tool.start", (JsonObject)JsonNode.Parse($$"""{"tool_id":"t","name":"tool_call","args":{{WaitArgs}}}""")!);

        // When
        tracker.Apply("tool.progress", (JsonObject)JsonNode.Parse("""{"name":"tool_call","message":"waiting"}""")!);

        // Then
        Assert.Equal("Waiting for a background process", tracker.Current!.Text);
    }

    // ---- run summary and changed files

    [Fact]
    public void Given_bridged_edits_and_reads_When_summarized_Then_they_count_like_direct_ones()
    {
        // Given
        var tools = new[]
        {
            Bridge("tool_call", """{"calls":[{"name":"patch","arguments":{"path":"/w/b.cs"}}]}""", """{"diff":"@@ -1 +1 @@\n-a\n+b\n"}"""),
            Bridge("tool_call", """{"calls":[{"name":"read_file","arguments":{"path":"/w/c.cs"}}]}""", """{"content":"x"}"""),
        };

        // When
        var line = RunSummary.Of(tools, live: false);

        // Then
        Assert.Equal("Edited b.cs, explored c.cs", line);
    }

    [Fact]
    public void Given_a_running_bridged_command_When_summarized_live_Then_the_run_says_running_it()
    {
        // Given
        var tools = new[] { Bridge("tool_call", """{"calls":[{"name":"terminal","arguments":{"command":"make test"}}]}""", status: ToolStatus.Running) };

        // When
        var line = RunSummary.Of(tools, live: true);

        // Then
        Assert.Equal("Running make test", line);
    }

    [Fact]
    public void Given_a_batch_with_a_failed_call_When_summarized_Then_the_failure_is_counted_once()
    {
        // Given
        var tools = new[] { Bridge("tool_call", BatchArgs, BatchResult, labels: BatchLabels) };

        // When
        var line = RunSummary.Of(tools, live: false);

        // Then
        Assert.Equal("Used 2 tools, 1 tool call failed", line);
    }

    [Fact]
    public void Given_a_bridged_write_file_and_patch_When_listing_changed_files_Then_both_are_listed_with_their_stats()
    {
        // Given
        var tools = new[]
        {
            Bridge("tool_call", """{"calls":[{"name":"write_file","arguments":{"path":"/w/a.md","content":"x\ny\n"}}]}""", """{"bytes_written":4}"""),
            Bridge("tool_call", """{"calls":[{"name":"patch","arguments":{"path":"/w/b.cs"}}]}""", """{"diff":"@@ -1,2 +1,2 @@\n-a\n+b\n c\n"}"""),
        };

        // When
        var files = ToolViews.ChangedFiles(tools);

        // Then
        Assert.Equal(["/w/a.md +2 −0", "/w/b.cs +1 −1"], files.Select(f => $"{f.Path} +{f.Added} −{f.Removed}"));
    }

    [Fact]
    public void Given_a_failed_bridged_edit_When_listing_changed_files_Then_it_is_left_out()
    {
        // Given
        var tools = new[] { Bridge("tool_call", """{"calls":[{"name":"patch","arguments":{"path":"/w/z.cs"}}]}""", """{"error":"no match"}""", ToolStatus.Failed) };

        // When / Then
        Assert.Empty(ToolViews.ChangedFiles(tools));
    }

    [Fact]
    public void Given_a_bridged_edit_with_old_and_new_text_When_viewed_Then_it_reads_as_a_direct_edit_with_its_change()
    {
        // Given
        var tool = Bridge("tool_call", """{"calls":[{"name":"patch","arguments":{"path":"/w/b.cs","old_string":"a","new_string":"b"}}]}""", """{"success":true}""");

        // When
        var view = ToolViews.For(tool);

        // Then
        Assert.Equal(("Edited", "b.cs", "+1 −1"), (view.Title, view.Target, view.Meta));
    }

    // ---- reading the call and its edges

    [Fact]
    public void Given_the_legacy_single_call_shape_When_viewed_Then_it_is_read_like_a_batch_of_one()
    {
        // Given
        var args = """{"name":"read_file","arguments":{"path":"/w/a.cs"}}""";

        // When
        var view = ToolViews.For(Bridge("tool_call", args, """{"content":"1|hi"}"""));

        // Then
        Assert.Equal(("Read", "a.cs", "1|hi"), (view.Title, view.Target, view.Output));
    }

    [Fact]
    public void Given_arguments_sent_as_a_json_string_When_viewed_Then_they_are_parsed()
    {
        // Given
        var args = """{"calls":[{"name":"read_file","arguments":"{\"path\":\"/w/a.cs\"}"}]}""";

        // When
        var view = ToolViews.For(Bridge("tool_call", args, """{"content":"1|hi"}"""));

        // Then
        Assert.Equal("a.cs", view.Target);
    }

    [Fact]
    public void Given_calls_sent_as_one_object_When_viewed_Then_it_is_a_batch_of_one()
    {
        // Given
        var args = """{"calls":{"name":"read_file","arguments":{"path":"/w/a.cs"}}}""";

        // When / Then
        Assert.Equal("Read", ToolViews.For(Bridge("tool_call", args, """{"content":"x"}""")).Title);
    }

    [Fact]
    public void Given_a_bridge_call_with_unreadable_arguments_When_viewed_Then_it_falls_back_to_the_plain_step()
    {
        // Given
        var args = """{"calls":[{"arguments":{"path":"/w/a.cs"}}]}""";

        // When
        var view = ToolViews.For(Bridge("tool_call", args, status: ToolStatus.Running));

        // Then
        Assert.Equal("Tool call…", view.Title);
    }

    [Fact]
    public void Given_a_batch_result_missing_a_calls_entry_When_viewed_Then_that_row_says_no_result_was_produced()
    {
        // Given
        var result = """{"results":[{"index":0,"name":"connectors__github__create_issue","response":{"number":12}}]}""";

        // When
        var view = ToolViews.For(Bridge("tool_call", BatchArgs, result, labels: BatchLabels));

        // Then
        Assert.Equal("No result was produced for this call.", view.Steps[1].Error);
    }

    [Fact]
    public void Given_a_batch_still_running_When_viewed_Then_every_row_is_running()
    {
        // Given / When
        var view = ToolViews.For(Bridge("tool_call", BatchArgs, status: ToolStatus.Running, labels: BatchLabels));

        // Then
        Assert.Equal("running", view.Meta);
        Assert.All(view.Steps, s => Assert.Equal("running", s.Meta));
    }

    [Fact]
    public void Given_an_inline_diff_on_the_completion_When_a_bridged_edit_is_viewed_Then_the_diff_shows_that_change()
    {
        // Given
        var messages = new List<ChatMessage>();
        var reducer = new TurnReducer(messages);
        var args = """{"calls":[{"name":"patch","arguments":{"path":"/w/b.cs"}}]}""";
        reducer.Apply(new GatewayEvent("tool.start", "s1", JsonNode.Parse($$"""{"tool_id":"t","name":"tool_call","args":{{args}}}""")));
        reducer.Apply(new GatewayEvent("tool.complete", "s1", new JsonObject
        {
            ["tool_id"] = "t", ["name"] = "tool_call", ["result_text"] = """{"success":true}""", ["inline_diff"] = "@@ -1 +1 @@\n-old\n+new\n+newer\n",
        }));

        // When
        var view = ToolViews.For((ToolPart)messages[0].Parts[0]);

        // Then
        Assert.Equal("+2 −1", view.Meta);
    }

    [Theory]
    [InlineData(45, "45 s")]
    [InlineData(120, "2 min")]
    [InlineData(400, "6 min 40 s")]
    [InlineData(3725, "1 h 2 min 5 s")]
    [InlineData(3600, "1 h")]
    public void Given_a_finished_wait_When_viewed_Then_the_waited_time_reads_in_hours_minutes_and_seconds(int seconds, string shown)
    {
        // Given
        var tool = Bridge("tool_call", WaitArgs, Wait("exited", ""","exit_code":0 """), labels: WaitLabels, seconds: seconds);

        // When / Then
        Assert.Contains(new ToolField("Waited", shown), ToolViews.For(tool).Fields);
    }

    [Fact]
    public void Given_an_exit_with_no_code_When_viewed_Then_the_outcome_is_just_finished()
    {
        Assert.Equal("finished", ToolViews.For(Bridge("tool_call", WaitArgs, Wait("exited"), labels: WaitLabels)).Meta);
    }

    [Fact]
    public void Given_a_wait_interrupted_with_the_process_gone_When_viewed_Then_the_outcome_is_interrupted()
    {
        Assert.Equal("interrupted", ToolViews.For(Bridge("tool_call", WaitArgs, Wait("interrupted"), labels: WaitLabels)).Meta);
    }

    [Theory]
    [InlineData("wait", "Waiting for a background process", "Waited for a background process")]
    [InlineData("poll", "Checking a background process", "Checked a background process")]
    [InlineData("log", "Checking a background process", "Checked a background process")]
    [InlineData("kill", "Stopping a background process", "Stopped a background process")]
    [InlineData("write", "Sending input to a background process", "Sent input to a background process")]
    [InlineData("submit", "Sending input to a background process", "Sent input to a background process")]
    [InlineData("close", "Closing a background process's input", "Closed a background process's input")]
    [InlineData("handoff", "Handing off a background process", "Handed off a background process")]
    [InlineData("list", "Listing background processes", "Listed background processes")]
    [InlineData("other", "Managing a background process", "Managed a background process")]
    public void Given_a_process_action_When_worded_Then_both_tenses_read_plainly(string action, string doing, string done)
    {
        Assert.Equal((doing, done), ProcessWording.Titles(action));
    }

    [Theory]
    [InlineData("proc_a38aa0808bba", "proc_a38…")]
    [InlineData("4dae56ca", "4dae56ca")]
    [InlineData("proc_4dae5", "proc_4da…")]
    [InlineData(" ", null)]
    [InlineData(null, null)]
    public void Given_a_process_id_When_shortened_Then_long_ids_are_cut_and_short_ones_kept(string? id, string? shortened)
    {
        Assert.Equal(shortened, ProcessWording.ShortId(id));
    }

    [Fact]
    public void Given_a_batch_of_two_starting_When_worded_Then_the_strip_names_the_first_and_counts_the_rest()
    {
        Assert.Equal("GitHub · create issue +1", Pending($$"""{"name":"tool_call","args":{{BatchArgs}},"labels":{{BatchLabels}}}"""));
    }

    // ---- more edges

    [Fact]
    public void Given_a_bridge_step_with_no_arguments_yet_When_viewed_Then_it_is_the_plain_step()
    {
        // Given
        var tool = new ToolPart { ToolId = "t", Name = "tool_call", Status = ToolStatus.Running };

        // When / Then
        Assert.Equal("Tool call…", ToolViews.For(tool).Title);
    }

    [Fact]
    public void Given_a_single_and_a_batch_When_expanded_Then_ids_statuses_and_durations_follow_the_calls()
    {
        // Given
        var single = Bridge("tool_call", WaitArgs, Wait("exited"), labels: WaitLabels, seconds: 4);
        var batch = Bridge("tool_call", BatchArgs, """{"results":[{"index":0,"name":"connectors__github__create_issue","response":{"number":12}}]}""", seconds: 4);

        // When
        var (one, many) = (BridgeCalls.Expand(single), BridgeCalls.Expand(batch));

        // Then
        Assert.Equal(("t", 4.0), (one[0].ToolId, one[0].DurationS));
        Assert.Equal(["t#0", "t#1"], many.Select(p => p.ToolId));
        Assert.Equal([ToolStatus.Done, ToolStatus.Failed], many.Select(p => p.Status));
        Assert.All(many, p => Assert.Null(p.DurationS));
    }

    [Fact]
    public void Given_calls_sent_as_a_json_string_When_viewed_Then_they_are_parsed()
    {
        // Given
        var args = new JsonObject { ["calls"] = """[{"name":"read_file","arguments":{"path":"/w/a.cs"}}]""" }.ToJsonString();

        // When / Then
        Assert.Equal("a.cs", ToolViews.For(Bridge("tool_call", args, """{"content":"x"}""")).Target);
    }

    [Fact]
    public void Given_an_entry_with_a_blank_name_When_viewed_Then_the_whole_call_stays_a_plain_step()
    {
        Assert.Equal("Tool call…", ToolViews.For(Bridge("tool_call", """{"calls":[{"name":"  ","arguments":{}}]}""", status: ToolStatus.Running)).Title);
    }

    [Fact]
    public void Given_a_call_with_no_arguments_When_viewed_Then_it_is_read_with_none()
    {
        Assert.Equal("Managed a background process", ToolViews.For(Bridge("tool_call", """{"calls":[{"name":"process_manage"}]}""", """{"processes":[]}""")).Title);
    }

    [Fact]
    public void Given_a_label_with_no_kind_When_read_Then_it_is_a_tool_label()
    {
        // Given / When
        var labels = ToolLabel.Read(JsonNode.Parse("""[{"app":"Calendar","text":"Calendar"},{"text":"no app"},{"app":"no text"}]"""));

        // Then
        var label = Assert.Single(labels);
        Assert.Equal(("tool", "Calendar", ""), (label.Kind, label.Text, label.Preview));
    }

    [Fact]
    public void Given_a_view_asked_with_an_inline_diff_When_a_bridged_edit_is_viewed_Then_that_diff_wins()
    {
        // Given
        var tool = Bridge("tool_call", """{"calls":[{"name":"patch","arguments":{"path":"/w/b.cs"}}]}""", """{"success":true}""");

        // When
        var view = ToolViews.For(tool, "@@ -1 +1,3 @@\n-old\n+a\n+b\n+c\n");

        // Then
        Assert.Equal("+3 −1", view.Meta);
    }

    [Fact]
    public void Given_a_running_tool_describe_When_viewed_Then_the_title_is_in_the_present_tense()
    {
        Assert.Equal("Loading tool details", ToolViews.For(Bridge("tool_describe", """{"names":["x"]}""", status: ToolStatus.Running)).Title);
    }

    [Fact]
    public void Given_a_tool_describe_whose_args_are_missing_When_viewed_Then_the_names_come_from_the_result()
    {
        // Given
        var tool = new ToolPart { ToolId = "t", Name = "tool_describe", Status = ToolStatus.Done, Result = """{"tools":{"a":{},"b":{}}}""" };

        // When / Then
        Assert.Equal("a, b", ToolViews.For(tool).Target);
    }

    [Fact]
    public void Given_a_tool_search_with_a_bare_string_query_When_viewed_Then_it_is_one_query()
    {
        Assert.Equal("“calendar”", ToolViews.For(Bridge("tool_search", """{"queries":"calendar"}""", status: ToolStatus.Running)).Target);
    }

    [Fact]
    public void Given_a_tool_describe_with_a_wrong_door_name_When_viewed_Then_the_refusal_is_listed()
    {
        // Given
        var result = """{"tools":{},"errors":{"terminal":"'terminal' is a directly-listed tool, not a deferred one."}}""";

        // When / Then
        Assert.Equal("terminal: 'terminal' is a directly-listed tool, not a deferred one.", ToolViews.For(Bridge("tool_describe", """{"names":["terminal"]}""", result)).Output);
    }

    [Fact]
    public void Given_a_process_list_When_viewed_Then_the_lines_are_plain_text_not_terminal_output()
    {
        // Given
        var tool = Direct("process_manage", new { action = "list" }, """{"processes":[{"session_id":"proc_a38aa0808bba","command":"make","status":"running"}]}""");

        // When / Then
        Assert.False(ToolViews.For(tool).OutputIsTerminal);
    }

    [Fact]
    public void Given_a_nine_character_id_When_shortened_Then_it_is_kept_whole()
    {
        Assert.Equal("proc_4dae", ProcessWording.ShortId("proc_4dae"));
    }

    [Fact]
    public void Given_a_running_bridged_tool_with_only_a_label_When_viewed_Then_the_title_trails_off()
    {
        // Given
        var labels = """[{"kind":"mcp","app":"Calendar","action":"list events","emoji":"","text":"Calendar · list events","name":"mcp__calendar__list_events","preview":""}]""";
        var args = """{"calls":[{"name":"mcp__calendar__list_events","arguments":{}}]}""";

        // When
        var view = ToolViews.For(Bridge("tool_call", args, status: ToolStatus.Running, labels: labels));

        // Then
        Assert.Equal(("Calendar · list events…", null), (view.Title, view.Target));
    }

    [Fact]
    public void Given_a_completion_whose_start_was_missed_When_reduced_Then_the_adopted_step_keeps_its_labels()
    {
        // Given
        var messages = new List<ChatMessage>();
        var reducer = new TurnReducer(messages);

        // When
        reducer.Apply(new GatewayEvent("tool.complete", "s1", JsonNode.Parse($$"""{"tool_id":"t","name":"tool_call","args":{{WaitArgs}},"labels":{{WaitLabels}}}""")));

        // Then
        Assert.Equal("Process Manage", Assert.Single(((ToolPart)messages[0].Parts[0]).Labels).Text);
    }

    [Fact]
    public void Given_a_completion_without_labels_When_reduced_Then_the_start_labels_stay()
    {
        // Given
        var messages = new List<ChatMessage>();
        var reducer = new TurnReducer(messages);
        reducer.Apply(new GatewayEvent("tool.start", "s1", JsonNode.Parse($$"""{"tool_id":"t","name":"tool_call","args":{{WaitArgs}},"labels":{{WaitLabels}}}""")));

        // When
        reducer.Apply(new GatewayEvent("tool.complete", "s1", JsonNode.Parse("""{"tool_id":"t","name":"tool_call"}""")));

        // Then
        Assert.Single(((ToolPart)messages[0].Parts[0]).Labels);
    }

    [Fact]
    public void Given_text_only_in_one_call_of_a_batch_When_finding_Then_the_message_matches()
    {
        // Given
        var turn = new ChatMessage { Id = "a", Role = ChatRole.Assistant };
        turn.Parts.Add(Bridge("tool_call", BatchArgs, BatchResult, labels: BatchLabels));

        // When
        var plan = TranscriptFind.Plan([turn], "repo missing");

        // Then
        Assert.Equal(1, plan.Messages);
    }

    [Fact]
    public void Given_a_bridged_terminal_call_starting_When_worded_Then_the_strip_says_what_a_direct_one_says()
    {
        Assert.Equal("Running command", Pending("""{"name":"tool_call","args":{"calls":[{"name":"terminal","arguments":{"command":"ls"}}]},"labels":[{"kind":"tool","app":"Terminal","action":"","emoji":"💻","text":"Terminal","name":"terminal","preview":"ls"}]}"""));
    }
}
