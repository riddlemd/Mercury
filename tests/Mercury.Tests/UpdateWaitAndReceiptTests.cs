using Mercury.Core.Gateway;
using Mercury.Core.Updates;

namespace Mercury.Tests;

/// <summary>The two failures seen on real machines: an update that never started because Mercury waited for idle itself, and a slow
/// remote update (gateway drained for minutes, receipt "partial") reported as failed although it had succeeded.</summary>
public class UpdateWaitAndReceiptTests
{
    private const string Available = """{"current_version":"1.0.2","behind":5,"update_available":true,"can_apply":true,"source_version":"1.0.7","channel":"stable"}""";
    private const string Current = """{"current_version":"1.0.7","behind":0,"update_available":false,"can_apply":true,"channel":"stable"}""";
    private const string Started = """{"ok":true,"pid":7,"name":"hermes-update","action_id":"act1"}""";

    private static readonly UpdateTimings Fast = UpdateTimings.Default with
    {
        PollStatus = TimeSpan.FromSeconds(1), ActionMax = TimeSpan.FromSeconds(20), ReturnMax = TimeSpan.FromSeconds(5), DrainGrace = TimeSpan.FromSeconds(1),
    };

    private const string ThreeUnits = ""","waiting_for_idle":true,"wait_remaining_s":125,"can_cancel":true,"active_work":[{"kind":"chat","title":"Weekly report"},{"kind":"delegation","title":"scan the inbox"},{"kind":"cron"}]""";

    private static string Status(bool running, int? exit = null, string lines = "", string extra = "") =>
        $$"""{"name":"hermes-update","running":{{(running ? "true" : "false")}},"exit_code":{{(exit?.ToString() ?? "null")}},"action_id":"act1","lines":[{{lines}}]{{extra}}}""";

    private static string Summary(string outcome, string post = "1.0.7", string action = "act1", string started = "2026-12-19T21:31:02Z", string finished = "2026-12-19T21:43:16Z") =>
        $$"""{"outcome":"{{outcome}}","started_at":"{{started}}","finished_at":"{{finished}}","action_id":"{{action}}","post_version":"{{post}}"}""";

    // The full receipt as the route answers it: a partial run whose one step that is not ok parked an untracked file.
    private static string FullReceipt(string outcome = "partial", string post = "1.0.7", string action = "act1", string finished = "2026-12-19T21:43:16Z") => $$"""
        {"receipt":{"outcome":"{{outcome}}","started_at":"2026-12-19T21:31:02Z","finished_at":"{{finished}}","action_id":"{{action}}",
          "pre_update":{"version":"1.0.2"},"post_update":{"version":"{{post}}"},
          "steps":[{"name":"git_pull","ok":true,"detail":"fast-forward"},{"name":"local_changes_stash","ok":false,"detail":"parked: 9f1c2ab (untracked file notes/todo.txt would be overwritten)"}]},
         "summary":{{Summary(outcome, post, action, finished: finished)}}}
        """;

    private sealed class Rig
    {
        public required MachineUpdate Update;
        public HermesUpdateClient? Client;
        public readonly List<UpdateFlowState> Flows = [];
    }

    private static Rig Make(ScriptedRest rest, UpdateTimings? timings = null, Func<MachineUpdate, Task>? onDelay = null, string id = "m1")
    {
        var rig = new Rig { Client = new HermesUpdateClient(rest), Update = null! };
        MachineUpdate? update = null;
        update = new MachineUpdate(id, "Studio", () => rig.Client, (_, ct) => { ct.ThrowIfCancellationRequested(); return onDelay is null ? Task.CompletedTask : onDelay(update!); }, timings ?? Fast);
        rig.Update = update;
        rig.Update.Changed += () => { var f = rig.Update.Flow; if (rig.Flows.Count == 0 || rig.Flows[^1] != f) rig.Flows.Add(f); };
        return rig;
    }

    private static async Task<Rig> Offered(ScriptedRest rest, UpdateTimings? timings = null, Func<MachineUpdate, Task>? onDelay = null, string id = "m1")
    {
        var rig = Make(rest, timings, onDelay, id);
        await rig.Update.CheckAsync();
        rig.Update.RequestUpdate();
        return rig;
    }

    private static ScriptedRest Base() => new ScriptedRest()
        .On("GET", "/api/hermes/update/check", Available, Current)
        .On("POST", "/api/hermes/update", Started)
        .On("GET", "/api/hermes/update/receipt", new GatewayRpcException("GET /api/hermes/update/receipt", 404, "Not Found"));

    private static async Task WaitAsync(Func<bool> condition)
    {
        for (var i = 0; i < 300 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition(), "timed out waiting");
    }

    // ---- A: the update starts at once; Hermes's own wait is what shows ----

    [Fact]
    public async Task Given_a_gateway_that_is_never_idle_When_the_update_is_confirmed_Then_it_is_posted_at_once_without_waiting_on_active_work_and_shows_what_hermes_waits_for()
    {
        // Given: three units keep running; Hermes pauses the update itself
        var rest = Base()
            .On("GET", "/api/hermes/update/active-work", """{"active_work":[{"kind":"chat"},{"kind":"chat"},{"kind":"chat"}],"count":3}""")
            .On("GET", "/api/actions/hermes-update/status", Status(true, null, "", ThreeUnits), Status(true, null, "", ThreeUnits),
                Status(false, 0, "\"=== hermes-update completed act1 ===\"", $$""","receipt":{{Summary("success")}}"""));
        var rig = await Offered(rest);

        // When
        await rig.Update.ConfirmAsync();

        // Then: no client-side wait, one POST, the gateway's wait shown with its count and time, then done
        Assert.Equal(0, rest.Count("GET", "/api/hermes/update/active-work"));
        Assert.Equal(1, rest.Count("POST", "/api/hermes/update"));
        Assert.Contains(rig.Flows, f => f is { Phase: UpdatePhase.Updating, WaitingForIdle: true, Running: 3, WaitRemainingSeconds: 125 });
        Assert.Equal(UpdatePhase.Done, rig.Update.Flow.Phase);
    }

