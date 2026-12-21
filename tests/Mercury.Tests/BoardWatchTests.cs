using System.Text.Json.Nodes;
using Mercury.Core.Gateway;
using Mercury.Core.Groups.Board;

namespace Mercury.Tests;

public class BoardWatchTests
{
    private const string GroupId = "crew-abc123";
    private static readonly string Script = BoardNames.ScriptFile(GroupId);
    private static readonly string Job = BoardNames.JobName(GroupId);
    private static readonly string Token = BoardNames.TokenEnv(GroupId);

    private static BoardConfig Config(int every = 2, string adaUser = "ada-board") => new(BoardKind.Vikunja, "https://board.example", "12", every,
        new Dictionary<string, string> { ["ada@studio"] = adaUser, ["bo@tower"] = "bo" });

    private static BoardGroup Group(BoardConfig? config = null) => new(GroupId, "Crew", config ?? Config());

    private static BoardTarget Ada(bool online = true, string? user = "ada-board") => new("ada@studio", "Ada", "ada", "studio", "Studio", online, user);

    private static BoardTarget Bo(bool online = true) => new("bo@tower", "Bo", "bo", "tower", "Tower", online, "bo");

    private sealed class World
    {
        public MemoryBoardRest Studio { get; } = new("/home/u/.hermes", "ada");

        public MemoryBoardRest Tower { get; } = new(@"C:\Users\u\.hermes", "bo");

        public bool StudioLocal { get; init; } = true;

        public BoardWatchClient? Client(string host) => host switch
        {
            "studio" => new BoardWatchClient(Studio, StudioLocal),
            "tower" => new BoardWatchClient(Tower, false),
            _ => null,
        };
    }

    private static readonly Dictionary<string, string> AdaToken = new() { ["ada@studio"] = "tok-ada-secret" };

    private static async Task<World> SetUpAsync(World? world = null, BoardConfig? config = null, Dictionary<string, string>? tokens = null)
    {
        world ??= new World();
        tokens ??= AdaToken;
        var plan = await BoardWatch.PlanSetupAsync(Group(config), [Ada()], tokens, world.Client);
        await BoardWatch.ApplyAsync(plan, Group(config), tokens, world.Client);
        return world;
    }

    private static IEnumerable<BoardStepKind> Kinds(BoardMemberPlan p) => p.Steps.Select(s => s.Kind);

    // ---- the plan (reads only) ----

