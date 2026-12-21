using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

public class BackgroundProcessTrackerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 21, 12, 0, 0, TimeSpan.Zero);

    private static JsonArray List(params string[] rows) => (JsonArray)JsonNode.Parse($"[{string.Join(",", rows)}]")!;

    // A process.list entry as terminal_backends/process_registry.py list_sessions + the gateway's output_tail build it.
    private static string Running(string id = "proc_aaaaaaaaaaaa", string command = "sleep 60", int uptime = 5, string tail = "") =>
        $$"""{"session_id":"{{id}}","command":{{JsonValue.Create(command)!.ToJsonString()}},"status":"running","uptime_seconds":{{uptime}},"output_tail":{{JsonValue.Create(tail)!.ToJsonString()}}}""";

    private static string Exited(string id = "proc_aaaaaaaaaaaa", int code = 0, string command = "sleep 60", string tail = "") =>
        $$"""{"session_id":"{{id}}","command":{{JsonValue.Create(command)!.ToJsonString()}},"status":"exited","exit_code":{{code}},"uptime_seconds":90,"output_tail":{{JsonValue.Create(tail)!.ToJsonString()}}}""";

    [Fact]
    public void Given_a_running_process_listed_When_reconciled_Then_a_running_row_shows_with_its_command_and_uptime()
    {
        // Given
        var tracker = new BackgroundProcessTracker(() => T0);

        // When
        var changed = tracker.Reconcile(List(Running(uptime: 5)));

        // Then
        var row = Assert.Single(tracker.Visible());
        Assert.True(changed);
        Assert.Equal((BackgroundProcessState.Running, "sleep 60", T0.AddSeconds(-5), "proc_aaa…"), (row.State, row.Title, row.StartedAt, row.ShortId));
    }

    [Fact]
    public void Given_a_multi_line_command_When_reconciled_Then_the_title_is_its_first_line()
    {
        // Given
        var tracker = new BackgroundProcessTracker(() => T0);

        // When
        tracker.Reconcile(List(Running(command: "  npm run dev\nsecond line")));

        // Then
        Assert.Equal("npm run dev", tracker.Visible()[0].Title);
    }

    [Fact]
    public void Given_an_empty_command_When_reconciled_Then_the_title_is_a_plain_fallback()
    {
        // Given
        var tracker = new BackgroundProcessTracker(() => T0);

        // When
        tracker.Reconcile(List(Running(command: "")));

        // Then
        Assert.Equal("background process", tracker.Visible()[0].Title);
    }

    [Fact]
    public void Given_an_entry_without_an_id_When_reconciled_Then_it_is_ignored()
    {
        // Given
        var tracker = new BackgroundProcessTracker(() => T0);

        // When
        var changed = tracker.Reconcile(List("""{"command":"x","status":"running"}"""));

        // Then
        Assert.False(changed);
        Assert.Empty(tracker.Visible());
    }

    [Fact]
    public void Given_an_exited_entry_without_a_code_When_reconciled_Then_it_shows_exited_and_is_not_a_failure()
    {
        // Given
        var tracker = new BackgroundProcessTracker(() => T0);

        // When
        tracker.Reconcile(List("""{"session_id":"proc_a","command":"x","status":"exited"}"""));

        // Then
        var row = tracker.Visible()[0];
        Assert.Equal((BackgroundProcessState.Exited, (int?)null, false), (row.State, row.ExitCode, row.Failed));
    }

    [Fact]
    public void Given_a_running_row_When_the_list_says_it_exited_zero_Then_it_flips_in_place_with_the_run_time_frozen()
    {
        // Given
        var now = T0;
        var tracker = new BackgroundProcessTracker(() => now);
        tracker.Reconcile(List(Running(uptime: 0)));
        now = T0.AddSeconds(42);

        // When
        var changed = tracker.Reconcile(List(Exited(code: 0)));

        // Then
        var row = Assert.Single(tracker.Visible());
        Assert.True(changed);
        Assert.Equal((BackgroundProcessState.Exited, 0, false, TimeSpan.FromSeconds(42)), (row.State, row.ExitCode, row.Failed, row.Ran));
        Assert.Equal(TimeSpan.FromSeconds(42), row.Elapsed(now.AddMinutes(5)));
    }

    [Fact]
    public void Given_a_running_row_When_the_list_says_it_exited_nonzero_Then_it_is_failed_with_the_code()
    {
        // Given
        var tracker = new BackgroundProcessTracker(() => T0);
        tracker.Reconcile(List(Running()));

        // When
        tracker.Reconcile(List(Exited(code: 137)));

        // Then
        var row = tracker.Visible()[0];
        Assert.Equal((137, true), (row.ExitCode, row.Failed));
    }

    [Fact]
    public void Given_a_process_first_seen_already_exited_When_reconciled_Then_it_has_no_run_time_to_show()
    {
        // Given
        var tracker = new BackgroundProcessTracker(() => T0);

        // When
        tracker.Reconcile(List(Exited()));

        // Then
        Assert.Null(tracker.Visible()[0].Ran);
    }

    [Fact]
    public void Given_two_rows_When_the_list_reorders_and_adds_one_Then_existing_rows_keep_their_place_and_the_new_one_appends()
    {
        // Given
        var tracker = new BackgroundProcessTracker(() => T0);
        tracker.Reconcile(List(Running("proc_a"), Running("proc_b")));

        // When
        tracker.Reconcile(List(Running("proc_c"), Running("proc_b"), Running("proc_a")));

        // Then
        Assert.Equal(["proc_a", "proc_b", "proc_c"], tracker.Visible().Select(r => r.Id));
    }

    [Fact]
    public void Given_the_same_snapshot_twice_When_reconciled_Then_the_second_changes_nothing()
    {
        // Given
        var tracker = new BackgroundProcessTracker(() => T0);
        tracker.Reconcile(List(Running(uptime: 5)));

        // When
        var changed = tracker.Reconcile(List(Running(uptime: 10)));

        // Then
        Assert.False(changed);
    }

    [Fact]
    public void Given_new_output_When_reconciled_Then_the_tail_updates_and_it_counts_as_a_change()
    {
        // Given
        var tracker = new BackgroundProcessTracker(() => T0);
        tracker.Reconcile(List(Running(tail: "one")));

        // When
        var changed = tracker.Reconcile(List(Running(tail: "one\ntwo")));

        // Then
        Assert.True(changed);
        Assert.Equal("one\ntwo", tracker.Visible()[0].Output);
    }

    [Fact]
    public void Given_a_row_the_registry_no_longer_lists_When_reconciled_Then_it_is_removed()
    {
        // Given
        var tracker = new BackgroundProcessTracker(() => T0);
        tracker.Reconcile(List(Running("proc_a"), Running("proc_b")));

        // When
        var changed = tracker.Reconcile(List(Running("proc_b")));

        // Then
        Assert.True(changed);
        Assert.Equal(["proc_b"], tracker.Visible().Select(r => r.Id));
    }

    [Fact]
    public void Given_no_list_in_the_answer_When_reconciled_Then_the_rows_stay()
    {
        // Given
        var tracker = new BackgroundProcessTracker(() => T0);
        tracker.Reconcile(List(Running()));

        // When
        var changed = tracker.Reconcile(null);

        // Then
        Assert.False(changed);
        Assert.Single(tracker.Visible());
    }

    [Fact]
    public void Given_a_row_that_exited_ok_When_four_seconds_pass_Then_it_leaves_but_a_second_before_it_stays()
    {
        // Given
        var now = T0;
        var tracker = new BackgroundProcessTracker(() => now);
        tracker.Reconcile(List(Running()));
        tracker.Reconcile(List(Exited(code: 0)));

        // When
        now = T0.AddSeconds(3.9);
        var stays = tracker.Visible().Count;
        now = T0.AddSeconds(4);
        var gone = tracker.Visible().Count;

        // Then
        Assert.Equal((1, 0), (stays, gone));
    }

    [Fact]
    public void Given_a_row_that_failed_When_twelve_seconds_pass_Then_it_leaves_but_at_eight_it_stays()
    {
        // Given
        var now = T0;
        var tracker = new BackgroundProcessTracker(() => now);
        tracker.Reconcile(List(Running()));
        tracker.Reconcile(List(Exited(code: 1)));

        // When
        now = T0.AddSeconds(8);
        var stays = tracker.Visible().Count;
        now = T0.AddSeconds(12);
        var gone = tracker.Visible().Count;

        // Then
        Assert.Equal((1, 0), (stays, gone));
    }

    [Fact]
    public void Given_a_row_that_lingered_out_When_the_registry_still_lists_it_Then_it_does_not_come_back()
    {
        // Given
        var now = T0;
        var tracker = new BackgroundProcessTracker(() => now);
        tracker.Reconcile(List(Exited()));
        now = T0.AddSeconds(5);
        tracker.Visible();

        // When
        tracker.Reconcile(List(Exited()));

        // Then
        Assert.Empty(tracker.Visible());
    }

    [Fact]
    public void Given_a_dismissed_id_the_registry_stopped_listing_When_it_runs_again_Then_it_shows_again()
    {
        // Given
        var tracker = new BackgroundProcessTracker(() => T0);
        tracker.Reconcile(List(Running()));
        tracker.Dismiss("proc_aaaaaaaaaaaa");
        tracker.Reconcile(List());

        // When
        tracker.Reconcile(List(Running()));

        // Then
        Assert.Single(tracker.Visible());
    }

    [Fact]
    public void Given_a_dismissed_running_row_When_the_registry_lists_it_Then_it_stays_gone()
    {
        // Given
        var tracker = new BackgroundProcessTracker(() => T0);
        tracker.Reconcile(List(Running()));

        // When
        var dismissed = tracker.Dismiss("proc_aaaaaaaaaaaa");
        tracker.Reconcile(List(Running()));

        // Then
        Assert.True(dismissed);
        Assert.Empty(tracker.Visible());
    }

    [Fact]
    public void Given_an_unknown_id_When_dismissed_Then_nothing_changes()
    {
        // Given
        var tracker = new BackgroundProcessTracker(() => T0);

        // When / Then
        Assert.False(tracker.Dismiss("proc_nope"));
    }

    [Fact]
    public void Given_a_mix_of_rows_When_asked_Then_only_a_running_one_counts_as_running()
    {
        // Given
        var tracker = new BackgroundProcessTracker(() => T0);
        tracker.Reconcile(List(Exited("proc_a")));
        var onlyExited = tracker.AnyRunning;

        // When
        tracker.Reconcile(List(Exited("proc_a"), Running("proc_b")));

        // Then
        Assert.Equal((false, true), (onlyExited, tracker.AnyRunning));
    }

    [Fact]
    public void Given_finished_rows_When_the_next_expiry_is_asked_Then_it_is_the_soonest_linger_end_and_null_with_none()
    {
        // Given
        var now = T0;
        var tracker = new BackgroundProcessTracker(() => now);
        tracker.Reconcile(List(Running("proc_a"), Running("proc_b")));
        var none = tracker.NextExpiry();
        now = T0.AddSeconds(1);
        tracker.Reconcile(List(Exited("proc_a", code: 1), Exited("proc_b", code: 0)));
        now = T0.AddSeconds(2);

        // When
        var next = tracker.NextExpiry();

        // Then
        Assert.Null(none);
        Assert.Equal(TimeSpan.FromSeconds(3), next);
    }

    [Fact]
    public void Given_a_finished_row_already_past_its_linger_When_the_next_expiry_is_asked_Then_it_is_now_not_negative()
    {
        // Given
        var now = T0;
        var tracker = new BackgroundProcessTracker(() => now);
        tracker.Reconcile(List(Exited(code: 0)));
        now = T0.AddSeconds(20);

        // When
        var next = tracker.NextExpiry();

        // Then
        Assert.Equal(TimeSpan.Zero, next);
    }

    [Fact]
    public void Given_a_row_exited_then_running_again_When_reconciled_Then_its_linger_clock_resets()
    {
        // Given
        var now = T0;
        var tracker = new BackgroundProcessTracker(() => now);
        tracker.Reconcile(List(Exited()));
        now = T0.AddSeconds(3);
        tracker.Reconcile(List(Running()));
        now = T0.AddSeconds(10);
        tracker.Reconcile(List(Exited()));

        // When
        now = T0.AddSeconds(13);
        var count = tracker.Visible().Count;

        // Then
        Assert.Equal(1, count);
    }

    [Fact]
    public void Given_a_row_exited_then_gone_from_the_list_When_it_exits_again_Then_its_linger_starts_over()
    {
        // Given
        var now = T0;
        var tracker = new BackgroundProcessTracker(() => now);
        tracker.Reconcile(List(Exited(code: 1)));
        now = T0.AddSeconds(5);
        tracker.Reconcile(List());
        now = T0.AddSeconds(10);
        tracker.Reconcile(List(Exited(code: 1)));

        // When
        now = T0.AddSeconds(20);
        var count = tracker.Visible().Count;

        // Then
        Assert.Equal(1, count);
    }

    [Fact]
    public void Given_a_running_row_When_time_passes_Then_its_elapsed_counts_up_from_its_start()
    {
        // Given
        var tracker = new BackgroundProcessTracker(() => T0);
        tracker.Reconcile(List(Running(uptime: 20)));

        // When
        var elapsed = tracker.Visible()[0].Elapsed(T0.AddSeconds(10));

        // Then
        Assert.Equal(TimeSpan.FromSeconds(30), elapsed);
    }

    [Fact]
    public void Given_a_running_row_re_listed_with_a_drifting_uptime_When_reconciled_Then_its_start_stays_put()
    {
        // Given
        var now = T0;
        var tracker = new BackgroundProcessTracker(() => now);
        tracker.Reconcile(List(Running(uptime: 5)));
        now = T0.AddSeconds(5);

        // When
        tracker.Reconcile(List(Running(uptime: 11)));

        // Then
        Assert.Equal(T0.AddSeconds(-5), tracker.Visible()[0].StartedAt);
    }
}