    // ---- B: a slow, successful remote update ----

    [Fact]
    public async Task Given_a_drain_announced_in_the_log_When_the_gateway_stays_away_longer_than_the_usual_window_Then_the_follow_keeps_waiting_and_ends_done()
    {
        // Given: the log says "draining (up to 1885s)"; then the status route is down for 8 polls (window is 5)
        var down = new HttpRequestException("Connection refused");
        var rest = Base().On("GET", "/api/hermes/update/check", Available)
            .On("GET", "/api/actions/hermes-update/status",
                Status(true, null, "\"→ default: draining (up to 1885s)...\""), down, down, down, down, down, down, down, down,
                Status(false, 0, "\"=== hermes-update completed act1 ===\"", $$""","receipt":{{Summary("success")}}"""));
        var rig = await Offered(rest);

        // When
        await rig.Update.ConfirmAsync();

        // Then: it never gave up (no receipt was read to settle it)
        Assert.Equal(UpdatePhase.Done, rig.Update.Flow.Phase);
        Assert.DoesNotContain(rig.Flows, f => f.Phase == UpdatePhase.Failed);
        Assert.Equal(0, rest.Count("GET", "/api/hermes/update/receipt"));
    }

    [Fact]
    public async Task Given_a_partial_receipt_with_exit_zero_and_a_new_version_When_the_update_ends_Then_it_reads_updated_with_the_step_that_was_set_aside_not_failed()
    {
        // Given
        var rest = Base()
            .On("GET", "/api/actions/hermes-update/status", Status(false, 0, "\"=== hermes-update completed act1 ===\"", $$""","receipt":{{Summary("partial")}}"""))
            .On("GET", "/api/hermes/update/receipt", FullReceipt());
        var rig = await Offered(rest);

        // When
        await rig.Update.ConfirmAsync();

        // Then
        var flow = rig.Update.Flow;
        Assert.Equal(UpdatePhase.Done, flow.Phase);
        Assert.Equal("1.0.7", flow.Version);
        Assert.True(flow.Warnings);
        Assert.Contains("A local change was set aside: untracked file notes/todo.txt would be overwritten, stash 9f1c2ab.", flow.Note);
        Assert.DoesNotContain(rig.Flows, f => f.Phase == UpdatePhase.Failed);
    }

    [Fact]
    public async Task Given_a_gateway_that_never_answers_the_status_When_the_window_ends_but_the_receipt_is_readable_Then_the_real_result_shows_instead_of_a_failure()
    {
        // Given: the status route is dead the whole time, the receipt route answers
        var down = new HttpRequestException("Connection refused");
        var rest = Base()
            .On("GET", "/api/actions/hermes-update/status", down)
            .On("GET", "/api/hermes/update/receipt", FullReceipt());
        var rig = await Offered(rest);

        // When
        await rig.Update.ConfirmAsync();

        // Then
        Assert.Equal(UpdatePhase.Done, rig.Update.Flow.Phase);
        Assert.Equal("1.0.7", rig.Update.Flow.Version);
        Assert.DoesNotContain(rig.Flows, f => f.Phase == UpdatePhase.Failed);
    }

    [Fact]
    public async Task Given_a_follow_that_gave_up_When_the_machine_is_reachable_again_Then_the_receipt_of_that_run_replaces_the_failure()
    {
        // Given: the status AND the receipt are unreachable at give-up time, so it fails as not returned
        var down = new HttpRequestException("Connection refused");
        var rest = Base()
            .On("GET", "/api/hermes/update/check", Available, Available, Current)
            .On("GET", "/api/actions/hermes-update/status", down)
            .On("GET", "/api/hermes/update/receipt", down, FullReceipt());
        var rig = await Offered(rest);
        await rig.Update.ConfirmAsync();
        Assert.Equal(UpdatePhase.Failed, rig.Update.Flow.Phase);
        Assert.Equal(UpdateWording.NoReturn, rig.Update.Flow.Error);

        // When: a new connection to the machine is seen
        rig.Client = new HermesUpdateClient(rest);
        rig.Update.Observe();

        // Then
        await WaitAsync(() => rig.Update.Flow.Phase == UpdatePhase.Done);
        Assert.Equal("1.0.7", rig.Update.Flow.Version);
        Assert.True(rig.Update.Flow.Warnings);
        Assert.Contains("stash 9f1c2ab", rig.Update.Flow.Note);
    }

    [Fact]
    public async Task Given_a_failure_for_not_returning_When_a_later_check_shows_the_machine_on_a_newer_version_Then_the_failure_clears()
    {
        // Given: no receipt exists to read; the machine comes back already on 1.0.7
        var down = new HttpRequestException("Connection refused");
        var rest = Base()
            .On("GET", "/api/hermes/update/check", Available, Available, Current)
            .On("GET", "/api/actions/hermes-update/status", down);
        var rig = await Offered(rest);
        await rig.Update.ConfirmAsync();
        Assert.Equal(UpdatePhase.Failed, rig.Update.Flow.Phase);

        // When
        rig.Client = new HermesUpdateClient(rest);
        rig.Update.Observe();

        // Then
        await WaitAsync(() => rig.Update.Flow.Phase == UpdatePhase.Done);
        Assert.Equal("1.0.7", rig.Update.Flow.Version);
        Assert.Equal(VersionState.UpToDate, rig.Update.Version.State);
    }

