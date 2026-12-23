using System.Text.Json.Nodes;
using Mercury.Core.Agents;
using Mercury.Core.Schedules;
using Mercury.Core.Sessions;

namespace Mercury.Tests;

public class ScheduleParseTests
{
    [Fact]
    public void Given_script_and_agent_jobs_When_parsed_Then_the_extra_fields_come_through()
    {
        // Given
        var body = JsonNode.Parse("""
            [{"id":"a","name":"Digest","prompt":"Summarize","schedule":{"kind":"cron","expr":"0 9 * * *","display":"At 09:00"},"deliver":"telegram","enabled":true,"state":"scheduled"},
             {"id":"b","name":"board-watch","no_agent":true,"script":"watch.py","schedule":{"kind":"interval","minutes":120,"display":"every 2h"},"enabled":true},
             {"id":"c","name":"Later","schedule":{"kind":"once","run_at":"2026-12-24T09:00:00+00:00","display":"once at 2026-12-24 09:00"}}]
            """);

        // When
        var jobs = AgentParse.Routines(body);

        // Then
        Assert.Equal(["a:False:telegram:0 9 * * *", "b:True:local:every 2h", "c:False:local:2026-12-24T09:00:00+00:00"],
            jobs.Select(j => $"{j.Id}:{j.NoAgent}:{j.Deliver}:{j.ScheduleText}"));
        Assert.Equal("watch.py", jobs[1].Script);
        Assert.Equal(["At 09:00", "every 2h"], [jobs[0].Schedule, jobs[1].Schedule]);
    }

    [Theory]
    [InlineData(1, "every 1m")]
    [InlineData(90, "every 90m")]
    [InlineData(120, "every 2h")]
    [InlineData(2160, "every 36h")]
    [InlineData(1440, "every 1d")]
    [InlineData(10080, "every 7d")]
    public void Given_an_interval_in_minutes_When_worded_Then_it_uses_the_largest_whole_unit(long minutes, string expected)
    {
        // Given
        var body = JsonNode.Parse($$$"""[{"id":"a","schedule":{"kind":"interval","minutes":{{{minutes}}},"display":"every {{{minutes}}}m"}}]""");

        // When
        var job = AgentParse.Routines(body)[0];

        // Then
        Assert.Equal(expected, job.ScheduleText);
        Assert.Equal(expected, job.Schedule);
    }

    [Fact]
    public void Given_a_cron_schedule_that_also_carries_minutes_When_parsed_Then_it_is_not_worded_as_an_interval()
    {
        // Given
        var body = JsonNode.Parse("""[{"id":"a","schedule":{"kind":"cron","expr":"0 9 * * *","minutes":60,"display":"At 09:00"}}]""");

        // When
        var job = AgentParse.Routines(body)[0];

        // Then
        Assert.Equal("0 9 * * *", job.ScheduleText);
        Assert.Equal("At 09:00", job.Schedule);
    }

    [Fact]
    public void Given_a_schedule_given_as_a_plain_string_When_parsed_Then_it_is_also_the_editable_text()
    {
        // Given
        var body = JsonNode.Parse("""[{"id":"a","schedule":"every 2h"}]""");

        // When
        var job = AgentParse.Routines(body)[0];

        // Then
        Assert.Equal("every 2h", job.ScheduleText);
    }

    [Fact]
    public void Given_the_delivery_targets_route_When_parsed_Then_targets_keep_order_and_home_state()
    {
        // Given
        var body = JsonNode.Parse("""{"targets":[{"id":"local","name":"Local (save only)","home_target_set":true},{"id":"telegram","name":"Telegram","home_target_set":false},{"name":"no id"}]}""");

        // When
        var targets = AgentParse.DeliveryTargets(body);

        // Then
        Assert.Equal(["local:Local (save only):True", "telegram:Telegram:False"], targets.Select(t => $"{t.Id}:{t.Name}:{t.HomeTargetSet}"));
    }

    [Fact]
    public void Given_a_target_without_a_name_When_parsed_Then_its_id_names_it()
    {
        // Given
        var body = JsonNode.Parse("""{"targets":[{"id":"discord"}]}""");

        // When
        var target = AgentParse.DeliveryTargets(body)[0];

        // Then
        Assert.Equal(("discord", true), (target.Name, target.HomeTargetSet));
    }
}