public class BackgroundProcessSessionTests
{
    private const string Listed = """{"processes":[{"session_id":"proc_a38aa0808bba","command":"sleep 600","status":"running","uptime_seconds":3,"output_tail":"started"}]}""";
    private const string Done = """{"processes":[{"session_id":"proc_a38aa0808bba","command":"sleep 600","status":"exited","exit_code":0,"uptime_seconds":9,"output_tail":"bye"}]}""";

    private static async Task<(FakeRpc Rpc, ChatSession Session)> OpenAsync(string? listed = Listed, TimeSpan? poll = null, bool isDefault = true)
    {
        var rpc = new FakeRpc();
        rpc.Answers["session.resume"] = _ => FakeRpc.Snapshot();
        rpc.Answers["session.transcript"] = _ => FakeRpc.Page(null, "go");
        if (listed is not null) rpc.Answers["process.list"] = _ => JsonNode.Parse(listed);
        var session = new ChatSession(rpc, isDefault ? "default" : "other", "s1", isDefault) { ProcessPollInterval = poll ?? TimeSpan.FromHours(1) };
        await session.OpenAsync();
        return (rpc, session);
    }

    private static async Task WaitAsync(Func<bool> done)
    {
        for (var i = 0; i < 100 && !done(); i++) await Task.Delay(20);
    }