    // ---- Update now (escalate) and Keep waiting ----

    private static ScriptedRest Waiting() => Base()
        .On("GET", "/api/actions/hermes-update/status", Status(true, null, "", ThreeUnits), Status(true, null, "", ThreeUnits), Status(true, null, "", ThreeUnits),
            Status(false, 0, "\"=== hermes-update completed act1 ===\"", $$""","receipt":{{Summary("success")}}"""));

    [Fact]
    public async Task Given_a_waiting_update_When_Update_now_is_confirmed_Then_the_escalate_goes_with_the_action_id_and_the_cancel_route_is_untouched()
    {
        // Given
        var rest = Waiting().On("POST", "/api/hermes/update", Started, """{"ok":true,"already_running":true,"forced":true,"action_id":"act1"}""");
        var sawConfirm = false;
        var step = 0;
        var rig = await Offered(rest, onDelay: u =>
        {
            if (!u.Flow.Waiting) return Task.CompletedTask;
            if (++step == 1) { u.RequestForce(); sawConfirm = u.Flow.ConfirmingForce; return Task.CompletedTask; }
            if (step == 2) return u.ForceAsync();
            return Task.CompletedTask;
        });

        // When
        await rig.Update.ConfirmAsync();

        // Then
        Assert.True(sawConfirm);
        var escalate = rest.Calls.Last(c => c.Method == "POST" && c.Path == "/api/hermes/update");
        Assert.Contains("\"escalate\":true", escalate.Body);
        Assert.Contains("\"force\":true", escalate.Body);
        Assert.Contains("\"action_id\":\"act1\"", escalate.Body);
        Assert.Equal(2, rest.Count("POST", "/api/hermes/update"));
        Assert.Equal(0, rest.Count("POST", "/api/hermes/update/cancel"));
        Assert.Contains(rig.Flows, f => f.Forcing);
        Assert.Equal(UpdatePhase.Done, rig.Update.Flow.Phase);
    }

    [Fact]
    public async Task Given_a_waiting_update_When_Keep_waiting_is_pressed_Then_nothing_is_sent_and_the_confirmation_is_gone()
    {
        var rest = Waiting();
        var step = 0;
        bool? confirmAfterKeep = null;
        var rig = await Offered(rest, onDelay: u =>
        {
            if (!u.Flow.Waiting) return Task.CompletedTask;
            if (++step == 1) u.RequestForce();
            if (step == 2) u.KeepWaiting();
            if (step == 3) confirmAfterKeep = u.Flow.ConfirmingForce;
            return Task.CompletedTask;
        });

        await rig.Update.ConfirmAsync();

        Assert.Contains(rig.Flows, f => f.ConfirmingForce);
        Assert.Equal(false, confirmAfterKeep);
        Assert.Equal(1, rest.Count("POST", "/api/hermes/update"));
    }

    [Fact]
    public async Task Given_an_update_that_is_not_waiting_When_Update_now_is_asked_Then_nothing_happens()
    {
        var rest = Base().On("GET", "/api/actions/hermes-update/status", Status(true, null, "\"→ pulling\""), Status(false, 0));
        var asked = false;
        var rig = await Offered(rest, onDelay: async u => { if (asked || !u.Busy) return; asked = true; u.RequestForce(); await u.ForceAsync(); });

        await rig.Update.ConfirmAsync();

        Assert.DoesNotContain(rig.Flows, f => f.ConfirmingForce || f.Forcing);
        Assert.Equal(1, rest.Count("POST", "/api/hermes/update"));
    }

    [Fact]
    public async Task Given_the_gateway_no_longer_waits_When_the_escalate_is_answered_409_Then_it_is_not_an_error_and_the_follow_carries_on()
    {
        var rest = Waiting().On("POST", "/api/hermes/update", Started, new GatewayRpcException("POST /api/hermes/update", 409, "Update is no longer waiting for active work."));
        var step = 0;
        var rig = await Offered(rest, onDelay: u =>
        {
            if (u.Flow.Waiting && ++step == 1) { u.RequestForce(); return u.ForceAsync(); }
            return Task.CompletedTask;
        });

        await rig.Update.ConfirmAsync();

        Assert.DoesNotContain(rig.Flows, f => f.Error is not null);
        Assert.Equal(UpdatePhase.Done, rig.Update.Flow.Phase);
    }

    [Fact]
    public async Task Given_the_gateway_refuses_the_escalate_When_asked_Then_the_flow_says_so_and_the_wait_continues()
    {
        var rest = Waiting().On("POST", "/api/hermes/update", Started, """{"ok":false,"message":"no"}""");
        var step = 0;
        var rig = await Offered(rest, onDelay: u =>
        {
            if (u.Flow.Waiting && ++step == 1) { u.RequestForce(); return u.ForceAsync(); }
            return Task.CompletedTask;
        });

        await rig.Update.ConfirmAsync();

        Assert.Contains(rig.Flows, f => f is { Waiting: true, Error: UpdateWording.ForceFailed, Forcing: false });
        Assert.Equal(UpdatePhase.Done, rig.Update.Flow.Phase);
    }

    // ---- the wait shows what it waits for ----