public class ScheduleWordingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

    private static RoutineRow Job(string state = "scheduled", bool enabled = true, string? status = null, string? error = null,
        DateTimeOffset? next = null, DateTimeOffset? last = null, bool script = false) =>
        new("j", "Job", "every 2h", enabled, state, status, error, next, last, "Do it", script);

    [Theory]
    [InlineData("scheduled", true, null, JobState.Scheduled)]
    [InlineData("paused", false, null, JobState.Paused)]
    [InlineData("scheduled", false, null, JobState.Paused)]
    [InlineData("scheduled", true, "error", JobState.Failing)]
    [InlineData("error", true, null, JobState.Failing)]
    [InlineData("completed", false, "ok", JobState.Done)]
    [InlineData("completed", true, "error", JobState.Done)]
    [InlineData("paused", true, "error", JobState.Paused)]
    public void Given_a_job_When_its_state_is_read_Then_the_chip_says_what_the_person_needs(string state, bool enabled, string? status, JobState expected)
    {
        // Given
        var job = Job(state, enabled, status);

        // When
        var chip = ScheduleWording.StateOf(job);

        // Then
        Assert.Equal(expected, chip);
    }

    [Fact]
    public void Given_each_state_When_labelled_Then_the_words_match_the_chip()
    {
        // Given / When / Then
        Assert.Equal(["Scheduled", "Paused", "Failing", "Done"],
            new[] { JobState.Scheduled, JobState.Paused, JobState.Failing, JobState.Done }.Select(ScheduleWording.Label));
    }

    [Fact]
    public void Given_a_failing_job_When_titled_Then_the_last_error_shows_otherwise_nothing()
    {
        // Given
        var failing = Job(status: "error", error: "boom");
        var failingNoText = Job(status: "error");

        // When / Then
        Assert.Equal("boom", ScheduleWording.Title(failing));
        Assert.Equal("The last run failed.", ScheduleWording.Title(failingNoText));
        Assert.Equal("The last run failed.", ScheduleWording.Title(Job(status: "error", error: "  ")));
        Assert.Null(ScheduleWording.Title(Job()));
    }

    [Theory]
    [InlineData(0, "just now")]
    [InlineData(59, "in <1m")]
    [InlineData(1, "in <1m")]
    [InlineData(60, "in 1m")]
    [InlineData(59 * 60, "in 59m")]
    [InlineData(3600, "in 1h")]
    [InlineData(2 * 3600 + 1800, "in 2h")]
    [InlineData(23 * 3600 + 3599, "in 23h")]
    [InlineData(24 * 3600, "in 1d")]
    [InlineData(3 * 24 * 3600, "in 3d")]
    [InlineData(-30, "just now")]
    [InlineData(-60, "1m ago")]
    [InlineData(-2 * 3600, "2h ago")]
    [InlineData(-5 * 24 * 3600, "5d ago")]
    public void Given_a_time_When_worded_relative_to_now_Then_it_reads_in_the_coarsest_unit(int seconds, string expected)
    {
        // Given
        var when = Now.AddSeconds(seconds);

        // When
        var text = ScheduleWording.Relative(when, Now);

        // Then
        Assert.Equal(expected, text);
    }

    [Fact]
    public void Given_jobs_When_the_next_run_is_worded_Then_only_a_live_job_with_a_time_has_one()
    {
        // Given
        var live = Job(next: Now.AddHours(2));
        var paused = Job("paused", false, next: Now.AddHours(2));
        var done = Job("completed", false, next: Now.AddHours(2));
        var untimed = Job();
        var failing = Job(status: "error", next: Now.AddHours(1));

        // When / Then
        Assert.Equal("in 1h", ScheduleWording.NextRun(failing, Now));
        Assert.Equal("in 2h", ScheduleWording.NextRun(live, Now));
        Assert.Equal("", ScheduleWording.NextRun(paused, Now));
        Assert.Equal("", ScheduleWording.NextRun(done, Now));
        Assert.Equal("", ScheduleWording.NextRun(untimed, Now));
    }

    [Fact]
    public void Given_jobs_When_the_last_run_is_worded_Then_time_and_outcome_show()
    {
        // Given
        var ok = Job(status: "ok", last: Now.AddHours(-3));
        var failed = Job(status: "error", last: Now.AddMinutes(-5));
        var never = Job();

        // When / Then
        Assert.Equal("3h ago · ok", ScheduleWording.LastRun(ok, Now));
        Assert.Equal("5m ago · failed", ScheduleWording.LastRun(failed, Now));
        Assert.Equal("never run", ScheduleWording.LastRun(never, Now));
    }

    [Fact]
    public void Given_a_script_job_When_asked_what_it_allows_Then_it_is_not_editable_but_still_controllable()
    {
        // Given
        var script = Job(script: true);
        var agent = Job();
        var done = Job("completed", false);

        // When / Then
        Assert.False(ScheduleWording.CanEdit(script));
        Assert.True(ScheduleWording.CanEdit(agent));
        Assert.True(ScheduleWording.CanToggle(script));
        Assert.False(ScheduleWording.CanToggle(done));
    }
}