    [Fact]
    public async Task Given_a_fresh_member_with_a_typed_token_When_planned_Then_every_write_is_listed_and_nothing_is_written()
    {
        // Given
        var world = new World();
        world.Studio.Passthrough("ada").Add("EXISTING_NAME");

        // When
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Ada()], AdaToken, world.Client);

        // Then
        var member = Assert.Single(plan.Members);
        Assert.Null(member.Skipped);
        Assert.Equal([BoardStepKind.MakeFolder, BoardStepKind.WriteScript, BoardStepKind.SetToken, BoardStepKind.AddPassthrough, BoardStepKind.CreateJob, BoardStepKind.SetFailureDeliver], Kinds(member));
        Assert.All(world.Studio.Calls, c => Assert.Equal("GET", c.Method));
        Assert.Equal("/home/u/.hermes/profiles/ada/scripts/" + Script, member.Steps[1].Path);
        Assert.Contains("keeps 1 existing", member.Steps[3].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Given_a_plan_When_described_Then_no_token_appears_in_its_text_or_request()
    {
        // When
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Ada()], AdaToken, new World().Client);

        // Then
        Assert.DoesNotContain("tok-ada-secret", plan.Json(), StringComparison.Ordinal);
        Assert.All(plan.Members.SelectMany(m => m.Steps), s => Assert.DoesNotContain("tok-ada-secret", s.Text, StringComparison.Ordinal));
        Assert.Contains($"\"agent\":\"ada\"", plan.Json(), StringComparison.Ordinal);
        Assert.Contains($"\"machine\":\"Studio\"", plan.Json(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Given_an_offline_member_When_the_plan_is_described_Then_its_skip_reason_is_in_the_request()
    {
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Bo(online: false)], AdaToken, new World().Client);
        Assert.Contains("\"skipped\":\"Tower is offline\"", plan.Json(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Given_a_token_key_on_the_machine_with_no_value_When_planned_Then_it_counts_as_not_set()
    {
        // Given
        var world = new World();
        world.Studio.Env("ada")[Token] = "";

        // When
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Ada()], new Dictionary<string, string>(), world.Client);

        // Then
        Assert.Equal("Paste this member's bot token", plan.Members[0].Skipped);
    }

    [Fact]
    public async Task Given_the_agent_has_another_job_When_set_up_and_removed_Then_that_job_is_never_taken_for_the_board_watch()
    {
        // Given
        var world = new World();
        world.Studio.Files["/home/u/.hermes/profiles/ada/scripts/mine.py"] = "print()";
        await world.Studio.SendAsync(HttpMethod.Post, "/api/cron/jobs?profile=ada", new JsonObject { ["name"] = "my own job", ["schedule"] = "every 30m", ["script"] = "mine.py", ["no_agent"] = true }, null);

        // When
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Ada()], AdaToken, world.Client);
        await BoardWatch.ApplyAsync(plan, Group(), AdaToken, world.Client);
        var removal = await BoardWatch.PlanRemovalAsync(Group(), [Ada()], world.Client);
        await BoardWatch.ApplyAsync(removal, Group(), new Dictionary<string, string>(), world.Client);

        // Then
        Assert.Contains(BoardStepKind.CreateJob, Kinds(plan.Members[0]));
        Assert.Equal("my own job", Assert.Single(world.Studio.Jobs("ada"))["name"]!.ToString());
    }

    [Fact]
    public async Task Given_an_offline_member_When_planned_Then_it_is_skipped_and_named_and_its_machine_is_not_asked()
    {
        // Given
        var world = new World();

        // When
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Ada(), Bo(online: false)], AdaToken, world.Client);

        // Then
        Assert.Equal("Tower is offline", plan.Members[1].Skipped);
        Assert.Empty(world.Tower.Calls);
        Assert.Equal(["Bo on Tower: Tower is offline"], plan.SkippedNames);
    }

    [Fact]
    public async Task Given_a_member_whose_agent_is_missing_When_planned_Then_it_is_skipped_with_that_reason_rather_than_offline()
    {
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Ada(online: false) with { Away = "no agent 'ada' on Studio" }], AdaToken, new World().Client);
        Assert.Equal("no agent 'ada' on Studio", plan.Members[0].Skipped);
    }

    [Fact]
    public async Task Given_a_set_up_member_with_no_saved_username_and_no_typed_token_When_planned_Then_it_is_not_skipped_for_the_name()
    {
        // Given: the script learns the name from the board at runtime, so a missing saved name blocks nothing
        var world = await SetUpAsync();

        // When
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Ada(user: null)], new Dictionary<string, string>(), world.Client);

        // Then
        Assert.Null(plan.Members[0].Skipped);
    }

    [Fact]
    public async Task Given_no_typed_token_and_none_on_the_machine_When_planned_Then_the_member_is_asked_for_its_bot_token()
    {
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Ada()], new Dictionary<string, string>(), new World().Client);
        Assert.Equal("Paste this member's bot token", plan.Members[0].Skipped);
    }

    [Fact]
    public async Task Given_a_machine_Mercury_has_no_client_for_When_planned_Then_the_member_is_skipped_as_not_connected()
    {
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Ada() with { HostId = "gone" }], AdaToken, new World().Client);
        Assert.Equal("Studio isn't connected", plan.Members[0].Skipped);
    }

    [Fact]
    public async Task Given_a_token_already_on_the_machine_and_none_typed_When_planned_Then_no_token_is_written()
    {
        // Given
        var world = new World();
        world.Studio.Env("ada")[Token] = "old";

        // When
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Ada()], new Dictionary<string, string>(), world.Client);

        // Then
        Assert.DoesNotContain(BoardStepKind.SetToken, Kinds(plan.Members[0]));
    }

    [Fact]
    public async Task Given_a_scripts_folder_that_exists_When_planned_Then_no_folder_is_made()
    {
        var world = new World();
        world.Studio.Dirs.Add("/home/u/.hermes/profiles/ada/scripts");
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Ada()], AdaToken, world.Client);
        Assert.DoesNotContain(BoardStepKind.MakeFolder, Kinds(plan.Members[0]));
    }

    // ---- applying ----

    [Fact]
    public async Task Given_a_confirmed_plan_When_applied_Then_script_token_passthrough_and_job_are_written_in_that_order()
    {
        // Given
        var world = new World();
        world.Studio.Passthrough("ada").Add("EXISTING_NAME");

        // When
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Ada()], AdaToken, world.Client);
        var results = await BoardWatch.ApplyAsync(plan, Group(), AdaToken, world.Client);

        // Then
        Assert.Equal(BoardOutcome.Done, Assert.Single(results).Outcome);
        var path = "/home/u/.hermes/profiles/ada/scripts/" + Script;
        Assert.True(BoardScript.IsCurrent(world.Studio.Files[path], BoardScript.ValuesFor(Group(), Ada())));
        Assert.Equal("tok-ada-secret", world.Studio.Env("ada")[Token]);
        Assert.Equal(["EXISTING_NAME", .. BoardNames.EnvNames(GroupId)], world.Studio.Passthrough("ada"));
        var job = Assert.Single(world.Studio.Jobs("ada"));
        Assert.Equal(Job, job["name"]!.ToString());
        Assert.Equal(2, job["schedule"]!["minutes"]!.GetValue<int>());
        Assert.Equal(Script, job["script"]!.ToString());
        Assert.True(job["no_agent"]!.GetValue<bool>());
        Assert.Equal("bot-chat", job["deliver"]!.ToString());
        Assert.False(job["wrap_response"]!.GetValue<bool>());
        Assert.Equal("local", job["failure_deliver"]!.ToString());
        var writes = world.Studio.Calls.Where(c => c.Method != "GET").Select(c => $"{c.Method} {c.Path.Split('?')[0]}").ToList();
        Assert.Equal(["POST /api/files/mkdir", "POST /api/fs/write-text", "PUT /api/env", "PUT /api/config", "POST /api/cron/jobs", $"PUT /api/cron/jobs/{job["id"]}"], writes);
    }

    [Fact]
    public async Task Given_the_job_create_body_When_sent_Then_it_is_a_script_only_job_into_bot_chat_with_no_wrapper()
    {
        // When
        var world = await SetUpAsync();
        var body = world.Studio.Calls.Single(c => c.Method == "POST" && c.Path.StartsWith("/api/cron/jobs", StringComparison.Ordinal)).Body!.AsObject();

        // Then
        Assert.Equal("every 2m", body["schedule"]!.ToString());
        Assert.Equal("", body["prompt"]!.ToString());
        Assert.Equal(Job, body["name"]!.ToString());
        Assert.False(body.ContainsKey("failure_deliver"));
        var update = world.Studio.Calls.Single(c => c.Method == "PUT" && c.Path.StartsWith("/api/cron/jobs/", StringComparison.Ordinal)).Body!;
        Assert.Equal("""{"updates":{"failure_deliver":"local"}}""", update.ToJsonString());
    }

    [Fact]
    public async Task Given_the_token_write_When_sent_Then_it_goes_to_the_env_route_for_that_agent_only()
    {
        // When
        var world = await SetUpAsync();
        var call = world.Studio.Calls.Single(c => c.Method == "PUT" && c.Path.StartsWith("/api/env", StringComparison.Ordinal));

        // Then
        Assert.Equal("/api/env?profile=ada", call.Path);
        Assert.Equal(Token, call.Body!["key"]!.ToString());
        Assert.Equal("ada", call.Body!["profile"]!.ToString());
    }

    [Fact]
    public async Task Given_this_device_When_set_up_Then_every_call_rides_a_ticket_for_the_agents_home_and_cron_names_the_profile()
    {
        // When
        var world = await SetUpAsync();

        // Then
        Assert.All(world.Studio.Calls.Where(c => c.Path != "/api/profiles"), c => Assert.Equal("/home/u/.hermes/profiles/ada", c.Home));
        Assert.All(world.Studio.Calls.Where(c => c.Path.StartsWith("/api/cron/", StringComparison.Ordinal)), c => Assert.Contains("profile=ada", c.Path, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Given_a_remote_When_set_up_Then_no_ticket_home_is_passed_and_windows_paths_are_used()
    {
        // Given
        var world = new World();
        var tokens = new Dictionary<string, string> { ["bo@tower"] = "tok-bo" };

        // When
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Bo()], tokens, world.Client);
        await BoardWatch.ApplyAsync(plan, Group(), tokens, world.Client);

        // Then
        Assert.All(world.Tower.Calls, c => Assert.Null(c.Home));
        Assert.True(world.Tower.Files.ContainsKey(@"C:\Users\u\.hermes\profiles\bo\scripts\" + Script));
    }

    [Fact]
    public async Task Given_a_member_already_set_up_When_planned_again_without_a_token_Then_nothing_is_to_do_and_apply_writes_nothing()
    {
        // Given
        var world = await SetUpAsync();
        var before = world.Studio.Calls.Count;

        // When
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Ada()], new Dictionary<string, string>(), world.Client);
        var results = await BoardWatch.ApplyAsync(plan, Group(), new Dictionary<string, string>(), world.Client);

        // Then
        Assert.Empty(plan.Members[0].Steps);
        Assert.Equal(BoardOutcome.NothingToDo, results[0].Outcome);
        Assert.All(world.Studio.Calls.Skip(before), c => Assert.Equal("GET", c.Method));
        Assert.False(plan.WillWrite);
    }

    [Fact]
    public async Task Given_a_new_interval_When_planned_Then_only_the_job_is_updated_with_the_new_schedule()
    {
        // Given
        var world = await SetUpAsync();

        // When
        var plan = await BoardWatch.PlanSetupAsync(Group(Config(every: 5)), [Ada()], new Dictionary<string, string>(), world.Client);
        await BoardWatch.ApplyAsync(plan, Group(Config(every: 5)), new Dictionary<string, string>(), world.Client);

        // Then
        Assert.Equal([BoardStepKind.UpdateJob], Kinds(plan.Members[0]));
        Assert.Equal(5, world.Studio.Jobs("ada")[0]["schedule"]!["minutes"]!.GetValue<int>());
        Assert.Single(world.Studio.Jobs("ada"));
    }

    [Fact]
    public async Task Given_a_new_username_When_planned_Then_only_the_script_is_rewritten()
    {
        // Given
        var world = await SetUpAsync();
        var next = Config(adaUser: "ada2");

        // When
        var plan = await BoardWatch.PlanSetupAsync(Group(next), [Ada(user: "ada2")], new Dictionary<string, string>(), world.Client);

        // Then
        Assert.Equal([BoardStepKind.WriteScript], Kinds(plan.Members[0]));
        Assert.Contains("update", plan.Members[0].Steps[0].Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Given_a_job_pointing_at_another_script_When_planned_Then_the_job_is_updated()
    {
        var world = await SetUpAsync();
        world.Studio.Jobs("ada")[0]["script"] = "other.py";
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Ada()], new Dictionary<string, string>(), world.Client);
        Assert.Equal([BoardStepKind.UpdateJob], Kinds(plan.Members[0]));
    }

    [Fact]
    public async Task Given_a_job_whose_failure_delivery_was_changed_When_planned_Then_the_job_is_updated_back_to_local()
    {
        // Given
        var world = await SetUpAsync();
        world.Studio.Jobs("ada")[0]["failure_deliver"] = "bot-chat";

        // When
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Ada()], new Dictionary<string, string>(), world.Client);
        await BoardWatch.ApplyAsync(plan, Group(), new Dictionary<string, string>(), world.Client);

        // Then
        Assert.Equal([BoardStepKind.UpdateJob], Kinds(plan.Members[0]));
        Assert.Equal("local", world.Studio.Jobs("ada")[0]["failure_deliver"]!.ToString());
    }

    [Fact]
    public async Task Given_passthrough_that_already_holds_one_name_When_planned_Then_only_the_missing_names_are_added_and_the_rest_kept()
    {
        // Given
        var world = new World();
        world.Studio.Passthrough("ada").AddRange(["A", Token, "B"]);

        // When
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Ada()], AdaToken, world.Client);
        await BoardWatch.ApplyAsync(plan, Group(), AdaToken, world.Client);

        // Then
        Assert.Equal(["A", Token, "B", BoardNames.UrlEnv(GroupId), BoardNames.UserEnv(GroupId)], world.Studio.Passthrough("ada"));
    }

    [Fact]
    public async Task Given_one_member_whose_machine_fails_When_applied_Then_the_other_is_still_set_up_and_the_failure_says_why()
    {
        // Given
        var world = new World();
        var tokens = new Dictionary<string, string> { ["ada@studio"] = "t1", ["bo@tower"] = "t2" };
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Ada(), Bo()], tokens, world.Client);
        world.Studio.FailWrites = "disk full";

        // When
        var results = await BoardWatch.ApplyAsync(plan, Group(), tokens, world.Client);

        // Then
        Assert.Equal(BoardOutcome.Failed, results[0].Outcome);
        Assert.Contains("disk full", results[0].Note, StringComparison.Ordinal);
        Assert.Equal(BoardOutcome.Done, results[1].Outcome);
        Assert.Single(world.Tower.Jobs("bo"));
    }

    [Fact]
    public async Task Given_a_job_create_that_fails_When_applied_Then_failure_delivery_is_not_attempted()
    {
        // Given
        var world = new World();
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Ada()], AdaToken, world.Client);
        world.Studio.FailRoute = "POST /api/cron/jobs";

        // When
        var results = await BoardWatch.ApplyAsync(plan, Group(), AdaToken, world.Client);

        // Then
        Assert.Equal(BoardOutcome.Failed, results[0].Outcome);
        Assert.DoesNotContain(world.Studio.Calls, c => c.Method == "PUT" && c.Path.StartsWith("/api/cron/jobs/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Given_a_skipped_member_When_applied_Then_it_is_reported_skipped_with_its_reason()
    {
        var world = new World();
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Bo(online: false)], AdaToken, world.Client);
        var results = await BoardWatch.ApplyAsync(plan, Group(), AdaToken, world.Client);
        Assert.Equal(BoardOutcome.Skipped, results[0].Outcome);
        Assert.Equal("Tower is offline", results[0].Note);
    }

    // ---- removal ----

    [Fact]
    public async Task Given_a_member_set_up_When_removal_is_applied_Then_job_script_token_and_passthrough_names_go_and_other_names_stay()
    {
        // Given
        var world = new World();
        world.Studio.Passthrough("ada").Add("EXISTING_NAME");
        await SetUpAsync(world);

        // When
        var plan = await BoardWatch.PlanRemovalAsync(Group(), [Ada()], world.Client);
        var results = await BoardWatch.ApplyAsync(plan, Group(), new Dictionary<string, string>(), world.Client);

        // Then
        Assert.Equal([BoardStepKind.DeleteJob, BoardStepKind.DeleteScript, BoardStepKind.RemoveToken, BoardStepKind.RemovePassthrough], Kinds(plan.Members[0]));
        Assert.Equal(BoardOutcome.Done, results[0].Outcome);
        Assert.Empty(world.Studio.Jobs("ada"));
        Assert.DoesNotContain(world.Studio.Files.Keys, k => k.EndsWith(Script, StringComparison.Ordinal));
        Assert.False(world.Studio.Env("ada").ContainsKey(Token));
        Assert.Equal(["EXISTING_NAME"], world.Studio.Passthrough("ada"));
        Assert.True(plan.Removal);
    }

    [Fact]
    public async Task Given_nothing_set_up_When_removal_is_planned_Then_there_is_nothing_to_do()
    {
        var plan = await BoardWatch.PlanRemovalAsync(Group(), [Ada()], new World().Client);
        Assert.Empty(plan.Members[0].Steps);
        Assert.False(plan.WillWrite);
    }

    [Fact]
    public async Task Given_an_offline_member_When_removal_is_planned_Then_it_is_skipped_and_named()
    {
        var plan = await BoardWatch.PlanRemovalAsync(Group(), [Bo(online: false)], new World().Client);
        Assert.Equal("Tower is offline", plan.Members[0].Skipped);
    }

    // ---- status ----

    [Fact]
    public async Task Given_nothing_on_the_machine_When_status_is_read_Then_the_member_is_not_set_up()
    {
        var status = await BoardWatch.StatusAsync(Group(), [Ada()], new World().Client);
        Assert.Equal(BoardWatchState.NotSetUp, status[0].State);
        Assert.False(status[0].TokenSet);
    }

    [Fact]
    public async Task Given_a_member_set_up_and_checked_When_status_is_read_Then_it_is_watching_with_its_last_check()
    {
        // Given
        var world = await SetUpAsync();
        var job = world.Studio.Jobs("ada")[0];
        job["last_run_at"] = "2026-12-21T10:00:00+00:00";
        job["last_status"] = "ok";

        // When
        var status = (await BoardWatch.StatusAsync(Group(), [Ada()], world.Client))[0];

        // Then
        Assert.Equal(BoardWatchState.Watching, status.State);
        Assert.Equal(DateTimeOffset.Parse("2026-12-21T10:00:00+00:00"), status.LastRun);
        Assert.True(status.TokenSet);
        Assert.Equal(BoardScript.Version, status.ScriptVersion);
        Assert.Equal("Watching every 2m · last check 1 min ago · OK", status.Text(DateTimeOffset.Parse("2026-12-21T10:01:30+00:00")));
    }

    [Fact]
    public async Task Given_a_job_with_a_failure_streak_When_status_is_read_Then_it_is_failing_with_the_count()
    {
        // Given
        var world = await SetUpAsync();
        world.Studio.Jobs("ada")[0]["failure_streak"] = 3;
        world.Studio.Jobs("ada")[0]["last_status"] = "error";
        world.Studio.Jobs("ada")[0]["last_run_at"] = "2026-12-21T10:00:00+00:00";

        // When
        var status = (await BoardWatch.StatusAsync(Group(), [Ada()], world.Client))[0];

        // Then
        Assert.Equal(BoardWatchState.Failing, status.State);
        Assert.Equal(3, status.FailureStreak);
        Assert.EndsWith("· Failing (3)", status.Text(DateTimeOffset.Parse("2026-12-21T10:00:10+00:00")), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("streak", null)]
    [InlineData(null, "error")]
    public async Task Given_a_failure_streak_or_an_error_status_alone_When_status_is_read_Then_it_is_failing(string? streak, string? last)
    {
        // Given
        var world = await SetUpAsync();
        if (streak is not null) world.Studio.Jobs("ada")[0]["failure_streak"] = 1;
        if (last is not null) world.Studio.Jobs("ada")[0]["last_status"] = last;

        // Then
        Assert.Equal(BoardWatchState.Failing, (await BoardWatch.StatusAsync(Group(), [Ada()], world.Client))[0].State);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Given_a_job_paused_by_its_state_or_by_disabling_alone_When_status_is_read_Then_it_is_paused(bool byState, bool byEnabled)
    {
        // Given
        var world = await SetUpAsync();
        if (byState) world.Studio.Jobs("ada")[0]["state"] = "paused";
        if (byEnabled) world.Studio.Jobs("ada")[0]["enabled"] = false;

        // Then
        Assert.Equal(BoardWatchState.Paused, (await BoardWatch.StatusAsync(Group(), [Ada()], world.Client))[0].State);
    }

    [Fact]
    public async Task Given_a_paused_job_When_status_is_read_Then_it_is_paused()
    {
        var world = await SetUpAsync();
        world.Studio.Jobs("ada")[0]["state"] = "paused";
        world.Studio.Jobs("ada")[0]["enabled"] = false;
        var status = (await BoardWatch.StatusAsync(Group(), [Ada()], world.Client))[0];
        Assert.Equal(BoardWatchState.Paused, status.State);
        Assert.Equal("Paused on its machine", status.Text(DateTimeOffset.UtcNow));
    }

    [Theory]
    [InlineData("script")]
    [InlineData("interval")]
    [InlineData("missing-script")]
    public async Task Given_a_job_whose_script_or_settings_no_longer_match_When_status_is_read_Then_it_is_outdated(string drift)
    {
        // Given
        var world = await SetUpAsync();
        var path = "/home/u/.hermes/profiles/ada/scripts/" + Script;
        var config = Config();
        if (drift == "script") world.Studio.Files[path] = world.Studio.Files[path].Replace("FAIL_AFTER = 10", "FAIL_AFTER = 3", StringComparison.Ordinal);
        if (drift == "interval") config = Config(every: 9);
        if (drift == "missing-script") world.Studio.Files.Remove(path);

        // When
        var status = (await BoardWatch.StatusAsync(Group(config), [Ada()], world.Client))[0];

        // Then
        Assert.Equal(BoardWatchState.Outdated, status.State);
        Assert.Equal("Outdated", status.Text(DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task Given_an_offline_member_When_status_is_read_Then_it_says_so_without_asking_its_machine()
    {
        var world = new World();
        var status = (await BoardWatch.StatusAsync(Group(), [Bo(online: false)], world.Client))[0];
        Assert.Equal(BoardWatchState.Offline, status.State);
        Assert.Equal("Tower is offline", status.Text(DateTimeOffset.UtcNow));
        Assert.Empty(world.Tower.Calls);
    }

    [Fact]
    public async Task Given_a_machine_that_refuses_a_read_When_status_is_read_Then_it_is_unknown_with_the_reason()
    {
        var world = new World();
        world.Studio.FailRoute = "GET /api/cron/jobs";
        var status = (await BoardWatch.StatusAsync(Group(), [Ada()], world.Client))[0];
        Assert.Equal(BoardWatchState.Unknown, status.State);
        Assert.StartsWith("Couldn't read: ", status.Text(DateTimeOffset.UtcNow), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Given_a_job_never_run_When_its_status_is_shown_Then_it_says_no_check_yet()
    {
        var world = await SetUpAsync();
        var status = (await BoardWatch.StatusAsync(Group(), [Ada()], world.Client))[0];
        Assert.Equal("Watching every 2m · no check yet", status.Text(DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task Given_a_set_up_member_without_a_saved_username_When_status_is_read_Then_it_reads_like_any_other_member()
    {
        // Given
        var world = await SetUpAsync();

        // When: the saved name is gone, the baked one is what the script holds
        var status = (await BoardWatch.StatusAsync(Group(Config(adaUser: "")), [Ada(user: null)], world.Client))[0];

        // Then
        Assert.Equal(BoardWatchState.Outdated, status.State);
        Assert.Equal(BoardWatchState.NotSetUp, (await BoardWatch.StatusAsync(Group(), [Ada(user: null)], new World().Client))[0].State);
    }

    [Theory]
    [InlineData(new[] { BoardWatchState.Watching, BoardWatchState.Failing }, "Board: Vikunja · 2/2 watching")]
    [InlineData(new[] { BoardWatchState.Watching, BoardWatchState.Offline }, "Board: Vikunja · 1/2 watching")]
    [InlineData(new[] { BoardWatchState.NotSetUp, BoardWatchState.Outdated }, "Board: Vikunja · 1/2 watching")]
    [InlineData(new BoardWatchState[0], "Board: Vikunja")]
    public void Given_member_states_When_the_header_chip_is_worded_Then_it_counts_the_active_jobs(BoardWatchState[] states, string expected)
    {
        Assert.Equal(expected, BoardWatch.Chip(Config(), [.. states.Select(s => new BoardMemberStatus(Ada(), s))]));
    }

    [Fact]
    public void Given_no_board_When_the_header_chip_is_worded_Then_there_is_none()
    {
        Assert.Null(BoardWatch.Chip(BoardConfig.None, []));
    }

    // ---- bot users: usernames are discovered from each member's token ----

    private const string ProjectOk = "12";
    private static BoardAccount Bot(string name, string? display = null) => new(BoardProbeStatus.Ok, name, display, IsBot: true);
    private static BoardAccount Human(string name) => new(BoardProbeStatus.Ok, name, null, IsBot: false);

    private static MemoryBoardProbe ProbeFor(params (string Token, BoardAccount Account)[] accounts)
    {
        var probe = new MemoryBoardProbe();
        foreach (var (token, account) in accounts) probe.Accounts[token] = account;
        return probe;
    }

    [Fact]
    public async Task Given_a_typed_bot_token_When_planned_Then_the_member_shows_the_account_found_from_the_token_and_the_script_bakes_it()
    {
        // Given: no username was ever typed or saved
        var world = new World();
        var probe = ProbeFor(("tok-ada-secret", Bot("bot-ada")));

        // When
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Ada(user: null)], AdaToken, world.Client, probe);
        await BoardWatch.ApplyAsync(plan, Group(), AdaToken, world.Client);

        // Then
        var member = Assert.Single(plan.Members);
        Assert.Null(member.Skipped);
        Assert.Equal("Ada (Studio) → bot-ada ✓", member.Line);
        Assert.Equal("bot-ada", member.Target.BoardUser);
        Assert.Empty(member.Warnings ?? []);
        Assert.Contains("BOARD_USER = \"bot-ada\"", world.Studio.Files["/home/u/.hermes/profiles/ada/scripts/" + Script], StringComparison.Ordinal);
        Assert.Equal(["GET https://board.example/api/v1/user", "GET https://board.example/api/v1/projects/12"], probe.Calls);
    }

    [Fact]
    public async Task Given_a_working_token_that_cant_read_its_own_account_When_planned_Then_the_member_is_skipped_with_the_permission_to_add()
    {
        // Given
        var world = new World();
        var probe = new MemoryBoardProbe();
        probe.Accounts[AdaToken["ada@studio"]] = new BoardAccount(BoardProbeStatus.Unreadable);

        // When
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Ada()], AdaToken, world.Client, probe);

        // Then
        Assert.Contains("can't read its own account", plan.Members[0].Skipped, StringComparison.Ordinal);
        Assert.Equal("Ada (Studio) → token can't read its account ✗", plan.Members[0].Line);
        Assert.Empty(world.Studio.Calls);
    }

    [Fact]
    public async Task Given_a_token_the_board_refuses_When_planned_Then_the_member_is_skipped_with_the_reason_and_its_machine_is_not_asked()
    {
        // Given
        var world = new World();

        // When
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Ada()], AdaToken, world.Client, new MemoryBoardProbe());

        // Then
        Assert.Equal("the board rejected this token (401)", plan.Members[0].Skipped);
        Assert.Equal("Ada (Studio) → token rejected ✗", plan.Members[0].Line);
        Assert.Empty(world.Studio.Calls);
        Assert.False(plan.WillWrite);
    }

    [Fact]
    public async Task Given_a_token_of_a_normal_account_When_planned_Then_it_warns_the_member_is_not_a_bot_but_still_allows_it()
    {
        // Given
        var probe = ProbeFor(("tok-ada-secret", Human("mduff")));

        // When
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Ada()], AdaToken, new World().Client, probe);

        // Then
        var member = plan.Members[0];
        Assert.Null(member.Skipped);
        Assert.Equal(["acts as mduff, not a bot — create a bot in Vikunja Settings → Bots"], member.Warnings);
        Assert.Equal("Ada (Studio) → mduff ⚠", member.Line);
        Assert.True(plan.WillWrite);
    }

    [Fact]
    public async Task Given_two_rows_with_tokens_of_one_account_When_planned_Then_both_are_warned_about_each_other()
    {
        // Given
        var tokens = new Dictionary<string, string> { ["ada@studio"] = "tok-1", ["bo@tower"] = "tok-2" };
        var probe = ProbeFor(("tok-1", Bot("bot-shared")), ("tok-2", Bot("bot-shared")));

        // When
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Ada(), Bo()], tokens, new World().Client, probe);

        // Then
        Assert.Equal(["bot-shared is also the account of Bo"], plan.Members[0].Warnings);
        Assert.Equal(["bot-shared is also the account of Ada"], plan.Members[1].Warnings);
        Assert.StartsWith("Ada (Studio) → bot-shared ⚠", plan.Members[0].Line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Given_two_rows_with_different_accounts_When_planned_Then_there_is_no_duplicate_warning()
    {
        var tokens = new Dictionary<string, string> { ["ada@studio"] = "tok-1", ["bo@tower"] = "tok-2" };
        var probe = ProbeFor(("tok-1", Bot("bot-a")), ("tok-2", Bot("bot-b")));
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Ada(), Bo()], tokens, new World().Client, probe);
        Assert.All(plan.Members, m => Assert.Empty(m.Warnings ?? []));
    }

    [Fact]
    public async Task Given_a_bot_that_cannot_see_the_project_When_planned_Then_it_warns_to_share_the_project()
    {
        // Given
        var probe = ProbeFor(("tok-ada-secret", Bot("bot-ada")));
        probe.Hidden.Add("tok-ada-secret");

        // When
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Ada()], AdaToken, new World().Client, probe);

        // Then
        Assert.Equal(["bot-ada can't see project 12: share the project with bot-ada in Vikunja"], plan.Members[0].Warnings);
        Assert.Equal("Ada (Studio) → bot-ada ⚠", plan.Members[0].Line);
        Assert.Null(plan.Members[0].Skipped);
    }

    [Fact]
    public async Task Given_a_project_answer_that_is_unclear_When_planned_Then_there_is_no_project_warning()
    {
        var probe = ProbeFor(("tok-ada-secret", Bot("bot-ada")));
        probe.ProjectUnknown.Add("tok-ada-secret");
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Ada()], AdaToken, new World().Client, probe);
        Assert.Empty(plan.Members[0].Warnings!);
        Assert.Equal("Ada (Studio) → bot-ada ✓", plan.Members[0].Line);
    }

    [Fact]
    public async Task Given_an_unreachable_board_and_another_member_with_writes_When_planned_Then_the_plan_still_writes_nothing()
    {
        // Given: Bo is set up on Tower's machine already but needs an update; Ada's pasted token can't be checked
        var world = new World();
        world.Tower.Env("bo")[Token] = "old";
        var tokens = new Dictionary<string, string> { ["ada@studio"] = "tok-1" };

        // When
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Ada(), Bo()], tokens, world.Client, new MemoryBoardProbe { Unreachable = "down" });

        // Then
        Assert.NotEmpty(plan.Members[1].Steps);
        Assert.False(plan.WillWrite);
    }

    [Fact]
    public async Task Given_a_board_without_a_project_id_When_planned_Then_no_project_is_asked_about()
    {
        // Given
        var probe = ProbeFor(("tok-ada-secret", Bot("bot-ada")));
        var config = Config() with { Project = null };

        // When
        await BoardWatch.PlanSetupAsync(Group(config), [Ada()], AdaToken, new World().Client, probe);

        // Then
        Assert.Equal(["GET https://board.example/api/v1/user"], probe.Calls);
    }

    [Fact]
    public async Task Given_an_unreachable_board_When_planned_Then_the_plan_carries_an_error_and_writes_nothing()
    {
        // Given
        var world = new World();
        var probe = new MemoryBoardProbe { Unreachable = "connection refused" };

        // When
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Ada()], AdaToken, world.Client, probe);

        // Then
        Assert.Equal("Can't reach the board at https://board.example: connection refused", plan.Error);
        Assert.False(plan.WillWrite);
        Assert.Empty(world.Studio.Calls);
    }

    [Fact]
    public async Task Given_a_member_already_set_up_and_no_token_typed_When_planned_Then_the_board_is_not_asked_and_the_saved_account_shows()
    {
        // Given
        var world = await SetUpAsync();
        var probe = new MemoryBoardProbe();

        // When
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Ada()], new Dictionary<string, string>(), world.Client, probe);

        // Then
        Assert.Empty(probe.Calls);
        Assert.Null(plan.Error);
        Assert.Null(plan.Members[0].Skipped);
        Assert.Equal("Ada (Studio) → ada-board", plan.Members[0].Line);
    }

    [Fact]
    public async Task Given_a_member_never_set_up_and_no_token_When_planned_Then_the_board_is_not_asked_and_it_says_to_paste_a_token()
    {
        var probe = new MemoryBoardProbe();
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Ada(user: null)], new Dictionary<string, string>(), new World().Client, probe);
        Assert.Empty(probe.Calls);
        Assert.Equal("Paste this member's bot token", plan.Members[0].Skipped);
        Assert.Equal("Ada (Studio) → no account yet", plan.Members[0].Line);
    }

    [Fact]
    public async Task Given_a_discovered_name_that_differs_from_the_baked_one_When_planned_Then_the_script_is_rewritten()
    {
        // Given: set up with the saved name, then the token turns out to be another account
        var world = await SetUpAsync();
        var probe = ProbeFor(("tok-new", Bot("bot-ada")));

        // When
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Ada()], new Dictionary<string, string> { ["ada@studio"] = "tok-new" }, world.Client, probe);

        // Then
        Assert.Contains(BoardStepKind.WriteScript, Kinds(plan.Members[0]));
        Assert.Contains(BoardStepKind.SetToken, Kinds(plan.Members[0]));
    }

    [Fact]
    public async Task Given_an_offline_member_with_a_typed_token_When_planned_Then_the_board_is_not_asked_for_it()
    {
        var probe = ProbeFor(("tok-bo", Bot("bot-bo")));
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Bo(online: false)], new Dictionary<string, string> { ["bo@tower"] = "tok-bo" }, new World().Client, probe);
        Assert.Empty(probe.Calls);
        Assert.Equal("Tower is offline", plan.Members[0].Skipped);
    }

    [Fact]
    public async Task Given_a_plan_with_accounts_and_warnings_When_described_Then_no_token_appears_and_the_account_is_in_the_request()
    {
        // Given
        var probe = ProbeFor(("tok-ada-secret", Human("mduff")));

        // When
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Ada()], AdaToken, new World().Client, probe);

        // Then
        Assert.DoesNotContain("tok-ada-secret", plan.Json(), StringComparison.Ordinal);
        Assert.DoesNotContain("tok-ada-secret", plan.Members[0].Line + string.Join(' ', plan.Members[0].Warnings!), StringComparison.Ordinal);
        Assert.Contains("\"account\":\"mduff\"", plan.Json(), StringComparison.Ordinal);
        Assert.Contains("\"warnings\":1", plan.Json(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Given_a_set_up_run_When_users_are_merged_Then_each_reached_member_gets_its_discovered_username_saved()
    {
        // Given
        var world = new World();
        var tokens = new Dictionary<string, string> { ["ada@studio"] = "tok-1", ["bo@tower"] = "tok-2" };
        var probe = ProbeFor(("tok-1", Bot("bot-ada")), ("tok-2", Bot("bot-bo")));
        var config = Config(adaUser: "old-ada");
        var plan = await BoardWatch.PlanSetupAsync(Group(config), [Ada(), Bo()], tokens, world.Client, probe);
        var results = await BoardWatch.ApplyAsync(plan, Group(config), tokens, world.Client);

        // When
        var next = BoardWatch.UsersAfter(config, plan, results);

        // Then
        Assert.NotNull(next);
        Assert.Equal("bot-ada", next.UserFor("ada", "studio"));
        Assert.Equal("bot-bo", next.UserFor("bo", "tower"));
        Assert.Equal(config.Url, next.Url);
    }

    [Fact]
    public async Task Given_a_member_that_failed_or_was_skipped_When_users_are_merged_Then_its_username_is_not_saved()
    {
        // Given
        var world = new World();
        var tokens = new Dictionary<string, string> { ["ada@studio"] = "tok-1", ["bo@tower"] = "tok-2" };
        var probe = ProbeFor(("tok-1", Bot("bot-ada")), ("tok-2", Bot("bot-bo")));
        var config = Config() with { Users = new Dictionary<string, string>() };
        var plan = await BoardWatch.PlanSetupAsync(Group(config), [Ada(), Bo()], tokens, world.Client, probe);
        world.Studio.FailWrites = "disk full";
        var results = await BoardWatch.ApplyAsync(plan, Group(config), tokens, world.Client);

        // When
        var next = BoardWatch.UsersAfter(config, plan, results);

        // Then
        Assert.NotNull(next);
        Assert.Null(next.UserFor("ada", "studio"));
        Assert.Equal("bot-bo", next.UserFor("bo", "tower"));
    }

    [Fact]
    public async Task Given_usernames_already_saved_When_users_are_merged_Then_nothing_changes()
    {
        // Given
        var world = new World();
        var probe = ProbeFor(("tok-ada-secret", Bot("ada-board")));
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Ada()], AdaToken, world.Client, probe);
        var results = await BoardWatch.ApplyAsync(plan, Group(), AdaToken, world.Client);

        // Then
        Assert.Null(BoardWatch.UsersAfter(Config(), plan, results));
    }

    [Fact]
    public async Task Given_a_plan_with_an_error_When_applied_Then_nothing_is_written_and_every_member_is_skipped_with_it()
    {
        // Given: one member's board can't be reached, so the whole plan carries an error
        var world = new World();
        var tokens = new Dictionary<string, string> { ["ada@studio"] = "tok-1", ["bo@tower"] = "tok-2" };
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Ada(), Bo()], tokens, world.Client, new MemoryBoardProbe { Unreachable = "down" });

        // When
        var results = await BoardWatch.ApplyAsync(plan, Group(), tokens, world.Client);

        // Then
        Assert.All(results, r => { Assert.Equal(BoardOutcome.Skipped, r.Outcome); Assert.Equal(plan.Error, r.Note); });
        Assert.Empty(world.Studio.Calls);
        Assert.Empty(world.Tower.Calls);
    }

    [Fact]
    public async Task Given_two_rows_whose_accounts_differ_only_in_case_When_planned_Then_they_still_count_as_one_account()
    {
        var tokens = new Dictionary<string, string> { ["ada@studio"] = "tok-1", ["bo@tower"] = "tok-2" };
        var probe = ProbeFor(("tok-1", Bot("Bot-Shared")), ("tok-2", Bot("bot-shared")));
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Ada(), Bo()], tokens, new World().Client, probe);
        Assert.All(plan.Members, m => Assert.Single(m.Warnings!));
    }

    [Fact]
    public async Task Given_a_rejected_member_beside_a_good_one_When_planned_Then_only_the_good_one_is_written_and_the_other_is_named()
    {
        // Given
        var world = new World();
        var tokens = new Dictionary<string, string> { ["ada@studio"] = "tok-1", ["bo@tower"] = "tok-bad" };
        var probe = ProbeFor(("tok-1", Bot("bot-ada")));

        // When
        var plan = await BoardWatch.PlanSetupAsync(Group(), [Ada(), Bo()], tokens, world.Client, probe);
        var results = await BoardWatch.ApplyAsync(plan, Group(), tokens, world.Client);

        // Then
        Assert.Equal(["Bo on Tower: the board rejected this token (401)"], plan.SkippedNames);
        Assert.Equal([BoardOutcome.Done, BoardOutcome.Skipped], results.Select(r => r.Outcome));
        Assert.Empty(world.Tower.Calls);
    }

    [Fact]
    public async Task Given_a_set_up_run_When_applied_Then_a_skipped_member_s_name_is_never_saved()
    {
        // Given: Bo's board name is found but its machine is offline
        var world = new World();
        var tokens = new Dictionary<string, string> { ["ada@studio"] = "tok-1", ["bo@tower"] = "tok-2" };
        var probe = ProbeFor(("tok-1", Bot("bot-ada")), ("tok-2", Bot("bot-bo")));
        var config = Config() with { Users = new Dictionary<string, string>() };
        var plan = await BoardWatch.PlanSetupAsync(Group(config), [Ada(), Bo(online: false)], tokens, world.Client, probe);
        var results = await BoardWatch.ApplyAsync(plan, Group(config), tokens, world.Client);

        // Then
        Assert.Equal("bot-ada", BoardWatch.UsersAfter(config, plan, results)!.UserFor("ada", "studio"));
        Assert.Null(BoardWatch.UsersAfter(config, plan, results)!.UserFor("bo", "tower"));
    }

    [Fact]
    public void Given_a_plan_When_its_members_are_listed_Then_the_discovered_accounts_are_keyed_by_member()
    {
        var plan = new BoardPlan([new(Ada(), [], null, Account: Bot("bot-ada")), new(Bo(), [], "x", Account: new BoardAccount(BoardProbeStatus.Rejected))], false);
        Assert.Equal(new Dictionary<string, string> { ["ada@studio"] = "bot-ada" }, plan.Discovered);
    }

    // ---- the fake machine itself behaves like Hermes where Mercury relies on it ----

    [Fact]
    public async Task Given_the_fake_machine_When_a_job_is_created_before_its_script_Then_it_refuses_like_hermes()
    {
        var rest = new MemoryBoardRest("/h", "ada");
        var e = await Assert.ThrowsAsync<GatewayRpcException>(() => rest.SendAsync(HttpMethod.Post, "/api/cron/jobs?profile=ada",
            new JsonObject { ["schedule"] = "every 2m", ["script"] = "x.py", ["no_agent"] = true }, null));
        Assert.Equal(400, e.Code);
    }

    [Fact]
    public async Task Given_the_fake_machine_When_cron_is_listed_without_a_profile_Then_it_refuses_like_a_ticket_caller()
    {
        var rest = new MemoryBoardRest("/h", "ada");
        var e = await Assert.ThrowsAsync<GatewayRpcException>(() => rest.GetAsync("/api/cron/jobs", null));
        Assert.Equal(403, e.Code);
    }
}