    [Fact]
    public async Task Given_a_waiting_status_When_followed_Then_the_flow_carries_each_unit_with_its_title_or_kind()
    {
        var rest = Waiting();
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        var wait = rig.Flows.First(f => f.Waiting);
        Assert.Equal(["Weekly report", "scan the inbox", "Scheduled task"], wait.WaitUnits.Select(u => u.Label));
        Assert.False(wait.RunningAreChats);
        Assert.Equal("Waiting · 3", UpdateWording.HeaderState(wait));
        Assert.Equal("Update waiting on 3 active tasks. Waiting window: 2m left\nWeekly report (Active chat)\nscan the inbox (Subagent)\nScheduled task (Scheduled task)", UpdateWording.WaitTooltip(wait));
    }

    [Fact]
    public async Task Given_the_wait_ends_When_followed_Then_the_units_and_the_countdown_are_gone()
    {
        var rest = Waiting();
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        Assert.Equal(UpdatePhase.Done, rig.Update.Flow.Phase);
        Assert.Empty(rig.Update.Flow.WaitUnits);
        Assert.Null(rig.Update.Flow.WaitRemainingSeconds);
    }

    [Theory]
    [InlineData(UpdatePhase.Updating, false, "Updating…")]
    [InlineData(UpdatePhase.Reconnecting, false, "Restarting…")]
    [InlineData(UpdatePhase.Updating, true, "Waiting · 2")]
    public void Given_a_flow_When_the_header_reads_it_Then_it_says_waiting_updating_or_restarting(UpdatePhase phase, bool waiting, string expected)
    {
        var flow = new UpdateFlowState(phase, Running: 2, WaitingForIdle: waiting);

        Assert.Equal(expected, UpdateWording.HeaderState(flow));
    }

    [Theory]
    [InlineData(0, "Waiting", "Update waiting on active work")]
    [InlineData(1, "Waiting · 1", "Update waiting on 1 active task")]
    [InlineData(4, "Waiting · 4", "Update waiting on 4 active tasks")]
    public void Given_a_count_When_the_header_words_the_wait_Then_it_is_short_and_the_tooltip_is_singular_or_plural(int count, string expected, string tip)
    {
        Assert.Equal(expected, UpdateWording.HeaderWaiting(count));
        Assert.Equal(tip, UpdateWording.WaitSummary(count));
    }

    [Theory]
    [InlineData(-5, "0s")]
    [InlineData(45, "45s")]
    [InlineData(60, "1m")]
    [InlineData(1500, "25m")]
    [InlineData(3600, "1h")]
    [InlineData(4500, "1h 15m")]
    public void Given_seconds_When_worded_Then_they_read_like_hermes_desktop(int seconds, string expected) =>
        Assert.Equal(expected, UpdateWording.Duration(seconds));

    [Theory]
    [InlineData("chat", "Active chat")]
    [InlineData("managed", "Active chat")]
    [InlineData("session", "Active chat")]
    [InlineData("cron", "Scheduled task")]
    [InlineData("delegation", "Subagent")]
    [InlineData("process", "Background command")]
    [InlineData("whatever", "Active task")]
    public void Given_a_kind_When_labelled_Then_it_matches_hermes_desktop(string kind, string expected) =>
        Assert.Equal(expected, UpdateWording.KindLabel(kind));

    [Fact]
    public void Given_a_unit_with_and_without_a_title_When_labelled_Then_the_title_wins_and_blank_falls_back_to_the_kind()
    {
        Assert.Equal("Nightly", new ActiveWorkUnit("cron", "  Nightly ", null, false).Label);
        Assert.Equal("Background command", new ActiveWorkUnit("process", "   ", null, false).Label);
        Assert.True(new ActiveWorkUnit("managed", null, null, false).IsChat);
    }

    // ---- parsing the real shapes ----

    [Theory]
    [InlineData("→ default: draining (up to 1885s)...", 1885)]
    [InlineData("→ Restarting externally-supervised gateway (PID 4242) — draining in-flight runs (up to 90s)...", 90)]
    public void Given_a_drain_line_When_read_Then_its_seconds_are_the_status_drain(string line, int expected) =>
        Assert.Equal(expected, UpdateParse.Status(System.Text.Json.Nodes.JsonNode.Parse($$"""{"lines":["{{line}}"]}""")).DrainSeconds);

    [Fact]
    public void Given_several_drain_lines_and_unrelated_ones_When_read_Then_the_longest_drain_counts_and_other_lines_do_not()
    {
        var lines = """{"lines":["draining (up to 20s)...","✓ stopped (up to 9999s)","→ other: draining (up to 300s)..."]}""";

        Assert.Equal(300, UpdateParse.Status(System.Text.Json.Nodes.JsonNode.Parse(lines)).DrainSeconds);
        Assert.Null(UpdateParse.Status(System.Text.Json.Nodes.JsonNode.Parse("""{"lines":["✓ done"]}""")).DrainSeconds);
    }

    [Fact]
    public void Given_the_receipt_route_answer_When_read_Then_the_steps_not_ok_and_the_post_version_come_from_the_full_receipt()
    {
        var receipt = UpdateParse.ReceiptRoute(System.Text.Json.Nodes.JsonNode.Parse(FullReceipt()))!;

        Assert.Equal(("partial", "act1", "1.0.7"), (receipt.Outcome, receipt.ActionId, receipt.PostVersion));
        var step = Assert.Single(receipt.NotOk);
        Assert.Equal("local_changes_stash", step.Name);
        Assert.Contains("9f1c2ab", step.Detail);
    }