    private static GatewayEvent Event(string type, string payload) => new(type, "s1", JsonNode.Parse(payload), new JsonObject { ["type"] = type, ["session_id"] = "s1" });

    [Fact]
    public async Task Given_a_reopened_chat_with_a_process_running_When_it_opens_Then_the_row_shows()
    {
        // Given / When
        var (rpc, session) = await OpenAsync();
        await WaitAsync(() => session.BackgroundProcesses.Count > 0);

        // Then
        var row = Assert.Single(session.BackgroundProcesses);
        Assert.Equal((BackgroundProcessState.Running, "sleep 600", "started"), (row.State, row.Title, row.Output));
        Assert.Equal("""{"session_id":"s1"}""", rpc.Last("process.list").ToJsonString());
    }

    [Fact]
    public async Task Given_a_chat_on_a_sibling_profile_When_the_list_is_asked_Then_the_profile_rides_along()
    {
        // Given
        var (rpc, session) = await OpenAsync(isDefault: false);

        // When
        await session.RefreshProcessesAsync();

        // Then
        Assert.Equal("""{"session_id":"s1","profile":"other"}""", rpc.Last("process.list").ToJsonString());
    }

    [Fact]
    public async Task Given_a_new_chat_not_yet_sent_When_refreshed_Then_nothing_is_asked_of_the_gateway()
    {
        // Given
        var rpc = new FakeRpc();
        var session = new ChatSession(rpc, "default", null, true);

        // When
        await session.RefreshProcessesAsync();

        // Then
        Assert.Empty(rpc.Calls);
    }