public class ScheduleDraftTests
{
    private static RoutineRow Job() =>
        new("j1", "Digest", "0 9 * * *", true, "scheduled", null, null, null, null, "Summarize the news", false, null, "local", "0 9 * * *");

    [Theory]
    [InlineData("", "every 2h", "Give the job a prompt first.")]
    [InlineData("  ", "every 2h", "Give the job a prompt first.")]
    [InlineData("Do it", "", "Give the job a schedule first, for example “every 2h”.")]
    [InlineData("Do it", " ", "Give the job a schedule first, for example “every 2h”.")]
    public void Given_a_blank_prompt_or_schedule_When_checked_Then_the_form_says_which(string prompt, string schedule, string expected)
    {
        // Given
        var draft = new ScheduleDraft("n", prompt, schedule, "local");

        // When
        var problem = draft.Problem();

        // Then
        Assert.Equal(expected, problem);
    }

    [Fact]
    public void Given_prompt_and_schedule_When_checked_Then_there_is_no_problem()
    {
        // Given
        var draft = new ScheduleDraft("", "Do it", "every 2h", "local");

        // When / Then
        Assert.Null(draft.Problem());
    }

    [Fact]
    public void Given_a_filled_draft_When_the_create_body_is_built_Then_it_carries_trimmed_fields()
    {
        // Given
        var draft = new ScheduleDraft(" Digest ", " Summarize ", " 0 9 * * * ", "telegram");

        // When
        var body = draft.CreateBody();

        // Then
        Assert.Equal("""{"prompt":"Summarize","schedule":"0 9 * * *","deliver":"telegram","name":"Digest"}""", body.ToJsonString());
    }

    [Fact]
    public void Given_no_name_or_target_When_the_create_body_is_built_Then_name_is_left_out_and_delivery_is_local()
    {
        // Given
        var draft = new ScheduleDraft("  ", "Do it", "30m", "");

        // When
        var body = draft.CreateBody();

        // Then
        Assert.Equal("""{"prompt":"Do it","schedule":"30m","deliver":"local"}""", body.ToJsonString());
    }

    [Fact]
    public void Given_a_job_When_a_draft_is_made_from_it_Then_the_form_is_prefilled_with_its_editable_text()
    {
        // Given
        var job = Job();

        // When
        var draft = ScheduleDraft.From(job);

        // Then
        Assert.Equal(new ScheduleDraft("Digest", "Summarize the news", "0 9 * * *", "local"), draft);
    }

    [Fact]
    public void Given_an_untouched_draft_When_the_update_is_built_Then_there_is_nothing_to_send()
    {
        // Given
        var job = Job();

        // When
        var body = ScheduleDraft.From(job).UpdateBody(job);

        // Then
        Assert.Null(body);
    }

    [Theory]
    [InlineData("name", """{"name":"Morning"}""")]
    [InlineData("prompt", """{"prompt":"Be brief"}""")]
    [InlineData("schedule", """{"schedule":"every 2h"}""")]
    [InlineData("deliver", """{"deliver":"telegram"}""")]
    public void Given_one_changed_field_When_the_update_is_built_Then_only_that_field_is_sent(string field, string expected)
    {
        // Given
        var job = Job();
        var draft = ScheduleDraft.From(job);
        draft = field switch
        {
            "name" => draft with { Name = " Morning " },
            "prompt" => draft with { Prompt = "Be brief" },
            "schedule" => draft with { Schedule = "every 2h" },
            _ => draft with { Deliver = "telegram" },
        };

        // When
        var body = draft.UpdateBody(job);

        // Then
        Assert.Equal(expected, body?.ToJsonString());
    }

    [Fact]
    public void Given_a_target_cleared_When_the_update_is_built_Then_delivery_goes_back_to_local()
    {
        // Given
        var job = Job() with { Deliver = "telegram" };
        var draft = ScheduleDraft.From(job) with { Deliver = "" };

        // When
        var body = draft.UpdateBody(job);

        // Then
        Assert.Equal("""{"deliver":"local"}""", body?.ToJsonString());
    }

    [Fact]
    public void Given_a_job_whose_display_differs_from_its_parsable_text_When_edited_Then_the_form_shows_the_parsable_text()
    {
        // Given
        var job = Job() with { Schedule = "every 2 hours", ScheduleText = "every 120m" };

        // When
        var draft = ScheduleDraft.From(job);

        // Then
        Assert.Equal("every 120m", draft.Schedule);
    }