    [Fact]
    public void Given_a_receipt_route_with_only_the_full_receipt_When_read_Then_it_stands_in_for_the_summary()
    {
        var body = """{"receipt":{"outcome":"success","started_at":"a","finished_at":"b","action_id":"x","post_update":{"version":"1.0.8"},"steps":[{"name":"s","ok":true}]}}""";

        var receipt = UpdateParse.ReceiptRoute(System.Text.Json.Nodes.JsonNode.Parse(body))!;

        Assert.Equal(("success", "x", "1.0.8"), (receipt.Outcome, receipt.ActionId, receipt.PostVersion));
        Assert.Empty(receipt.NotOk);
    }

    [Theory]
    [InlineData("local_changes_stash", "parked: 9f1c2ab (untracked file x would be overwritten)", "a local change was set aside: untracked file x would be overwritten, stash 9f1c2ab")]
    [InlineData("local_changes_stash", "parked: 9f1c2ab", "a local change was set aside, stash 9f1c2ab")]
    [InlineData("local_changes_stash", null, "a local change was set aside")]
    [InlineData("web_build", "npm failed", "web build: npm failed")]
    [InlineData("web_build", null, "web build")]
    public void Given_a_step_that_was_not_ok_When_worded_Then_it_says_what_happened(string name, string? detail, string expected) =>
        Assert.Equal(expected, UpdateWording.StepNote(new ReceiptStep(name, detail)));

    // ---- the window follows the announced drain ----

    [Fact]
    public async Task Given_a_short_announced_drain_When_the_gateway_is_away_past_it_Then_the_follow_gives_up_and_names_the_machine_unconfirmed()
    {
        // Given: drain 30 s + 1 s grace = 31 polls of window; the gateway is down for 40
        var down = new HttpRequestException("Connection refused");
        var answers = new List<object> { Status(true, null, "\"→ default: draining (up to 30s)...\"") };
        answers.Add(down);
        var rest = Base().On("GET", "/api/hermes/update/check", Available).On("GET", "/api/actions/hermes-update/status", [.. answers]);
        var rig = await Offered(rest);

        // When
        await rig.Update.ConfirmAsync();

        // Then: 1 answer + 1 poll that found it gone + 31 polls of the window
        Assert.Equal((UpdatePhase.Failed, true), (rig.Update.Flow.Phase, rig.Update.Flow.Unconfirmed));
        Assert.Equal(1 + 1 + 31, rest.Count("GET", "/api/actions/hermes-update/status"));
    }

    [Fact]
    public async Task Given_a_drain_announced_while_the_status_still_answers_When_the_update_runs_past_the_usual_window_Then_the_action_window_grows_too()
    {
        // Given: 60 s drain announced; the status keeps answering "running" for 40 polls (action window is 20)
        var answers = new List<object> { Status(true, null, "\"→ default: draining (up to 60s)...\"") };
        answers.AddRange(Enumerable.Repeat((object)Status(true, null, "\"→ default: draining (up to 60s)...\""), 38));
        answers.Add(Status(false, 0, "\"=== hermes-update completed act1 ===\"", $$""","receipt":{{Summary("success")}}"""));
        var rest = Base().On("GET", "/api/hermes/update/check", Available).On("GET", "/api/actions/hermes-update/status", [.. answers]);
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        Assert.Equal(UpdatePhase.Done, rig.Update.Flow.Phase);
        Assert.Equal(0, rest.Count("GET", "/api/hermes/update/receipt"));
    }

    [Fact]
    public async Task Given_a_drain_announced_late_When_the_update_keeps_running_Then_the_window_counts_from_the_announcement()
    {
        // 15 quiet polls, then the drain line (31 s window), then 20 more polls: 36 in all, past 31 but within 15 + 31
        var drain = Status(true, null, "\"→ default: draining (up to 30s)...\"");
        var answers = Enumerable.Repeat((object)Status(true), 15).Concat(Enumerable.Repeat((object)drain, 21)).Append(Status(false, 0, "\"=== hermes-update completed act1 ===\"", $$""","receipt":{{Summary("success")}}""")).ToArray();
        var rest = Base().On("GET", "/api/hermes/update/check", Available).On("GET", "/api/actions/hermes-update/status", answers);
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        Assert.Equal(UpdatePhase.Done, rig.Update.Flow.Phase);
        Assert.Equal(0, rest.Count("GET", "/api/hermes/update/receipt"));
    }

    // ---- what the receipt and the version say, once the machine answers ----

    [Fact]
    public async Task Given_a_gave_up_follow_When_the_receipt_of_this_run_says_failed_Then_it_shows_that_not_the_no_return_message()
    {
        var down = new HttpRequestException("Connection refused");
        var rest = Base().On("GET", "/api/actions/hermes-update/status", down).On("GET", "/api/hermes/update/receipt", FullReceipt("failed", "1.0.2"));
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        Assert.Equal(UpdatePhase.Failed, rig.Update.Flow.Phase);
        Assert.False(rig.Update.Flow.Unconfirmed);
        Assert.StartsWith(UpdateWording.UpdateFailed, rig.Update.Flow.Error);
        Assert.Contains("A local change was set aside", rig.Update.Flow.Error);
    }

    [Fact]
    public async Task Given_a_gave_up_follow_When_the_receipt_is_a_partial_that_changed_nothing_Then_it_is_failed_not_updated()
    {
        var down = new HttpRequestException("Connection refused");
        var rest = Base().On("GET", "/api/actions/hermes-update/status", down).On("GET", "/api/hermes/update/receipt", FullReceipt("partial", "1.0.2"));
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        Assert.Equal(UpdatePhase.Failed, rig.Update.Flow.Phase);
        Assert.StartsWith(UpdateWording.UpdateFailed, rig.Update.Flow.Error);
    }