    [Fact]
    public async Task Given_the_list_is_refused_When_refreshed_Then_the_rows_stay_and_nobody_is_told()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        await WaitAsync(() => session.BackgroundProcesses.Count > 0);
        var changes = 0;
        session.Changed += _ => changes++;
        rpc.Failures["process.list"] = new GatewayRpcException("process.list", 4001, "session not found");

        // When
        await session.RefreshProcessesAsync();

        // Then
        Assert.Equal(0, changes);
        Assert.Single(session.BackgroundProcesses);
    }

    [Fact]
    public async Task Given_a_refresh_that_changes_a_row_When_it_lands_Then_the_window_hears_of_it()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        await WaitAsync(() => session.BackgroundProcesses.Count > 0);
        var changes = 0;
        session.Changed += s => { if (s) changes++; };
        rpc.Answers["process.list"] = _ => JsonNode.Parse(Done);

        // When
        await session.RefreshProcessesAsync();

        // Then
        Assert.Equal(1, changes);
        Assert.Equal(BackgroundProcessState.Exited, session.BackgroundProcesses[0].State);
    }

    [Theory]
    [InlineData("terminal")]
    [InlineData("process")]
    [InlineData("process_manage")]
    [InlineData("delegate_task")]
    [InlineData("tool_call")]
    public async Task Given_a_tool_that_can_start_or_end_a_process_When_it_completes_Then_the_list_is_read(string tool)
    {
        // Given
        var (rpc, session) = await OpenAsync(listed: """{"processes":[]}""");
        var before = rpc.Calls.Count(c => c.Method == "process.list");
        rpc.Answers["process.list"] = _ => JsonNode.Parse(Listed);

        // When
        session.HandleEvent(Event("tool.complete", $$"""{"tool_id":"t1","name":"{{tool}}"}"""));
        await WaitAsync(() => session.BackgroundProcesses.Count > 0);

        // Then
        Assert.Equal(before + 1, rpc.Calls.Count(c => c.Method == "process.list"));
        Assert.Single(session.BackgroundProcesses);
    }

    [Fact]
    public async Task Given_a_tool_complete_without_a_name_When_its_start_named_terminal_Then_the_list_is_read()
    {
        // Given
        var (rpc, session) = await OpenAsync(listed: """{"processes":[]}""");
        session.HandleEvent(Event("tool.start", """{"tool_id":"t9","name":"terminal","args":{"command":"sleep 600","background":true}}"""));
        var before = rpc.Calls.Count(c => c.Method == "process.list");

        // When
        session.HandleEvent(Event("tool.complete", """{"tool_id":"t9"}"""));
        await WaitAsync(() => rpc.Calls.Count(c => c.Method == "process.list") > before);

        // Then
        Assert.Equal(before + 1, rpc.Calls.Count(c => c.Method == "process.list"));
    }

    [Fact]
    public async Task Given_two_refreshes_at_once_When_the_first_is_slow_Then_exactly_one_follow_up_read_runs()
    {
        // Given
        var (rpc, session) = await OpenAsync(listed: """{"processes":[]}""");
        await Task.Delay(50);
        var before = rpc.Calls.Count(c => c.Method == "process.list");
        rpc.Gates["process.list"] = new TaskCompletionSource();
        var first = session.RefreshProcessesAsync();
        await WaitAsync(() => rpc.Calls.Count(c => c.Method == "process.list") > before);

        // When
        await session.RefreshProcessesAsync();
        await session.RefreshProcessesAsync();
        rpc.Gates["process.list"].SetResult();
        await first;

        // Then
        Assert.Equal(before + 2, rpc.Calls.Count(c => c.Method == "process.list"));
    }

    [Fact]
    public async Task Given_a_running_row_being_polled_When_the_gateway_refuses_the_list_Then_the_polling_stops()
    {
        // Given
        var (rpc, session) = await OpenAsync(poll: TimeSpan.FromMilliseconds(30));
        await WaitAsync(() => session.BackgroundProcesses.Count > 0);

        // When
        rpc.Failures["process.list"] = new GatewayRpcException("process.list", 4001, "session not found");
        await Task.Delay(150);
        var settled = rpc.Calls.Count(c => c.Method == "process.list");
        await Task.Delay(200);

        // Then
        Assert.Equal(settled, rpc.Calls.Count(c => c.Method == "process.list"));
    }

    [Fact]
    public async Task Given_a_call_to_an_unrelated_tool_When_it_completes_Then_the_list_is_not_read()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        await Task.Delay(100);
        var before = rpc.Calls.Count(c => c.Method == "process.list");

        // When
        session.HandleEvent(Event("tool.complete", """{"tool_id":"t1","name":"read_file"}"""));
        await Task.Delay(100);

        // Then
        Assert.Equal(before, rpc.Calls.Count(c => c.Method == "process.list"));
    }

    [Fact]
    public async Task Given_a_process_status_notice_When_it_arrives_Then_the_list_is_read_and_the_row_flips_to_exited()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        await WaitAsync(() => session.BackgroundProcesses.Count > 0);
        rpc.Answers["process.list"] = _ => JsonNode.Parse(Done);

        // When
        session.HandleEvent(Event("status.update", """{"kind":"process","text":"Background process proc_a38aa0808bba completed"}"""));
        await WaitAsync(() => session.BackgroundProcesses.Any(p => p.State == BackgroundProcessState.Exited));

        // Then
        var row = Assert.Single(session.BackgroundProcesses);
        Assert.Equal((BackgroundProcessState.Exited, 0), (row.State, row.ExitCode));
    }

    [Fact]
    public async Task Given_another_kind_of_status_notice_When_it_arrives_Then_the_list_is_not_read()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        await Task.Delay(100);
        var before = rpc.Calls.Count(c => c.Method == "process.list");

        // When
        session.HandleEvent(Event("status.update", """{"kind":"ready","text":"ok"}"""));
        await Task.Delay(100);

        // Then
        Assert.Equal(before, rpc.Calls.Count(c => c.Method == "process.list"));
    }

    [Fact]
    public async Task Given_a_turn_ends_When_message_complete_arrives_Then_the_list_is_read()
    {
        // Given
        var (rpc, session) = await OpenAsync(listed: """{"processes":[]}""");
        var before = rpc.Calls.Count(c => c.Method == "process.list");

        // When
        session.HandleEvent(Event("message.complete", """{"text":"done","status":"complete"}"""));
        await WaitAsync(() => rpc.Calls.Count(c => c.Method == "process.list") > before);

        // Then
        Assert.True(rpc.Calls.Count(c => c.Method == "process.list") > before);
    }

    [Fact]
    public async Task Given_a_running_process_When_time_passes_Then_the_list_is_polled_again_until_it_exits()
    {
        // Given
        var (rpc, session) = await OpenAsync(poll: TimeSpan.FromMilliseconds(30));
        await WaitAsync(() => session.BackgroundProcesses.Count > 0);

        // When
        await WaitAsync(() => rpc.Calls.Count(c => c.Method == "process.list") >= 4);
        rpc.Answers["process.list"] = _ => JsonNode.Parse(Done);
        await WaitAsync(() => session.BackgroundProcesses.Any(p => p.State == BackgroundProcessState.Exited));
        await Task.Delay(100);
        var settled = rpc.Calls.Count(c => c.Method == "process.list");
        await Task.Delay(200);

        // Then
        Assert.True(settled >= 4);
        Assert.Equal(settled, rpc.Calls.Count(c => c.Method == "process.list"));
    }

    [Fact]
    public async Task Given_nothing_running_When_time_passes_Then_the_list_is_not_polled()
    {
        // Given
        var (rpc, _) = await OpenAsync(listed: """{"processes":[]}""", poll: TimeSpan.FromMilliseconds(30));
        await Task.Delay(100);
        var before = rpc.Calls.Count(c => c.Method == "process.list");

        // When
        await Task.Delay(200);

        // Then
        Assert.Equal(before, rpc.Calls.Count(c => c.Method == "process.list"));
    }

    [Fact]
    public async Task Given_a_running_row_When_killed_Then_process_kill_names_the_process_and_session_and_the_row_drops()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        await WaitAsync(() => session.BackgroundProcesses.Count > 0);
        rpc.Answers["process.kill"] = _ => JsonNode.Parse("""{"status":"killed"}""");

        // When
        var note = await session.KillProcessAsync("proc_a38aa0808bba");

        // Then
        Assert.Null(note);
        Assert.Empty(session.BackgroundProcesses);
        Assert.Equal("""{"process_id":"proc_a38aa0808bba","session_id":"s1"}""", rpc.Last("process.kill").ToJsonString());
    }

    [Fact]
    public async Task Given_the_kill_is_refused_When_killed_Then_the_row_stays_and_the_reason_comes_back()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        await WaitAsync(() => session.BackgroundProcesses.Count > 0);
        rpc.Failures["process.kill"] = new GatewayRpcException("process.kill", 4044, "no such process: proc_a38aa0808bba");

        // When
        var note = await session.KillProcessAsync("proc_a38aa0808bba");

        // Then
        Assert.Contains("no such process", note);
        Assert.Single(session.BackgroundProcesses);
    }

    [Fact]
    public async Task Given_a_killed_row_When_the_registry_still_lists_it_Then_it_stays_gone()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        await WaitAsync(() => session.BackgroundProcesses.Count > 0);
        await session.KillProcessAsync("proc_a38aa0808bba");

        // When
        await session.RefreshProcessesAsync();

        // Then
        Assert.Empty(session.BackgroundProcesses);
    }

    [Fact]
    public async Task Given_a_new_chat_not_yet_sent_When_a_kill_is_asked_Then_it_says_so_and_asks_nothing()
    {
        // Given
        var rpc = new FakeRpc();
        var session = new ChatSession(rpc, "default", null, true);

        // When
        var note = await session.KillProcessAsync("proc_x");

        // Then
        Assert.Equal("Not connected to this chat.", note);
        Assert.Empty(rpc.Calls);
    }

    [Fact]
    public void Given_a_chat_with_no_turn_When_a_background_process_runs_and_then_exits_Then_it_reads_busy_only_while_it_runs()
    {
        // Given
        var session = new ChatSession(new FakeRpc(), "default", "s1", true) { ProcessPollInterval = TimeSpan.FromHours(1) };

        // When
        session.ApplySyntheticProcesses((JsonArray)JsonNode.Parse(Listed)!["processes"]!.DeepClone());
        var whileRunning = (session.Busy, session.ProcessesRunning, session.TurnLive);
        session.ApplySyntheticProcesses((JsonArray)JsonNode.Parse(Done)!["processes"]!.DeepClone());

        // Then
        Assert.Equal((true, true, false), whileRunning);
        Assert.Equal((false, false), (session.Busy, session.ProcessesRunning));
    }
}