    [Fact]
    public void Given_a_job_without_stored_schedule_text_When_edited_Then_the_display_text_is_the_baseline()
    {
        // Given
        var job = Job() with { ScheduleText = null, Schedule = "every 30m" };

        // When
        var draft = ScheduleDraft.From(job);

        // Then
        Assert.Equal("every 30m", draft.Schedule);
        Assert.Null(draft.UpdateBody(job));
    }
}

public class ScheduleGroupsTests
{
    private static ProfileInfo Agent(string name, string label) => new(name, "/h/" + name, label, "#fff", name == "default", false);

    private static RoutineRow Job(string id, string name, string state = "scheduled", bool enabled = true, DateTimeOffset? next = null) =>
        new(id, name, "every 2h", enabled, state, null, null, next, null, "p");

    [Fact]
    public void Given_jobs_per_agent_When_grouped_Then_groups_follow_the_roster_and_skip_agents_without_jobs()
    {
        // Given
        var roster = new[] { Agent("default", "Hermes"), Agent("coder", "Coder"), Agent("idle", "Idle") };
        var jobs = new Dictionary<string, IReadOnlyList<RoutineRow>>
        {
            ["coder"] = [Job("1", "A")],
            ["default"] = [Job("2", "B")],
            ["idle"] = [],
        };

        // When
        var groups = ScheduleGroups.Build(roster, jobs);

        // Then
        Assert.Equal(["default", "coder"], groups.Select(g => g.Agent.Name));
    }

    [Fact]
    public void Given_jobs_of_an_agent_not_in_the_roster_When_grouped_Then_they_follow_under_their_own_name()
    {
        // Given
        var roster = new[] { Agent("default", "Hermes") };
        var jobs = new Dictionary<string, IReadOnlyList<RoutineRow>> { ["ghost"] = [Job("1", "A")], ["default"] = [Job("2", "B")] };

        // When
        var groups = ScheduleGroups.Build(roster, jobs);

        // Then
        Assert.Equal(["default", "ghost"], groups.Select(g => g.Agent.Name));
        Assert.Equal("ghost", groups[1].Agent.Label);
    }

    [Fact]
    public void Given_mixed_jobs_When_sorted_Then_live_jobs_come_by_next_run_then_paused_and_done_by_name()
    {
        // Given
        var now = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
        var roster = new[] { Agent("default", "Hermes") };
        var jobs = new Dictionary<string, IReadOnlyList<RoutineRow>>
        {
            ["default"] =
            [
                Job("p", "zeta", "paused", false, now.AddHours(1)),
                Job("n", "untimed"),
                Job("late", "late", next: now.AddHours(5)),
                Job("d", "Alpha", "completed", false),
                Job("soon", "soon", next: now.AddHours(1)),
                Job("p2", "beta", "paused", false),
            ],
        };

        // When
        var order = ScheduleGroups.Build(roster, jobs)[0].Jobs.Select(j => j.Id);

        // Then
        Assert.Equal(["soon", "late", "n", "d", "p2", "p"], order);
    }
}

public class BoardCheckRowTests
{
    private static RoutineRow Job(string name) => new("j", name, "every 2m", true, "scheduled", null, null, null, null, "", NoAgent: true, Script: "x.py", Deliver: "bot-chat");

    [Fact]
    public void Given_the_agents_board_check_job_When_its_row_is_named_Then_it_reads_Board_check()
    {
        // Given
        var job = Job(Mercury.Core.Groups.Board.BoardNames.AgentJobName);

        // When
        var name = ScheduleWording.DisplayName(job);

        // Then
        Assert.Equal("Board check", name);
    }

    [Theory]
    [InlineData("mercury-board-studio-1a2b3c", "Board check (older, one group)")]
    [InlineData("Morning summary", "Morning summary")]
    [InlineData("mercury-board", "mercury-board")]
    [InlineData("mercury-board-", "mercury-board-")]
    public void Given_other_jobs_When_named_Then_an_older_per_group_check_is_labelled_and_every_other_name_is_kept(string name, string shown)
    {
        Assert.Equal(shown, ScheduleWording.DisplayName(Job(name)));
    }

    [Fact]
    public void Given_a_prompt_job_that_merely_starts_like_an_older_check_When_named_Then_it_keeps_its_own_name()
    {
        var job = Job("mercury-board-notes") with { NoAgent = false };
        Assert.Equal("mercury-board-notes", ScheduleWording.DisplayName(job));
    }

    [Fact]
    public void Given_the_board_check_job_When_its_tag_is_asked_Then_it_says_it_covers_every_group_of_the_agent()
    {
        Assert.Equal("Covers every group this agent is in", ScheduleWording.Note(Job(Mercury.Core.Groups.Board.BoardNames.AgentJobName)));
        Assert.Null(ScheduleWording.Note(Job("Morning summary")));
    }
}