    [Fact]
    public async Task Given_a_receipt_of_another_run_When_the_follow_gave_up_Then_it_proves_nothing_and_the_failure_stays_unconfirmed()
    {
        var down = new HttpRequestException("Connection refused");
        var rest = Base().On("GET", "/api/hermes/update/check", Available).On("GET", "/api/actions/hermes-update/status", down)
            .On("GET", "/api/hermes/update/receipt", FullReceipt("success", "1.0.7", "someone-else"));
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        Assert.Equal((UpdatePhase.Failed, UpdateWording.NoReturn, true), (rig.Update.Flow.Phase, rig.Update.Flow.Error, rig.Update.Flow.Unconfirmed));
    }

    [Theory]
    [InlineData("2099-01-01T00:00:00Z", true)]
    [InlineData("2001-01-01T00:00:00Z", false)]
    public async Task Given_a_receipt_with_no_action_id_When_the_follow_gave_up_Then_only_one_that_started_after_ours_counts(string startedAt, bool proves)
    {
        var down = new HttpRequestException("Connection refused");
        var anonymous = $$"""{"receipt":{"outcome":"success","started_at":"{{startedAt}}","finished_at":"2099-01-01T00:10:00Z","post_update":{"version":"1.0.7"},"steps":[]} }""";
        var rest = Base().On("GET", "/api/hermes/update/check", Available).On("GET", "/api/actions/hermes-update/status", down).On("GET", "/api/hermes/update/receipt", anonymous);
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        Assert.Equal(proves ? UpdatePhase.Done : UpdatePhase.Failed, rig.Update.Flow.Phase);
    }

    [Fact]
    public async Task Given_an_unconfirmed_failure_When_dismissed_Then_a_later_reconnect_does_not_bring_it_back()
    {
        var down = new HttpRequestException("Connection refused");
        var rest = Base().On("GET", "/api/hermes/update/check", Available, Available, Current).On("GET", "/api/actions/hermes-update/status", down)
            .On("GET", "/api/hermes/update/receipt", down, FullReceipt());
        var rig = await Offered(rest);
        await rig.Update.ConfirmAsync();
        rig.Update.Dismiss();

        rig.Client = new HermesUpdateClient(rest);
        rig.Update.Observe();
        await WaitAsync(() => rest.Count("GET", "/api/hermes/update/check") == 3);
        await Task.Delay(50);

        Assert.Equal(UpdatePhase.None, rig.Update.Flow.Phase);
    }

    [Fact]
    public async Task Given_a_failure_that_was_not_the_machine_going_away_When_the_machine_reconnects_Then_it_is_left_alone()
    {
        // A refused start is a real failure: a later check showing a newer version must not turn it into a success.
        var rest = Base().On("POST", "/api/hermes/update", """{"ok":false,"message":"Managed by a package"}""").On("GET", "/api/hermes/update/check", Available, Current);
        var rig = await Offered(rest);
        await rig.Update.ConfirmAsync();

        await rig.Update.CheckAsync(force: true);

        Assert.Equal(UpdatePhase.Failed, rig.Update.Flow.Phase);
    }

    // ---- the log ----

    [Fact]
    public async Task Given_an_update_When_it_runs_Then_the_log_has_start_wait_escalate_give_up_and_receipt_lines_without_titles()
    {
        // Given
        var lines = new System.Collections.Concurrent.ConcurrentQueue<UpdateLog.Line>();
        var previous = UpdateLog.Sink;
        UpdateLog.Sink = lines.Enqueue;
        try
        {
            var rest = Waiting().On("POST", "/api/hermes/update", Started, """{"ok":true,"already_running":true,"forced":true,"action_id":"act1"}""")
                .On("GET", "/api/hermes/update/receipt", FullReceipt());
            var step = 0;
            var rig = await Offered(rest, id: "log-1", onDelay: u =>
            {
                if (u.Flow.Waiting && ++step == 1) { u.RequestForce(); return u.ForceAsync(); }
                return Task.CompletedTask;
            });

            // When
            await rig.Update.ConfirmAsync();

            // Then
            var mine = lines.Where(l => l.Machine == "log-1").Select(l => $"{l.Event} {l.Detail}").ToList();
            Assert.Contains(mine, l => l.StartsWith("confirm from=1.0.2"));
            Assert.Contains(mine, l => l == "start ok=True already_running=False action=act1");
            Assert.Contains(mine, l => l == "flow Updating waiting count=3 kinds=chat,delegation,cron");
            Assert.Contains(mine, l => l == "escalate sent");
            Assert.Contains(mine, l => l == "escalate ok=True");
            Assert.Contains(mine, l => l.StartsWith("ended exit=0 outcome=success"));
            Assert.Contains(mine, l => l == "flow Done version=1.0.7");
            Assert.DoesNotContain(mine, l => l.Contains("Weekly report") || l.Contains("scan the inbox"));
        }
        finally { UpdateLog.Sink = previous; }
    }

