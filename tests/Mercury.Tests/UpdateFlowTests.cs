using System.Text.Json.Nodes;
using Mercury.Core.Gateway;
using Mercury.Core.Updates;

namespace Mercury.Tests;

public class MachineUpdateTests
{
    private const string Available = """{"current_version":"1.0.3","behind":2,"update_available":true,"can_apply":true,"source_version":"1.0.4","channel":"stable"}""";
    private const string Current = """{"current_version":"1.0.4","behind":0,"update_available":false,"can_apply":true,"channel":"stable"}""";
    private const string NoWork = """{"active_work":[],"count":0}""";
    private const string Started = """{"ok":true,"pid":7,"name":"hermes-update","action_id":"act1"}""";

    private static readonly UpdateTimings Fast = new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(5));

    private static string Work(params string[] kinds) =>
        $$"""{"active_work":[{{string.Join(",", kinds.Select(k => $$"""{"kind":"{{k}}","title":"t"}"""))}}],"count":{{kinds.Length}}}""";

    private static string Status(bool running, int? exit = null, string lines = "", string extra = "") =>
        $$"""{"name":"hermes-update","running":{{(running ? "true" : "false")}},"exit_code":{{(exit?.ToString() ?? "null")}},"action_id":"act1","lines":[{{lines}}]{{extra}}}""";

    private static string Receipt(string outcome, string action = "act1", string extra = "") =>
        $$"""{"outcome":"{{outcome}}","started_at":"2026-12-19T10:00:00Z","finished_at":"2026-12-19T10:03:00Z","action_id":"{{action}}","post_version":"1.0.4+0.gabc"{{extra}}}""";

    private sealed class Rig
    {
        public required MachineUpdate Update;
        public required ScriptedRest Rest;
        public readonly List<UpdatePhase> Phases = [];
        public readonly List<UpdateFlowState> Flows = [];
        public HermesUpdateClient? Client;
    }

    private static Rig Make(ScriptedRest rest, Func<MachineUpdate, TimeSpan, CancellationToken, Task>? onDelay = null, UpdateTimings? timings = null)
    {
        var rig = new Rig { Rest = rest, Client = new HermesUpdateClient(rest), Update = null! };
        MachineUpdate? update = null;
        update = new MachineUpdate("m1", "Studio", () => rig.Client,
            (span, ct) => { ct.ThrowIfCancellationRequested(); return onDelay is null ? Task.CompletedTask : onDelay(update!, span, ct); }, timings ?? Fast);
        rig.Update = update;
        update.Changed += () =>
        {
            var flow = update.Flow;
            if (rig.Phases.Count == 0 || rig.Phases[^1] != flow.Phase) rig.Phases.Add(flow.Phase);
            if (rig.Flows.Count == 0 || rig.Flows[^1] != flow) rig.Flows.Add(flow);
        };
        return rig;
    }

    private static async Task<Rig> Offered(ScriptedRest rest, Func<MachineUpdate, TimeSpan, CancellationToken, Task>? onDelay = null, UpdateTimings? timings = null)
    {
        var rig = Make(rest, onDelay, timings);
        await rig.Update.CheckAsync();
        rig.Update.RequestUpdate();
        Assert.Equal(UpdatePhase.Confirm, rig.Update.Flow.Phase);
        return rig;
    }

    private static ScriptedRest Base() => new ScriptedRest()
        .On("GET", "/api/hermes/update/check", Available, Current)
        .On("GET", "/api/hermes/update/active-work", NoWork)
        .On("POST", "/api/hermes/update", Started)
        .On("GET", "/api/actions/hermes-update/status", Status(false, 0));

    // ---- the version, read when the machine connects ----

    [Fact]
    public async Task Given_a_machine_When_it_connects_and_reconnects_Then_each_new_client_is_checked_once_and_nothing_runs_on_a_timer()
    {
        // Given
        var rest = new ScriptedRest().On("GET", "/api/hermes/update/check", Current);
        var rig = Make(rest);
        rig.Client = null;

        // When
        rig.Update.Observe();
        rig.Client = new HermesUpdateClient(rest);
        rig.Update.Observe();
        rig.Update.Observe();
        await WaitAsync(() => rig.Update.Version.State == VersionState.UpToDate);
        rig.Client = null; // the machine dropped
        rig.Update.Observe();
        rig.Client = new HermesUpdateClient(rest); // and came back with a fresh channel
        rig.Update.Observe();
        await WaitAsync(() => rest.Count("GET", "/api/hermes/update/check") == 2);

        // Then
        Assert.Equal(2, rest.Count("GET", "/api/hermes/update/check"));
        Assert.Equal(VersionState.UpToDate, rig.Update.Version.State);
    }

    [Fact]
    public async Task Given_a_check_in_flight_When_read_Then_the_state_is_checking_and_keeps_the_version_already_known()
    {
        // Given
        var rest = new ScriptedRest().On("GET", "/api/hermes/update/check", Available, Current);
        var rig = Make(rest);
        await rig.Update.CheckAsync();
        var states = new List<VersionState>();
        rig.Update.Changed += () => states.Add(rig.Update.Version.State);

        // When
        await rig.Update.CheckAsync();

        // Then
        Assert.Equal([VersionState.Checking, VersionState.UpToDate], states);
    }

    [Fact]
    public async Task Given_two_checks_When_the_older_one_answers_last_Then_the_newer_answer_stays()
    {
        // Given
        var older = new TaskCompletionSource<JsonNode?>();
        var calls = 0;
        var rest = new SlowCheckRest(() => ++calls == 1 ? older.Task : Task.FromResult<JsonNode?>(JsonNode.Parse(Current)));
        var rig = Make(new ScriptedRest());
        rig.Client = new HermesUpdateClient(rest);

        // When
        var first = rig.Update.CheckAsync();
        await rig.Update.CheckAsync();
        older.SetResult(JsonNode.Parse(Available));
        await first;

        // Then
        Assert.Equal(VersionState.UpToDate, rig.Update.Version.State);
    }

    private sealed class SlowCheckRest(Func<Task<JsonNode?>> check) : IRestClient
    {
        public async Task<RestResponse> GetAsync(string path, string? profileHome, string? etag = null, CancellationToken ct = default) =>
            new(await check().ConfigureAwait(false), null, false);

        public Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, string? profileHome, CancellationToken ct = default) =>
            throw new InvalidOperationException("a check never writes");

        public void Dispose() { }
    }

    [Fact]
    public async Task Given_a_gateway_without_the_update_routes_When_checked_Then_the_machine_is_too_old_with_the_version_from_its_status()
    {
        // Given
        var rest = new ScriptedRest().On("GET", "/api/status", """{"version":"0.9.2"}""");
        var rig = Make(rest);

        // When
        await rig.Update.CheckAsync();

        // Then
        Assert.Equal(VersionState.TooOld, rig.Update.Version.State);
        Assert.Equal("0.9.2", rig.Update.Version.Current);
        Assert.Equal("Hermes on Studio is too old for updating from Mercury; update to ≥ 1.0.0", rig.Update.Version.Tooltip("Studio"));
        Assert.All(rest.Calls, c => Assert.Equal("GET", c.Method));
    }

    [Fact]
    public async Task Given_an_unreachable_machine_When_checked_Then_it_failed_with_a_reason_and_never_reads_as_up_to_date()
    {
        var rest = new ScriptedRest()
            .On("GET", "/api/hermes/update/check", new HttpRequestException("Connection refused"))
            .On("GET", "/api/status", new HttpRequestException("Connection refused"));
        var rig = Make(rest);

        await rig.Update.CheckAsync();

        Assert.Equal(VersionState.Failed, rig.Update.Version.State);
        Assert.Equal("Connection refused", rig.Update.Version.Reason);
    }

    [Fact]
    public async Task Given_a_refused_token_When_checked_Then_it_failed_as_sign_in_refused_without_asking_the_status_route()
    {
        var rest = new ScriptedRest().On("GET", "/api/hermes/update/check", new GatewayAuthException("refused"));
        var rig = Make(rest);

        await rig.Update.CheckAsync();

        Assert.Equal("sign-in refused", rig.Update.Version.Reason);
        Assert.Single(rest.Calls);
    }

    // ---- asking to update ----

    [Fact]
    public async Task Given_an_up_to_date_machine_When_the_update_is_requested_Then_nothing_is_asked()
    {
        var rig = Make(new ScriptedRest().On("GET", "/api/hermes/update/check", Current));
        await rig.Update.CheckAsync();

        rig.Update.RequestUpdate();

        Assert.Equal(UpdatePhase.None, rig.Update.Flow.Phase);
    }

    [Fact]
    public async Task Given_the_confirm_card_When_dismissed_Then_the_flow_is_idle_and_nothing_reached_the_gateway()
    {
        var rest = Base();
        var rig = await Offered(rest);

        rig.Update.Dismiss();
        await rig.Update.ConfirmAsync();

        Assert.Equal(UpdatePhase.None, rig.Update.Flow.Phase);
        Assert.Equal(0, rest.Count("POST", "/api/hermes/update"));
        Assert.Equal(0, rest.Count("GET", "/api/hermes/update/active-work"));
    }

    // ---- the flow ----

    [Fact]
    public async Task Given_running_chats_When_the_update_is_confirmed_Then_it_waits_for_them_before_starting_and_never_before()
    {
        // Given
        var rest = Base().On("GET", "/api/hermes/update/active-work", Work("chat", "chat", "chat"), Work("chat"), NoWork);
        var rig = await Offered(rest);

        // When
        await rig.Update.ConfirmAsync();

        // Then: three asks (3 chats, 1 chat, none), then the one start, in that order
        var routes = rest.Routes.SkipWhile(r => !r.EndsWith("active-work")).ToList();
        Assert.Equal(["GET /api/hermes/update/active-work", "GET /api/hermes/update/active-work", "GET /api/hermes/update/active-work", "POST /api/hermes/update"], routes.Take(4));
        Assert.Contains(rig.Flows, f => f is { Phase: UpdatePhase.WaitingForChats, Running: 3, RunningAreChats: true });
        Assert.Contains(rig.Flows, f => f is { Phase: UpdatePhase.WaitingForChats, Running: 1 });
        Assert.Equal(1, rest.Count("POST", "/api/hermes/update"));
        Assert.Equal(UpdatePhase.Done, rig.Update.Flow.Phase);
    }

    [Fact]
    public async Task Given_a_scheduled_task_among_the_running_work_When_waiting_Then_it_counts_tasks_not_chats()
    {
        var rest = Base().On("GET", "/api/hermes/update/active-work", Work("chat", "cron"), NoWork);
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        Assert.Contains(rig.Flows, f => f is { Phase: UpdatePhase.WaitingForChats, Running: 2, RunningAreChats: false });
    }

    [Fact]
    public async Task Given_an_update_that_restarts_the_gateway_When_followed_Then_the_dropped_status_reads_as_reconnecting_not_failed_and_ends_done_with_the_new_version()
    {
        // Given
        var down = new HttpRequestException("Connection refused");
        var rest = Base()
            .On("GET", "/api/actions/hermes-update/status",
                Status(true, null, "\"→ Resolving Python dependencies\""), Status(true, null, "\"✓ Code updated!\""), down, down,
                Status(false, 0, "\"=== hermes-update completed act1 ===\"", $$""","receipt":{{Receipt("success")}}"""))
            .On("GET", "/api/hermes/update/check", Available, Current);
        var rig = await Offered(rest);

        // When
        await rig.Update.ConfirmAsync();

        // Then
        Assert.Equal([UpdatePhase.None, UpdatePhase.Confirm, UpdatePhase.WaitingForChats, UpdatePhase.Updating, UpdatePhase.Reconnecting, UpdatePhase.Updating, UpdatePhase.Done], rig.Phases);
        Assert.Contains(rig.Flows, f => f.Phase == UpdatePhase.Updating && f.Progress == "→ Resolving Python dependencies");
        Assert.Contains(rig.Flows, f => f is { Phase: UpdatePhase.Reconnecting, Progress: UpdateWording.Restarting });
        Assert.DoesNotContain(rig.Flows, f => f.Phase == UpdatePhase.Failed);
        Assert.Equal("1.0.4+0", rig.Update.Flow.Version);
        // the version is read again, forced, once the update ended
        Assert.Equal(VersionState.UpToDate, rig.Update.Version.State);
        Assert.Contains(rest.Calls, c => c.Path == "/api/hermes/update/check?force=true");
    }

    [Fact]
    public async Task Given_an_update_When_followed_Then_the_status_is_asked_for_this_actions_id()
    {
        var rest = Base();
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        Assert.Contains(rest.Calls, c => c.Path == "/api/actions/hermes-update/status?lines=200&action_id=act1");
    }

    [Fact]
    public async Task Given_the_machine_is_reconnecting_When_the_update_checks_are_observed_Then_no_check_runs_until_the_update_is_over()
    {
        // Given: the update is mid-restart (status unreachable twice), and the pool reports a fresh client meanwhile
        var down = new HttpRequestException("down");
        var rest = Base().On("GET", "/api/actions/hermes-update/status", Status(true), down, down, Status(false, 0));
        Rig? rig = null;
        rig = await Offered(rest, (u, _, _) =>
        {
            if (u.Flow.Phase == UpdatePhase.Reconnecting) { rig!.Client = new HermesUpdateClient(rest); u.Observe(); }
            return Task.CompletedTask;
        });
        var checksBefore = rest.Count("GET", "/api/hermes/update/check");

        // When
        await rig.Update.ConfirmAsync();

        // Then: only the one forced re-read after the update, none from the reconnect during it
        Assert.Equal(checksBefore + 1, rest.Count("GET", "/api/hermes/update/check"));
        Assert.Contains(rest.Calls, c => c.Path == "/api/hermes/update/check?force=true");
    }

    [Fact]
    public async Task Given_a_status_that_waits_for_idle_When_followed_Then_the_wait_shows_with_its_count_and_a_cancel()
    {
        var rest = Base().On("GET", "/api/actions/hermes-update/status",
            Status(true, null, "\"⏳ Waiting up to 600s for in-flight turns\"", ""","waiting_for_idle":true,"can_cancel":true,"wait_remaining_s":590,"active_work":[{"kind":"chat"},{"kind":"chat"}]"""),
            Status(false, 0));
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        var waiting = rig.Flows.First(f => f.WaitingForIdle);
        Assert.Equal((2, true, true, 590, true), (waiting.Running, waiting.RunningAreChats, waiting.CanCancel, waiting.WaitRemainingSeconds, waiting.Waiting));
        Assert.Null(waiting.Progress);
    }

    [Fact]
    public async Task Given_Cancel_while_waiting_for_chats_When_pressed_Then_nothing_is_started_and_the_gateways_cancel_route_is_not_used()
    {
        // Given
        var rest = Base().On("GET", "/api/hermes/update/active-work", Work("chat"));
        var rig = await Offered(rest, (u, _, _) => u.CancelAsync());

        // When
        await rig.Update.ConfirmAsync();

        // Then
        Assert.Equal(UpdatePhase.Cancelled, rig.Update.Flow.Phase);
        Assert.Equal(0, rest.Count("POST", "/api/hermes/update"));
        Assert.Equal(0, rest.Count("POST", "/api/hermes/update/cancel"));
    }

    [Fact]
    public async Task Given_a_started_update_When_Cancel_is_pressed_Then_the_cancel_route_gets_the_action_id_and_the_flow_ends_cancelled()
    {
        // Given
        var rest = Base()
            .On("POST", "/api/hermes/update/cancel", """{"ok":true,"cancelled":true,"pending_exit":false}""")
            .On("GET", "/api/actions/hermes-update/status",
                Status(true, null, "", ""","waiting_for_idle":true,"can_cancel":true"""), Status(false, 1, "", ""","cancelled":true"""));
        var presses = 0;
        var rig = await Offered(rest, async (u, _, _) => { if (u.Flow.CanCancel && presses++ == 0) await u.CancelAsync(); });

        // When
        await rig.Update.ConfirmAsync();

        // Then
        Assert.Equal(UpdatePhase.Cancelled, rig.Update.Flow.Phase);
        Assert.Equal(("POST", "/api/hermes/update/cancel", """{"action_id":"act1"}"""), rest.Calls.Single(c => c.Path.EndsWith("/cancel")));
        Assert.Contains(rig.Flows, f => f.Cancelling);
        Assert.Equal(1, rest.Count("POST", "/api/hermes/update/cancel"));
    }

    [Fact]
    public async Task Given_an_update_past_the_point_of_no_return_When_Cancel_is_refused_Then_it_says_so_and_the_update_carries_on_to_done()
    {
        // Given
        var rest = Base()
            .On("POST", "/api/hermes/update/cancel", new GatewayRpcException("POST /api/hermes/update/cancel", 409, "Update has already begun modifying files and can no longer be cancelled safely."))
            .On("GET", "/api/actions/hermes-update/status", Status(true, null, "", ""","can_cancel":true"""), Status(true), Status(false, 0));
        var presses = 0;
        var rig = await Offered(rest, async (u, _, _) => { if (u.Flow.CanCancel && presses++ == 0) await u.CancelAsync(); });

        // When
        await rig.Update.ConfirmAsync();

        // Then
        Assert.Equal(UpdatePhase.Done, rig.Update.Flow.Phase);
        Assert.Contains(rig.Flows, f => f.Error == UpdateWording.CancelUnavailable);
        Assert.Contains(rig.Flows, f => f is { Phase: UpdatePhase.Updating, CanCancel: false, Cancelling: false });
    }

    [Fact]
    public async Task Given_the_gateway_refuses_to_start_When_confirmed_Then_it_failed_with_its_message_and_the_command_to_run_by_hand()
    {
        var rest = Base().On("POST", "/api/hermes/update", """{"ok":false,"pid":null,"name":"hermes-update","error":"update_not_in_place","message":"Hermes runs from a package.","update_command":"pkg upgrade hermes-agent"}""");
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        Assert.Equal((UpdatePhase.Failed, "Hermes runs from a package.", "pkg upgrade hermes-agent"), (rig.Update.Flow.Phase, rig.Update.Flow.Error, rig.Update.Flow.Command));
        Assert.Equal(0, rest.Count("GET", "/api/actions/hermes-update/status"));
    }

    [Fact]
    public async Task Given_a_refusal_with_no_command_When_confirmed_Then_only_the_message_shows()
    {
        var rest = Base().On("POST", "/api/hermes/update", """{"ok":false,"error":"commit-build","message":"Updated with the app.","update_command":""}""");
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        Assert.Null(rig.Update.Flow.Command);
        Assert.Equal("Updated with the app.", rig.Update.Flow.Error);
    }

    [Fact]
    public async Task Given_an_update_already_running_When_confirmed_Then_it_follows_that_one()
    {
        var rest = Base().On("POST", "/api/hermes/update", """{"ok":true,"pid":9,"name":"hermes-update","already_running":true,"action_id":"act1"}""");
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        Assert.Equal(UpdatePhase.Done, rig.Update.Flow.Phase);
        Assert.Equal(1, rest.Count("POST", "/api/hermes/update"));
    }

    [Fact]
    public async Task Given_a_nonzero_exit_When_the_update_ends_Then_it_failed_without_an_owed_line_when_nothing_is_owed()
    {
        var rest = Base().On("GET", "/api/actions/hermes-update/status", Status(true), Status(false, 1, "\"error: dirty tree\""));
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        Assert.Equal((UpdatePhase.Failed, UpdateWording.UpdateFailed), (rig.Update.Flow.Phase, rig.Update.Flow.Error));
    }

    [Fact]
    public async Task Given_a_committed_update_that_owes_steps_When_it_ends_Then_done_names_what_is_owed()
    {
        var rest = Base().On("GET", "/api/actions/hermes-update/status",
            Status(false, 0, "", $$""","receipt":{{Receipt("success", extra: ""","followups":[{"step":"plugins","reason":"r"}],"user_action":{"step":"stash","reason":"Restore your stash."}""")}}"""));
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        Assert.Equal(UpdatePhase.Done, rig.Update.Flow.Phase);
        Assert.Equal("Updated, but still owed: plugins. Re-run `hermes update` on the machine to finish them. Restore your stash.", rig.Update.Flow.Note);
    }

    [Fact]
    public async Task Given_a_receipt_of_another_action_When_the_update_ends_Then_its_owed_steps_are_not_credited_to_this_one()
    {
        var rest = Base().On("GET", "/api/actions/hermes-update/status",
            Status(false, 0, "", $$""","receipt":{{Receipt("success", action: "other", extra: ""","followups":[{"step":"plugins","reason":"r"}]""")}}"""));
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        Assert.Null(rig.Update.Flow.Note);
    }

    [Fact]
    public async Task Given_a_partial_receipt_proving_the_run_When_the_process_is_gone_Then_it_failed_naming_the_owed_steps()
    {
        var rest = Base().On("GET", "/api/actions/hermes-update/status",
            Status(false, null, "", $$""","receipt":{{Receipt("partial", extra: ""","followups":[{"step":"web build","reason":"r"}]""")}}"""));
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        Assert.Equal(UpdatePhase.Failed, rig.Update.Flow.Phase);
        Assert.Equal("Hermes update failed. Updated, but still owed: web build. Re-run `hermes update` on the machine to finish them.", rig.Update.Flow.Error);
    }

    [Fact]
    public async Task Given_a_success_receipt_of_this_action_When_the_exit_code_is_lost_Then_the_receipt_proves_it_done()
    {
        var rest = Base().On("GET", "/api/actions/hermes-update/status", Status(false, null, "", $$""","receipt":{{Receipt("success")}}"""));
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        Assert.Equal(UpdatePhase.Done, rig.Update.Flow.Phase);
    }

    [Fact]
    public async Task Given_only_an_older_runs_receipt_and_no_exit_When_followed_Then_it_proves_nothing_and_ends_without_a_return_after_the_deadline()
    {
        // Given: an unfinished-looking status that never proves this run, with a deadline of 20 polls
        var rest = Base().On("GET", "/api/actions/hermes-update/status", Status(false, null, "", $$""","receipt":{{Receipt("success", action: "older")}}"""));
        var rig = await Offered(rest);

        // When
        await rig.Update.ConfirmAsync();

        // Then
        Assert.Equal((UpdatePhase.Failed, UpdateWording.NoReturn), (rig.Update.Flow.Phase, rig.Update.Flow.Error));
        Assert.Equal(20, rest.Count("GET", "/api/actions/hermes-update/status"));
    }

    [Fact]
    public async Task Given_a_gateway_that_never_comes_back_When_followed_Then_it_gives_up_after_the_return_window_with_the_no_return_message()
    {
        var down = new HttpRequestException("down");
        var rest = Base().On("GET", "/api/actions/hermes-update/status", Status(true), down);
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        Assert.Equal((UpdatePhase.Failed, UpdateWording.NoReturn), (rig.Update.Flow.Phase, rig.Update.Flow.Error));
        // one answer, the poll that found it gone, then the 5 polls of the return window (ReturnMax 5 s at 1 s)
        Assert.Equal(1 + 1 + 5, rest.Count("GET", "/api/actions/hermes-update/status"));
    }

    [Fact]
    public async Task Given_a_gateway_that_returns_When_the_window_restarts_Then_the_action_deadline_applies_again()
    {
        // 18 running polls, then down for 4, then running again for 18, then done: neither window alone would have lasted.
        var down = new HttpRequestException("down");
        var answers = Enumerable.Repeat((object)Status(true), 18).Concat(Enumerable.Repeat((object)down, 4)).Concat(Enumerable.Repeat((object)Status(true), 18)).Append(Status(false, 0)).ToArray();
        var rest = Base().On("GET", "/api/actions/hermes-update/status", answers);
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        Assert.Equal(UpdatePhase.Done, rig.Update.Flow.Phase);
    }

    [Fact]
    public async Task Given_another_update_took_over_When_followed_Then_this_one_failed()
    {
        var rest = Base().On("GET", "/api/actions/hermes-update/status", """{"running":true,"action_id":"someone-else","lines":[]}""");
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        Assert.Equal(UpdatePhase.Failed, rig.Update.Flow.Phase);
    }

    [Fact]
    public async Task Given_the_machine_drops_before_the_update_starts_When_confirmed_Then_it_failed_and_nothing_was_started()
    {
        var rest = Base();
        var rig = await Offered(rest);
        rig.Client = null;

        await rig.Update.ConfirmAsync();

        Assert.Equal(UpdatePhase.Failed, rig.Update.Flow.Phase);
        Assert.Equal("lost the connection", rig.Update.Flow.Error);
        Assert.Equal(0, rest.Count("POST", "/api/hermes/update"));
    }

    [Fact]
    public async Task Given_the_active_work_route_is_missing_When_confirmed_Then_it_never_starts_blind()
    {
        var rest = new ScriptedRest()
            .On("GET", "/api/hermes/update/check", Available)
            .On("POST", "/api/hermes/update", Started);
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        Assert.Equal(UpdatePhase.Failed, rig.Update.Flow.Phase);
        Assert.Equal(0, rest.Count("POST", "/api/hermes/update"));
    }

    [Fact]
    public async Task Given_an_update_in_progress_When_asked_again_Then_confirm_and_check_do_nothing()
    {
        // Given: the flow is held in its status polling by the test's delay
        var release = new TaskCompletionSource();
        var rest = Base().On("GET", "/api/actions/hermes-update/status", Status(true), Status(false, 0));
        var first = true;
        var rig = await Offered(rest, (u, _, _) =>
        {
            if (u.Flow.Phase != UpdatePhase.Updating || !first) return Task.CompletedTask;
            first = false;
            return release.Task;
        });
        var running = rig.Update.ConfirmAsync();
        await WaitAsync(() => rig.Update.Flow.Phase == UpdatePhase.Updating);

        // When
        rig.Update.RequestUpdate();
        await rig.Update.ConfirmAsync();
        await rig.Update.CheckAsync();
        rig.Update.Dismiss();

        // Then
        Assert.True(rig.Update.Busy);
        Assert.Equal(1, rest.Count("POST", "/api/hermes/update"));
        Assert.Equal(1, rest.Count("GET", "/api/hermes/update/check"));
        release.SetResult();
        await running;
        Assert.Equal(UpdatePhase.Done, rig.Update.Flow.Phase);
    }

    [Fact]
    public async Task Given_a_finished_update_When_dismissed_Then_the_result_clears()
    {
        var rig = await Offered(Base());
        await rig.Update.ConfirmAsync();

        rig.Update.Dismiss();

        Assert.Equal(UpdatePhase.None, rig.Update.Flow.Phase);
    }

    [Fact]
    public async Task Given_the_exit_code_is_lost_When_the_updaters_completed_marker_is_in_the_log_Then_it_is_done()
    {
        var rest = Base().On("GET", "/api/actions/hermes-update/status", Status(false, null, "\"=== hermes-update completed act1 ===\""));
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        Assert.Equal(UpdatePhase.Done, rig.Update.Flow.Phase);
        Assert.Equal(1, rest.Count("GET", "/api/actions/hermes-update/status"));
    }

    [Fact]
    public async Task Given_a_marker_for_another_action_When_the_exit_code_is_lost_Then_it_is_not_taken_for_this_one()
    {
        var rest = Base().On("GET", "/api/actions/hermes-update/status", Status(false, null, "\"=== hermes-update completed other ===\""));
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        Assert.Equal((UpdatePhase.Failed, UpdateWording.NoReturn), (rig.Update.Flow.Phase, rig.Update.Flow.Error));
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("failed")]
    [InlineData("refused")]
    public async Task Given_a_receipt_of_this_run_that_did_not_succeed_When_the_exit_code_is_lost_Then_it_failed(string outcome)
    {
        var rest = Base().On("GET", "/api/actions/hermes-update/status", Status(false, null, "", $$""","receipt":{{Receipt(outcome)}}"""));
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        Assert.Equal((UpdatePhase.Failed, UpdateWording.UpdateFailed), (rig.Update.Flow.Phase, rig.Update.Flow.Error));
        Assert.Equal(1, rest.Count("GET", "/api/actions/hermes-update/status"));
    }

    [Fact]
    public async Task Given_a_receipt_that_only_asks_something_of_the_person_When_done_Then_only_that_is_shown()
    {
        var rest = Base().On("GET", "/api/actions/hermes-update/status",
            Status(false, 0, "", $$""","receipt":{{Receipt("success", extra: ""","user_action":{"step":"stash","reason":"Restore your stash."}""")}}"""));
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        Assert.Equal("Restore your stash.", rig.Update.Flow.Note);
    }

    [Fact]
    public async Task Given_a_cancel_the_gateway_reports_as_cancelling_When_the_process_ends_with_an_error_Then_it_is_cancelled_not_failed()
    {
        var rest = Base()
            .On("POST", "/api/hermes/update/cancel", """{"ok":true,"cancelled":true,"pending_exit":true}""")
            .On("GET", "/api/actions/hermes-update/status",
                Status(true, null, "", ""","can_cancel":true"""), Status(true, null, "", ""","cancelling":true"""), Status(false, 1));
        var presses = 0;
        var rig = await Offered(rest, async (u, _, _) => { if (u.Flow.CanCancel && presses++ == 0) await u.CancelAsync(); });

        await rig.Update.ConfirmAsync();

        Assert.Equal(UpdatePhase.Cancelled, rig.Update.Flow.Phase);
    }

    [Fact]
    public async Task Given_a_cancel_that_was_asked_When_the_gateway_never_answers_again_Then_it_ends_cancelled_not_lost()
    {
        var down = new HttpRequestException("down");
        var rest = Base()
            .On("POST", "/api/hermes/update/cancel", """{"ok":true,"cancelled":true,"pending_exit":true}""")
            .On("GET", "/api/actions/hermes-update/status", Status(true, null, "", ""","can_cancel":true"""), down);
        var presses = 0;
        var rig = await Offered(rest, async (u, _, _) => { if (u.Flow.CanCancel && presses++ == 0) await u.CancelAsync(); });

        await rig.Update.ConfirmAsync();

        Assert.Equal(UpdatePhase.Cancelled, rig.Update.Flow.Phase);
    }

    [Fact]
    public async Task Given_the_update_is_past_cancelling_When_Cancel_is_pressed_Then_the_cancel_route_is_not_called()
    {
        var rest = Base().On("GET", "/api/actions/hermes-update/status", Status(true), Status(true), Status(false, 0));
        Rig? rig = null;
        rig = await Offered(rest, async (u, _, _) => { if (u.Flow.Phase == UpdatePhase.Updating) await u.CancelAsync(); });

        await rig.Update.ConfirmAsync();

        Assert.Equal(0, rest.Count("POST", "/api/hermes/update/cancel"));
        Assert.Equal(UpdatePhase.Done, rig.Update.Flow.Phase);
    }

    [Fact]
    public async Task Given_a_long_wait_for_idle_When_it_outlasts_the_action_window_Then_waiting_keeps_the_deadline_from_running_out()
    {
        // 30 polls of waiting (the window is 20), then the update ends.
        var answers = Enumerable.Repeat((object)Status(true, null, "", ""","waiting_for_idle":true,"can_cancel":true,"wait_remaining_s":9"""), 30).Append(Status(false, 0)).ToArray();
        var rest = Base().On("GET", "/api/actions/hermes-update/status", answers);
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        Assert.Equal(UpdatePhase.Done, rig.Update.Flow.Phase);
    }

    [Fact]
    public async Task Given_a_refusal_with_no_message_When_confirmed_Then_a_plain_not_available_line_shows()
    {
        var rest = Base().On("POST", "/api/hermes/update", """{"ok":false}""");
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        Assert.Equal("Update not available on this machine.", rig.Update.Flow.Error);
    }

    [Fact]
    public async Task Given_an_update_running_When_the_channel_is_changed_Then_nothing_is_saved()
    {
        var release = new TaskCompletionSource();
        var rest = Base().On("GET", "/api/actions/hermes-update/status", Status(true), Status(false, 0));
        var held = false;
        var rig = await Offered(rest, (u, _, _) => { if (u.Flow.Phase != UpdatePhase.Updating || held) return Task.CompletedTask; held = true; return release.Task; });
        var running = rig.Update.ConfirmAsync();
        await WaitAsync(() => rig.Update.Flow.Phase == UpdatePhase.Updating);

        await rig.Update.SetChannelAsync("canary");

        Assert.Equal(0, rest.Count("POST", "/api/hermes/update/channel"));
        release.SetResult();
        await running;
    }

    [Fact]
    public async Task Given_the_same_client_comes_back_after_a_drop_When_observed_Then_it_is_checked_again()
    {
        var rest = new ScriptedRest().On("GET", "/api/hermes/update/check", Current);
        var rig = Make(rest);
        var client = rig.Client;

        rig.Update.Observe();
        await WaitAsync(() => rest.Count("GET", "/api/hermes/update/check") == 1);
        rig.Client = null;
        rig.Update.Observe();
        rig.Client = client;
        rig.Update.Observe();
        await WaitAsync(() => rest.Count("GET", "/api/hermes/update/check") == 2);

        Assert.Equal(2, rest.Count("GET", "/api/hermes/update/check"));
    }

    [Fact]
    public async Task Given_a_finished_update_When_the_same_client_is_observed_Then_the_check_the_update_ran_is_not_repeated()
    {
        var rest = Base();
        var rig = await Offered(rest);
        await rig.Update.ConfirmAsync();
        var checks = rest.Count("GET", "/api/hermes/update/check");

        rig.Update.Observe();
        await Task.Delay(50);

        Assert.Equal(checks, rest.Count("GET", "/api/hermes/update/check"));
    }

    [Fact]
    public async Task Given_a_cancel_made_from_elsewhere_When_the_gateway_reports_cancelling_Then_this_flow_ends_cancelled()
    {
        var rest = Base().On("GET", "/api/actions/hermes-update/status", Status(true), Status(true, null, "", ""","cancelling":true"""), Status(false, 1));
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        Assert.Equal(UpdatePhase.Cancelled, rig.Update.Flow.Phase);
    }

    [Fact]
    public async Task Given_our_cancel_press_When_the_process_ends_with_an_error_and_no_cancel_flag_Then_it_is_cancelled()
    {
        var rest = Base()
            .On("POST", "/api/hermes/update/cancel", """{"ok":true,"cancelled":true,"pending_exit":true}""")
            .On("GET", "/api/actions/hermes-update/status", Status(true, null, "", ""","can_cancel":true"""), Status(true), Status(false, 1));
        var presses = 0;
        var rig = await Offered(rest, async (u, _, _) => { if (u.Flow.CanCancel && presses++ == 0) await u.CancelAsync(); });

        await rig.Update.ConfirmAsync();

        Assert.Equal(UpdatePhase.Cancelled, rig.Update.Flow.Phase);
    }

    [Fact]
    public async Task Given_a_cancel_still_unwinding_When_the_process_is_gone_Then_the_flow_keeps_asking_until_the_gateway_says_it_is_over()
    {
        var rest = Base().On("GET", "/api/actions/hermes-update/status",
            Status(false, null, "", ""","cancelling":true,"can_cancel":true"""), Status(false, null, "", ""","cancelling":true,"can_cancel":true"""), Status(false, 1, "", ""","cancelled":true"""));
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        Assert.Equal(UpdatePhase.Cancelled, rig.Update.Flow.Phase);
        Assert.Equal(3, rest.Count("GET", "/api/actions/hermes-update/status"));
        Assert.DoesNotContain(rig.Flows, f => f is { Cancelling: true, CanCancel: true });
    }

    [Fact]
    public async Task Given_an_update_the_gateway_says_was_cancelled_When_first_polled_Then_it_ends_cancelled_without_our_press()
    {
        var rest = Base().On("GET", "/api/actions/hermes-update/status", Status(false, 1, "", ""","cancelled":true"""));
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        Assert.Equal(UpdatePhase.Cancelled, rig.Update.Flow.Phase);
    }

    [Fact]
    public async Task Given_a_receipt_of_this_action_with_no_finish_time_When_the_exit_code_is_lost_Then_it_proves_nothing()
    {
        var unfinished = ""","receipt":{"outcome":"success","started_at":"a","finished_at":null,"action_id":"act1"}""";
        var rest = Base().On("GET", "/api/actions/hermes-update/status", Status(false, null, "", unfinished));
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        Assert.Equal((UpdatePhase.Failed, UpdateWording.NoReturn), (rig.Update.Flow.Phase, rig.Update.Flow.Error));
    }

    [Fact]
    public async Task Given_a_remaining_time_on_a_status_that_is_not_waiting_When_followed_Then_it_is_not_shown()
    {
        var rest = Base().On("GET", "/api/actions/hermes-update/status", Status(true, null, "", ""","wait_remaining_s":30"""), Status(false, 0));
        var rig = await Offered(rest);

        await rig.Update.ConfirmAsync();

        Assert.DoesNotContain(rig.Flows, f => f.WaitRemainingSeconds is not null);
    }

    [Fact]
    public async Task Given_poll_timings_that_do_not_divide_the_window_When_the_update_never_ends_Then_the_window_rounds_up()
    {
        var rest = Base().On("GET", "/api/actions/hermes-update/status", Status(false, null));
        var rig = await Offered(rest, timings: new UpdateTimings(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(5)));

        await rig.Update.ConfirmAsync();

        Assert.Equal(14, rest.Count("GET", "/api/actions/hermes-update/status"));
    }

    [Fact]
    public async Task Given_a_gateway_that_cannot_apply_updates_but_reports_a_channel_When_read_Then_no_channel_picker_is_offered()
    {
        var rest = new ScriptedRest().On("GET", "/api/hermes/update/check", """{"current_version":"1.0.4","behind":null,"can_apply":false,"channel":"stable","channel_selectable":true,"message":"Managed."}""");
        var rig = Make(rest);

        await rig.Update.CheckAsync();

        Assert.Equal((VersionState.Manual, false), (rig.Update.Version.State, rig.Update.Version.ChannelSelectable));
    }

    [Fact]
    public void Given_each_phase_When_asked_if_it_is_waiting_Then_only_waiting_for_chats_and_the_updates_own_pause_are()
    {
        Assert.True(new UpdateFlowState(UpdatePhase.WaitingForChats).Waiting);
        Assert.True(new UpdateFlowState(UpdatePhase.Updating, WaitingForIdle: true).Waiting);
        Assert.False(new UpdateFlowState(UpdatePhase.Updating).Waiting);
        Assert.False(new UpdateFlowState(UpdatePhase.Reconnecting).Waiting);
        Assert.False(new UpdateFlowState(UpdatePhase.Confirm).Waiting);
        Assert.False(new UpdateFlowState(UpdatePhase.Done, WaitingForIdle: true).Waiting);
    }

    [Fact]
    public async Task Given_a_gateway_behind_by_commits_that_does_not_flag_an_update_When_read_Then_an_update_is_still_available()
    {
        var rest = new ScriptedRest().On("GET", "/api/hermes/update/check", """{"current_version":"1.0.3","behind":3,"update_available":false,"can_apply":true}""");
        var rig = Make(rest);

        await rig.Update.CheckAsync();

        Assert.Equal((VersionState.Available, 3), (rig.Update.Version.State, rig.Update.Version.Behind));
    }

    [Fact]
    public async Task Given_the_wait_for_chats_When_asked_again_or_checked_Then_nothing_is_started_or_checked_a_second_time()
    {
        // Given: held in the wait by the test's delay
        var release = new TaskCompletionSource();
        var rest = Base().On("GET", "/api/hermes/update/active-work", Work("chat"), NoWork);
        var held = false;
        var rig = await Offered(rest, (u, _, _) => { if (held) return Task.CompletedTask; held = true; return release.Task; });
        var running = rig.Update.ConfirmAsync();
        await WaitAsync(() => rig.Update.Flow is { Phase: UpdatePhase.WaitingForChats, Running: 1 });

        // When
        rig.Update.RequestUpdate();
        await rig.Update.CheckAsync();
        await rig.Update.SetChannelAsync("canary");
        rig.Update.Dismiss();
        await rig.Update.ConfirmAsync();

        // Then
        Assert.True(rig.Update.Busy);
        Assert.Equal(UpdatePhase.WaitingForChats, rig.Update.Flow.Phase);
        Assert.Equal(1, rest.Count("GET", "/api/hermes/update/check"));
        Assert.Equal(0, rest.Count("POST", "/api/hermes/update/channel"));
        release.SetResult();
        await running;
        Assert.Equal(UpdatePhase.Done, rig.Update.Flow.Phase);
    }

    [Fact]
    public async Task Given_the_cancel_press_When_it_returns_Then_the_button_is_gone_and_the_flow_already_says_cancelling()
    {
        var rest = Base()
            .On("POST", "/api/hermes/update/cancel", """{"ok":true,"cancelled":true,"pending_exit":true}""")
            .On("GET", "/api/actions/hermes-update/status", Status(true, null, "", ""","can_cancel":true"""), Status(false, 1, "", ""","cancelled":true"""));
        UpdateFlowState? right = null;
        var rig = await Offered(rest, async (u, _, _) => { if (u.Flow.CanCancel && right is null) { await u.CancelAsync(); right = u.Flow; } });

        await rig.Update.ConfirmAsync();

        Assert.Equal((false, true), (right!.CanCancel, right.Cancelling));
    }

    // ---- the channel ----

    [Fact]
    public async Task Given_a_selectable_channel_When_changed_Then_it_is_saved_and_the_answer_replaces_the_version()
    {
        var rest = new ScriptedRest()
            .On("GET", "/api/hermes/update/check", Available)
            .On("POST", "/api/hermes/update/channel", """{"current_version":"1.0.3","behind":0,"can_apply":true,"channel":"canary","channel_selectable":true}""");
        var rig = Make(rest);
        await rig.Update.CheckAsync();
        var pending = new List<string?>();
        rig.Update.Changed += () => pending.Add(rig.Update.ChannelPending);

        await rig.Update.SetChannelAsync("canary");

        Assert.Equal(("canary", VersionState.UpToDate), (rig.Update.Version.Channel, rig.Update.Version.State));
        Assert.Contains("canary", pending);
        Assert.Null(rig.Update.ChannelPending);
        Assert.Equal("""{"channel":"canary"}""", rest.Calls.Single(c => c.Path.EndsWith("/channel")).Body);
    }

    [Fact]
    public async Task Given_a_channel_the_gateway_refuses_When_changed_Then_the_reason_shows_and_the_version_is_untouched()
    {
        var rest = new ScriptedRest()
            .On("GET", "/api/hermes/update/check", Available)
            .On("POST", "/api/hermes/update/channel", new GatewayRpcException("POST /api/hermes/update/channel", 403, "Update channel is managed and cannot be changed."));
        var rig = Make(rest);
        await rig.Update.CheckAsync();

        await rig.Update.SetChannelAsync("main");

        Assert.Equal("Could not change the update channel: Update channel is managed and cannot be changed.", rig.Update.ChannelError);
        Assert.Equal(VersionState.Available, rig.Update.Version.State);
    }

    // ---- helpers ----

    private static async Task WaitAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition(), "timed out waiting");
    }
}

public class MachineUpdatesTests
{
    [Fact]
    public void Given_machines_added_When_one_changes_Then_the_collection_raises_and_finds_each_by_id()
    {
        // Given
        var all = new MachineUpdates();
        var a = all.Add(new MachineUpdate("a", "A", () => null));
        all.Add(new MachineUpdate("b", "B", () => null));
        var raised = 0;
        all.Changed += () => raised++;

        // When
        a.Dismiss();

        // Then
        Assert.Equal(1, raised);
        Assert.Same(a, all.Find("a"));
        Assert.Null(all.Find("zzz"));
        Assert.Equal(2, all.All.Count);
    }
}