    [Fact]
    public async Task Given_a_follow_that_gives_up_and_a_partial_receipt_When_logged_Then_the_lines_name_the_drain_the_give_up_and_the_steps_not_ok()
    {
        var lines = new System.Collections.Concurrent.ConcurrentQueue<UpdateLog.Line>();
        var previous = UpdateLog.Sink;
        UpdateLog.Sink = lines.Enqueue;
        try
        {
            var down = new HttpRequestException("Connection refused");
            var rest = Base().On("GET", "/api/hermes/update/check", Available, Available, Current)
                .On("GET", "/api/actions/hermes-update/status", Status(true, null, "\"→ default: draining (up to 3s)...\""), down)
                .On("GET", "/api/hermes/update/receipt", down, FullReceipt());
            var rig = await Offered(rest, id: "log-2");

            await rig.Update.ConfirmAsync();
            rig.Client = new HermesUpdateClient(rest);
            rig.Update.Observe();
            await WaitAsync(() => rig.Update.Flow.Phase == UpdatePhase.Done);

            var mine = lines.Where(l => l.Machine == "log-2").Select(l => $"{l.Event} {l.Detail}").ToList();
            Assert.Contains(mine, l => l.StartsWith("drain up_to=3s window=20s"));
            Assert.Contains(mine, l => l.StartsWith("gave_up after="));
            Assert.Contains(mine, l => l == "flow Failed unconfirmed reason=" + UpdateWording.NoReturn);
            Assert.Contains(mine, l => l.StartsWith("resolve receipt=partial post=1.0.7 proves=True"));
            Assert.Contains(mine, l => l == "receipt outcome=partial post=1.0.7 steps_not_ok=local_changes_stash");
            Assert.Contains(mine, l => l == "flow Done version=1.0.7 warnings");
        }
        finally { UpdateLog.Sink = previous; }
    }

    [Fact]
    public async Task Given_a_cancel_pressed_When_logged_Then_the_cancel_and_its_refusal_are_in_the_log()
    {
        var lines = new System.Collections.Concurrent.ConcurrentQueue<UpdateLog.Line>();
        var previous = UpdateLog.Sink;
        UpdateLog.Sink = lines.Enqueue;
        try
        {
            var rest = Waiting().On("POST", "/api/hermes/update/cancel", new GatewayRpcException("POST …/cancel", 409, "no longer be cancelled safely"));
            var pressed = false;
            var rig = await Offered(rest, id: "log-3", onDelay: u => { if (!u.Flow.Waiting || pressed) return Task.CompletedTask; pressed = true; return u.CancelAsync(); });

            await rig.Update.ConfirmAsync();

            var mine = lines.Where(l => l.Machine == "log-3").Select(l => $"{l.Event} {l.Detail}").ToList();
            Assert.Contains(mine, l => l == "cancel pressed");
            Assert.Contains(mine, l => l == "cancel refused (already applying)");
        }
        finally { UpdateLog.Sink = previous; }
    }

    // ---- what does not count as proof ----

    private static ScriptedRest GaveUp(string receipt, string checkAtGiveUp) => Base()
        .On("GET", "/api/hermes/update/check", Available, checkAtGiveUp, checkAtGiveUp)
        .On("GET", "/api/actions/hermes-update/status", new HttpRequestException("Connection refused"))
        .On("GET", "/api/hermes/update/receipt", receipt);

    [Fact]
    public async Task Given_a_receipt_that_has_not_finished_When_the_follow_gave_up_Then_it_proves_nothing()
    {
        var rest = GaveUp(FullReceipt(finished: ""), Available);
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        Assert.Equal((UpdatePhase.Failed, true), (rig.Update.Flow.Phase, rig.Update.Flow.Unconfirmed));
    }

    [Fact]
    public async Task Given_no_receipt_and_a_machine_still_on_the_version_it_had_When_the_follow_gave_up_Then_nothing_is_concluded()
    {
        var rest = GaveUp("""{"detail":"none"}""", """{"current_version":"1.0.2","behind":0,"update_available":false,"can_apply":true}""");
        rest.On("GET", "/api/hermes/update/receipt", new GatewayRpcException("GET /api/hermes/update/receipt", 404, "Not Found"));
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        Assert.Equal((UpdatePhase.Failed, true), (rig.Update.Flow.Phase, rig.Update.Flow.Unconfirmed));
    }

    [Fact]
    public async Task Given_no_receipt_and_a_machine_on_another_version_that_is_still_behind_When_the_follow_gave_up_Then_nothing_is_concluded()
    {
        var rest = GaveUp("""{"detail":"none"}""", """{"current_version":"1.0.5","behind":2,"update_available":true,"can_apply":true,"source_version":"1.0.7"}""");
        rest.On("GET", "/api/hermes/update/receipt", new GatewayRpcException("GET /api/hermes/update/receipt", 404, "Not Found"));
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        Assert.Equal((UpdatePhase.Failed, true), (rig.Update.Flow.Phase, rig.Update.Flow.Unconfirmed));
    }

    [Fact]
    public async Task Given_a_partial_end_with_exit_zero_When_the_full_receipt_is_another_runs_Then_its_steps_are_not_credited_to_this_one()
    {
        var rest = Base()
            .On("GET", "/api/actions/hermes-update/status", Status(false, 0, "\"=== hermes-update completed act1 ===\"", $$""","receipt":{{Summary("partial")}}"""))
            .On("GET", "/api/hermes/update/receipt", FullReceipt(action: "someone-else"));
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        Assert.Equal(UpdatePhase.Done, rig.Update.Flow.Phase);
        Assert.True(rig.Update.Flow.Warnings);
        Assert.Null(rig.Update.Flow.Note);
    }

    [Fact]
    public async Task Given_a_wait_that_ends_after_Update_now_When_the_update_carries_on_Then_forcing_and_the_confirmation_are_gone_from_then_on()
    {
        var rest = Base().On("GET", "/api/actions/hermes-update/status", Status(true, null, "", ThreeUnits), Status(true, null, "", ThreeUnits),
                Status(true, null, "\"→ pulling\""), Status(false, 0, "\"=== hermes-update completed act1 ===\"", $$""","receipt":{{Summary("success")}}"""))
            .On("POST", "/api/hermes/update", Started, """{"ok":true,"already_running":true,"forced":true,"action_id":"act1"}""");
        var step = 0;
        var rig = await Offered(rest, onDelay: u =>
        {
            if (u.Flow.Waiting && ++step == 1) { u.RequestForce(); return u.ForceAsync(); }
            return Task.CompletedTask;
        });

        await rig.Update.ConfirmAsync();

        var after = rig.Flows.SkipWhile(f => f.Progress != "→ pulling").First();
        Assert.False(after.Forcing);
        Assert.False(after.ConfirmingForce);
        Assert.False(after.Waiting);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Given_an_update_that_ended_mid_escalate_When_the_next_one_starts_Then_it_starts_clean(bool forced)
    {
        // Given: run 1 asks (and maybe forces), then the machine is gone and the follow gives up
        var down = new HttpRequestException("Connection refused");
        var first = Base().On("GET", "/api/hermes/update/check", Available)
            .On("GET", "/api/actions/hermes-update/status", Status(true, null, "", ThreeUnits), Status(true, null, "", ThreeUnits), down)
            .On("POST", "/api/hermes/update", Started, """{"ok":true,"already_running":true,"forced":true,"action_id":"act1"}""");
        var step = 0;
        var rig = await Offered(first, onDelay: u =>
        {
            if (!u.Flow.Waiting || ++step != 1) return Task.CompletedTask;
            u.RequestForce();
            return forced ? u.ForceAsync() : Task.CompletedTask;
        });
        await rig.Update.ConfirmAsync();
        Assert.True(rig.Update.Flow.Unconfirmed);
        rig.Update.Dismiss();
        rig.Update.RequestUpdate();
        rig.Flows.Clear();

        // When: the next update waits again
        rig.Client = new HermesUpdateClient(Waiting().On("GET", "/api/hermes/update/check", Available));
        await rig.Update.ConfirmAsync();

        // Then
        var wait = rig.Flows.First(f => f.Waiting);
        Assert.False(wait.Forcing);
        Assert.False(wait.ConfirmingForce);
    }

    [Theory]
    [InlineData(true, false, false, true)]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, true, false)]
    [InlineData(false, false, false, false)]
    public void Given_a_flow_When_asked_if_the_wait_can_be_cut_short_Then_only_a_waiting_idle_one_can(bool waiting, bool forcing, bool cancelling, bool expected) =>
        Assert.Equal(expected, new UpdateFlowState(UpdatePhase.Updating, WaitingForIdle: waiting, Forcing: forcing, Cancelling: cancelling).CanForce);

    [Fact]
    public void Given_a_unit_held_on_an_answer_When_the_tooltip_lists_it_Then_it_says_so()
    {
        var flow = new UpdateFlowState(UpdatePhase.Updating, Running: 1, WaitingForIdle: true,
            Units: [new ActiveWorkUnit("chat", "Plan trip", null, true), new ActiveWorkUnit("cron", "Digest", null, false)]);

        Assert.Equal("Update waiting on 1 active task\nPlan trip (Active chat, needs your answer)\nDigest (Scheduled task)", UpdateWording.WaitTooltip(flow));
    }

    [Theory]
    [InlineData(1, "This interrupts 1 running task so the backend can restart immediately.")]
    [InlineData(3, "This interrupts 3 running tasks so the backend can restart immediately.")]
    public void Given_a_count_When_the_force_confirmation_is_worded_Then_it_matches_hermes_desktop(int count, string expected) =>
        Assert.Equal(expected, UpdateWording.ForceConfirmBody(count));

    [Fact]
    public void Given_a_stash_step_with_only_the_prefix_When_worded_Then_it_says_a_change_was_set_aside_without_a_ref() =>
        Assert.Equal("a local change was set aside", UpdateWording.StepNote(new ReceiptStep("local_changes_stash", "parked:")));

    [Fact]
    public void Given_a_summary_without_a_post_version_When_the_full_receipt_has_one_Then_it_is_taken_from_the_full_receipt()
    {
        var body = """{"summary":{"outcome":"success","started_at":"a","finished_at":"b","action_id":"x"},"receipt":{"post_update":{"version":"1.0.8"},"steps":[]}}""";

        var receipt = UpdateParse.ReceiptRoute(System.Text.Json.Nodes.JsonNode.Parse(body))!;

        Assert.Equal("1.0.8", receipt.PostVersion);
        Assert.Equal("x", receipt.ActionId);
    }

    [Fact]
    public void Given_a_file_sink_When_lines_are_written_Then_one_line_each_with_the_machine_and_no_newlines_inside_and_it_rolls_over_when_big()
    {
        var path = Path.Combine(Path.GetTempPath(), $"mercury-updatelog-{Guid.NewGuid():N}", "update.log");
        try
        {
            var sink = UpdateLog.FileSink(path, maxBytes: 400);

            sink(new UpdateLog.Line(DateTimeOffset.Now, "m9", "flow", "Done\nversion=1"));
            sink(new UpdateLog.Line(DateTimeOffset.Now, "m9", "start", null));

            var text = File.ReadAllText(path);
            Assert.Contains("machine=m9 flow Done version=1\n", text);
            Assert.Contains("machine=m9 start\n", text);
            Assert.False(File.Exists(path + ".1"));

            for (var i = 0; i < 6; i++) sink(new UpdateLog.Line(DateTimeOffset.Now, "m9", "padding", new string('x', 100)));

            Assert.True(File.Exists(path + ".1"));
            Assert.True(new FileInfo(path).Length <= 400 + 200);
        }
        finally { try { Directory.Delete(Path.GetDirectoryName(path)!, true); } catch (IOException) { } }
    }
}
