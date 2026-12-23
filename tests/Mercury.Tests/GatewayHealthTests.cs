using System.Text.Json.Nodes;
using Mercury.Core.Gateway;
using Mercury.Core.Gateway.Health;
using Mercury.Core.Groups.Store;
using Mercury.Core.Shell;

namespace Mercury.Tests;

public class GatewayHealthRulesTests
{
    private static GatewayIssue? Only(GatewayFacts facts, GatewayIssueKind kind) => GatewayHealthRules.Evaluate(facts).SingleOrDefault(i => i.Kind == kind);

    private static PlatformFact Connected(string name) => new(name, "connected");

    private static GatewayFacts Healthy => new() { Platforms = [Connected("api_server"), Connected("matrix")] };

    [Fact]
    public void Given_a_healthy_gateway_When_judged_Then_nothing_is_wrong()
    {
        // Given / When
        var issues = GatewayHealthRules.Evaluate(Healthy);
        // Then
        Assert.Empty(issues);
    }

    [Fact]
    public void Given_the_sessions_only_stand_in_When_judged_Then_it_is_a_red_limited_mode_and_nothing_else_is_blamed()
    {
        // Given
        var facts = Healthy with
        {
            SessionsOnly = true,
            Platforms = [new("api_server", "disconnected")],
            Scheduler = new SchedulerFact(5000, 2, 1),
        };
        // When
        var issues = GatewayHealthRules.Evaluate(facts);
        // Then
        var issue = Assert.Single(issues);
        Assert.Equal((GatewayIssueKind.LimitedMode, IssueSeverity.Red), (issue.Kind, issue.Severity));
    }

    [Fact]
    public void Given_a_stopped_gateway_flagged_sessions_only_When_judged_Then_it_is_not_running_not_a_stand_in()
    {
        // Given
        var facts = Healthy with { Running = false, SessionsOnly = true };
        // When
        var issues = GatewayHealthRules.Evaluate(facts);
        // Then
        Assert.Equal([GatewayIssueKind.NotRunning], issues.Select(i => i.Kind));
    }

    [Fact]
    public void Given_a_platform_that_reports_running_When_another_failed_Then_the_failure_is_amber()
    {
        // Given
        var facts = Healthy with { Platforms = [new("matrix", "running"), new("telegram", "fatal")] };
        // When
        var issue = Only(facts, GatewayIssueKind.PlatformFailed);
        // Then
        Assert.Equal(IssueSeverity.Amber, issue?.Severity);
    }

    [Fact]
    public void Given_a_failed_platform_and_a_stopped_scheduler_When_judged_Then_the_red_scheduler_comes_before_the_amber_platform()
    {
        // Given
        var facts = Healthy with { Platforms = [new("matrix", "connected"), new("telegram", "fatal")], Scheduler = new SchedulerFact(5000, 2, 1) };
        // When
        var issues = GatewayHealthRules.Evaluate(facts);
        // Then
        Assert.Equal([GatewayIssueKind.SchedulerStopped, GatewayIssueKind.PlatformFailed], issues.Select(i => i.Kind));
    }

    [Fact]
    public void Given_a_gateway_that_is_not_running_while_platforms_are_configured_When_judged_Then_it_is_red()
    {
        // Given
        var facts = Healthy with { Running = false, ExitReason = "exited 78" };
        // When
        var issue = Only(facts, GatewayIssueKind.NotRunning);
        // Then
        Assert.NotNull(issue);
        Assert.Equal(IssueSeverity.Red, issue.Severity);
        Assert.Contains("exited 78", issue.Raw);
    }

    [Fact]
    public void Given_a_gateway_that_is_not_running_while_jobs_are_enabled_When_judged_Then_it_is_red()
    {
        // Given
        var facts = new GatewayFacts { Running = false, Scheduler = new SchedulerFact(9000, 15, 2) };
        // When / Then
        Assert.NotNull(Only(facts, GatewayIssueKind.NotRunning));
    }

    [Fact]
    public void Given_a_gateway_that_is_not_running_and_has_nothing_configured_When_judged_Then_nothing_is_wrong()
    {
        // Given
        var facts = new GatewayFacts { Running = false };
        // When / Then
        Assert.Empty(GatewayHealthRules.Evaluate(facts));
    }

    [Fact]
    public void Given_a_gateway_that_is_not_running_When_judged_Then_its_platforms_and_scheduler_are_not_blamed_separately()
    {
        // Given
        var facts = new GatewayFacts { Running = false, Platforms = [new("matrix", "fatal")], Scheduler = new SchedulerFact(9000, 2, 1) };
        // When
        var issues = GatewayHealthRules.Evaluate(facts);
        // Then
        Assert.Equal([GatewayIssueKind.NotRunning], issues.Select(i => i.Kind));
    }

    [Fact]
    public void Given_a_failed_platform_beside_a_connected_one_When_judged_Then_it_is_amber_and_names_the_platform_and_its_error()
    {
        // Given
        var facts = Healthy with
        {
            Platforms = [new("api_server", "fatal", "bind_failed", "Could not bind port 8642: address already in use"), Connected("matrix")],
        };
        // When
        var issue = Only(facts, GatewayIssueKind.PlatformFailed);
        // Then
        Assert.NotNull(issue);
        Assert.Equal(IssueSeverity.Amber, issue.Severity);
        Assert.Equal("api_server", issue.Subject);
        Assert.Contains("address already in use", issue.Raw);
        Assert.Contains("bind_failed", issue.Raw);
    }

    [Fact]
    public void Given_every_platform_failed_When_judged_Then_the_failures_are_red()
    {
        // Given
        var facts = Healthy with { Platforms = [new("api_server", "fatal"), new("matrix", "disconnected")] };
        // When
        var issues = GatewayHealthRules.Evaluate(facts);
        // Then
        Assert.Equal(2, issues.Count);
        Assert.All(issues, i => Assert.Equal(IssueSeverity.Red, i.Severity));
    }

    [Theory]
    [InlineData("fatal", null, false, true)]
    [InlineData("disconnected", null, false, true)]
    [InlineData("paused", null, false, true)]
    [InlineData("retrying", "connection refused", false, true)]
    [InlineData("retrying", null, true, true)]
    [InlineData("retrying", null, false, false)]
    [InlineData("connecting", null, false, false)]
    [InlineData("disabled", null, false, false)]
    [InlineData("connected", null, false, false)]
    [InlineData("running", null, false, false)]
    public void Given_a_platform_state_When_judged_Then_only_the_broken_ones_count(string state, string? message, bool attention, bool broken)
    {
        // Given
        var facts = Healthy with { Platforms = [Connected("matrix"), new("telegram", state, null, message, attention)] };
        // When
        var issue = Only(facts, GatewayIssueKind.PlatformFailed);
        // Then
        Assert.Equal(broken, issue is not null);
    }

    [Fact]
    public void Given_two_failed_platforms_When_judged_Then_each_is_listed_by_name()
    {
        // Given
        var facts = Healthy with { Platforms = [Connected("matrix"), new("telegram", "fatal"), new("discord", "fatal")] };
        // When
        var issues = GatewayHealthRules.Evaluate(facts);
        // Then
        Assert.Equal(["discord", "telegram"], issues.Select(i => i.Subject));
    }

    [Fact]
    public void Given_no_service_supervisor_When_judged_Then_it_is_an_amber_warning()
    {
        // Given
        var facts = Healthy with { Supervision = GatewaySupervision.None };
        // When
        var issue = Only(facts, GatewayIssueKind.NoService);
        // Then
        Assert.NotNull(issue);
        Assert.Equal(IssueSeverity.Amber, issue.Severity);
    }

    [Fact]
    public void Given_an_unknown_supervisor_When_judged_Then_nothing_is_claimed()
    {
        // Given
        var facts = Healthy with { Supervision = GatewaySupervision.Unknown };
        // When / Then
        Assert.Empty(GatewayHealthRules.Evaluate(facts));
    }

    [Fact]
    public void Given_a_stand_in_without_a_service_When_judged_Then_both_the_limited_mode_and_the_missing_service_show()
    {
        // Given
        var facts = Healthy with { SessionsOnly = true, Supervision = GatewaySupervision.None };
        // When
        var issues = GatewayHealthRules.Evaluate(facts);
        // Then
        Assert.Equal([GatewayIssueKind.LimitedMode, GatewayIssueKind.NoService], issues.Select(i => i.Kind));
    }

    [Theory]
    [InlineData(600, 2, true)]
    [InlineData(361, 2, true)]
    [InlineData(359, 2, false)]
    [InlineData(299, 1, false)]
    [InlineData(300, 1, false)]
    [InlineData(360, 2, false)]
    [InlineData(2000, 15, false)]
    [InlineData(2701, 15, true)]
    public void Given_a_scheduler_heartbeat_When_judged_Then_it_is_stopped_after_three_intervals_and_five_minutes(double age, double interval, bool stopped)
    {
        // Given
        var facts = Healthy with { Scheduler = new SchedulerFact(age, interval, 1) };
        // When
        var issue = Only(facts, GatewayIssueKind.SchedulerStopped);
        // Then
        Assert.Equal(stopped, issue is not null);
        if (issue is not null) Assert.Equal(IssueSeverity.Red, issue.Severity);
    }

    [Fact]
    public void Given_a_stopped_scheduler_When_judged_Then_the_issue_says_how_many_minutes_it_has_been_quiet()
    {
        // Given
        var facts = Healthy with { Scheduler = new SchedulerFact(1260, 2, 1) };
        // When
        var issue = Only(facts, GatewayIssueKind.SchedulerStopped);
        // Then
        Assert.Equal(21, issue?.Minutes);
    }

    [Fact]
    public void Given_a_heartbeat_part_way_through_a_minute_When_judged_Then_whole_minutes_are_counted()
    {
        // Given
        var facts = Healthy with { Scheduler = new SchedulerFact(1290, 2, 1) };
        // When
        var issue = Only(facts, GatewayIssueKind.SchedulerStopped);
        // Then
        Assert.Equal(21, issue?.Minutes);
    }

    [Fact]
    public void Given_a_gateway_that_is_not_running_without_a_service_When_judged_Then_it_is_listed_with_the_missing_service()
    {
        // Given
        var facts = Healthy with { Running = false, Supervision = GatewaySupervision.None };
        // When
        var issues = GatewayHealthRules.Evaluate(facts);
        // Then
        Assert.Equal([GatewayIssueKind.NotRunning, GatewayIssueKind.NoService], issues.Select(i => i.Kind));
    }

    [Fact]
    public void Given_a_machine_with_nothing_configured_and_no_service_When_judged_Then_it_is_not_warned_about()
    {
        // Given
        var facts = new GatewayFacts { Running = false, Supervision = GatewaySupervision.None };
        // When / Then
        Assert.Empty(GatewayHealthRules.Evaluate(facts));
    }

    [Fact]
    public void Given_no_enabled_jobs_When_the_heartbeat_is_old_Then_the_scheduler_is_not_blamed()
    {
        // Given
        var facts = Healthy with { Scheduler = new SchedulerFact(99999, 2, 0) };
        // When / Then
        Assert.Null(Only(facts, GatewayIssueKind.SchedulerStopped));
    }

    [Fact]
    public void Given_a_pending_plugin_restart_When_judged_Then_it_is_an_amber_warning()
    {
        // Given
        var facts = Healthy with { PluginRestartPending = true };
        // When
        var issue = Only(facts, GatewayIssueKind.PluginRestartPending);
        // Then
        Assert.NotNull(issue);
        Assert.Equal(IssueSeverity.Amber, issue.Severity);
    }

    [Fact]
    public void Given_red_and_amber_problems_When_judged_Then_the_red_one_comes_first()
    {
        // Given
        var facts = Healthy with { Supervision = GatewaySupervision.None, Scheduler = new SchedulerFact(5000, 2, 1), PluginRestartPending = true };
        // When
        var issues = GatewayHealthRules.Evaluate(facts);
        // Then
        Assert.Equal([GatewayIssueKind.SchedulerStopped, GatewayIssueKind.NoService, GatewayIssueKind.PluginRestartPending], issues.Select(i => i.Kind));
    }
}

public class GatewayHealthWordingTests
{
    private static MachineNotice Notice(GatewayFacts facts, string machine = "Tower") =>
        GatewayHealthWording.Notice(machine, GatewayHealthRules.Evaluate(facts), facts.Supervision == GatewaySupervision.Installed)!;

    private static GatewayFacts Healthy => new() { Platforms = [new("api_server", "connected"), new("matrix", "connected")] };

    [Fact]
    public void Given_no_problems_When_worded_Then_there_is_no_notice()
    {
        // Given / When / Then
        Assert.Null(GatewayHealthWording.Notice("Tower", [], true));
    }

    [Fact]
    public void Given_the_stand_in_with_a_service_When_worded_Then_it_names_the_machine_what_is_off_and_offers_a_restart()
    {
        // Given
        var facts = Healthy with { SessionsOnly = true };
        // When
        var notice = Notice(facts);
        // Then
        Assert.Equal(IssueSeverity.Red, notice.Severity);
        Assert.Equal("Tower's gateway is running in a limited mode", notice.Title);
        Assert.Equal("Tower's gateway is running in a limited mode", notice.Tooltip);
        Assert.Contains("scheduled jobs", notice.Items[0].Text);
        Assert.Contains("Chats from Mercury still work", notice.Items[0].Text);
        Assert.Equal(["hermes gateway start"], notice.Commands);
        Assert.True(notice.CanRestart);
        Assert.False(notice.CanSnooze);
    }

    [Fact]
    public void Given_the_stand_in_without_a_service_When_worded_Then_it_gives_install_then_start_and_no_restart_button()
    {
        // Given
        var facts = Healthy with { SessionsOnly = true, Supervision = GatewaySupervision.None };
        // When
        var notice = Notice(facts);
        // Then
        Assert.Equal(["hermes gateway install", "hermes gateway start"], notice.Commands);
        Assert.Equal("hermes gateway install\nhermes gateway start", notice.CopyAll);
        Assert.False(notice.CanRestart);
        Assert.True(notice.CanSnooze);
    }

    [Fact]
    public void Given_a_failed_api_server_When_worded_Then_it_says_collab_groups_cannot_link_and_offers_a_restart()
    {
        // Given
        var facts = Healthy with { Platforms = [new("api_server", "fatal", "bind_failed", "port in use"), new("matrix", "connected")] };
        // When
        var notice = Notice(facts);
        // Then
        Assert.Equal(IssueSeverity.Amber, notice.Severity);
        Assert.Equal("Tower: the API server didn't start", notice.Title);
        Assert.Contains("Collab Groups", notice.Items[0].Text);
        Assert.Equal(["hermes gateway restart"], notice.Commands);
        Assert.True(notice.CanRestart);
        Assert.Contains("api_server", notice.Raw);
        Assert.Contains("port in use", notice.Raw);
    }

    [Fact]
    public void Given_one_failed_platform_When_worded_Then_its_block_has_no_heading_that_repeats_the_title()
    {
        // Given
        var facts = Healthy with { Platforms = [new("api_server", "fatal"), new("matrix", "connected")] };
        // When
        var notice = Notice(facts);
        // Then
        Assert.Null(Assert.Single(notice.Items).Heading);
    }

    [Fact]
    public void Given_a_failed_platform_beside_another_problem_When_worded_Then_its_block_keeps_a_heading()
    {
        // Given
        var facts = Healthy with { Platforms = [new("api_server", "fatal"), new("matrix", "connected")], Supervision = GatewaySupervision.None };
        // When
        var notice = Notice(facts);
        // Then
        Assert.Equal("API server didn't start.", notice.Items[0].Heading);
    }

    [Theory]
    [InlineData("api_server", "API server")]
    [InlineData("matrix", "Matrix")]
    [InlineData("telegram", "Telegram")]
    [InlineData("whatsapp", "WhatsApp")]
    [InlineData("my_chat", "My chat")]
    public void Given_a_platform_id_When_named_Then_it_reads_in_plain_words(string id, string plain)
    {
        // Given / When / Then
        Assert.Equal(plain, GatewayHealthWording.PlatformName(id));
    }

    [Theory]
    [InlineData("fatal", "Tower: Matrix didn't start")]
    [InlineData("disconnected", "Tower: Matrix is disconnected")]
    [InlineData("retrying", "Tower: Matrix isn't connected yet")]
    [InlineData("paused", "Tower: Matrix is paused")]
    public void Given_a_platform_state_When_worded_Then_the_title_says_what_happened(string state, string title)
    {
        // Given
        var facts = Healthy with { Platforms = [new("api_server", "connected"), new("matrix", state, null, "x", true)] };
        // When / Then
        Assert.Equal(title, Notice(facts).Title);
    }

    [Fact]
    public void Given_no_service_When_worded_Then_it_says_it_wont_come_back_and_offers_snooze_not_restart()
    {
        // Given
        var facts = Healthy with { Supervision = GatewaySupervision.None };
        // When
        var notice = Notice(facts);
        // Then
        Assert.Equal(IssueSeverity.Amber, notice.Severity);
        Assert.Equal("Tower won't come back by itself after a restart", notice.Title);
        Assert.Equal(["hermes gateway install"], notice.Commands);
        Assert.True(notice.CanSnooze);
        Assert.False(notice.CanRestart);
    }

    [Fact]
    public void Given_a_stopped_scheduler_When_worded_Then_it_says_for_how_long_and_that_board_checks_are_off()
    {
        // Given
        var facts = Healthy with { Scheduler = new SchedulerFact(1260, 2, 1) };
        // When
        var notice = Notice(facts);
        // Then
        Assert.Equal(IssueSeverity.Red, notice.Severity);
        Assert.Equal("Tower's job scheduler stopped", notice.Title);
        Assert.Contains("21 min", notice.Items[0].Text);
        Assert.Contains("board checks", notice.Items[0].Text);
        Assert.Equal(["hermes gateway restart"], notice.Commands);
    }

    [Fact]
    public void Given_a_gateway_that_is_not_running_When_worded_Then_it_says_so_and_names_the_start_command()
    {
        // Given
        var facts = Healthy with { Running = false };
        // When
        var notice = Notice(facts);
        // Then
        Assert.Equal("Tower's gateway isn't running", notice.Title);
        Assert.Equal(["hermes gateway start"], notice.Commands);
        Assert.True(notice.CanRestart);
    }

    [Fact]
    public void Given_a_pending_plugin_restart_When_worded_with_a_service_Then_it_offers_the_restart()
    {
        // Given
        var facts = Healthy with { PluginRestartPending = true };
        // When
        var notice = Notice(facts);
        // Then
        Assert.Equal("Tower needs a gateway restart", notice.Title);
        Assert.Contains("plugin update", notice.Items[0].Text);
        Assert.True(notice.CanRestart);
        Assert.Empty(notice.Commands);
    }

    [Fact]
    public void Given_a_pending_plugin_restart_When_worded_without_a_service_Then_it_gives_install_then_start()
    {
        // Given
        var facts = Healthy with { PluginRestartPending = true, Supervision = GatewaySupervision.None };
        // When
        var notice = Notice(facts);
        // Then
        Assert.False(notice.CanRestart);
        Assert.Equal(["hermes gateway install", "hermes gateway start"], notice.Commands);
    }

    [Fact]
    public void Given_several_problems_When_worded_Then_the_worst_is_the_title_and_the_tooltip_counts_the_rest()
    {
        // Given
        var facts = Healthy with { SessionsOnly = true, Supervision = GatewaySupervision.None };
        // When
        var notice = Notice(facts);
        // Then
        Assert.Equal("Tower's gateway is running in a limited mode", notice.Title);
        Assert.Equal("Tower's gateway is running in a limited mode (and 1 more)", notice.Tooltip);
        Assert.Equal(2, notice.Items.Count);
        Assert.Equal(IssueSeverity.Red, notice.Severity);
    }

    [Fact]
    public void Given_two_problems_with_the_same_fix_When_worded_Then_each_command_is_listed_once()
    {
        // Given
        var facts = Healthy with { SessionsOnly = true, Supervision = GatewaySupervision.None, PluginRestartPending = true };
        // When
        var notice = Notice(facts);
        // Then
        Assert.Equal(["hermes gateway install", "hermes gateway start"], notice.Commands);
    }

    [Fact]
    public void Given_two_problems_that_share_a_command_When_worded_Then_only_the_first_block_shows_it()
    {
        // Given
        var facts = Healthy with { SessionsOnly = true, Supervision = GatewaySupervision.None };
        // When
        var notice = Notice(facts);
        // Then
        Assert.Equal(["hermes gateway install", "hermes gateway start"], notice.Items[0].Commands);
        Assert.Empty(notice.Items[1].Commands);
    }

    [Fact]
    public void Given_the_no_service_warning_When_worded_Then_it_says_why_mercury_will_not_restart_that_gateway()
    {
        // Given
        var facts = Healthy with { Supervision = GatewaySupervision.None };
        // When
        var notice = Notice(facts);
        // Then
        Assert.Contains("won't restart it for a plugin update", notice.Items[0].Text);
    }

    [Fact]
    public void Given_problems_without_raw_text_When_worded_Then_there_are_no_details()
    {
        // Given
        var facts = Healthy with { Supervision = GatewaySupervision.None };
        // When / Then
        Assert.Null(Notice(facts).Raw);
    }
}

public class GatewayFactsReadingTests
{
    private static JsonNode J(string json) => JsonNode.Parse(json)!;

    private const string Status = """
        {"gateway_running":true,"gateway_state":"running","gateway_busy":false,"active_agents":0,"gateway_exit_reason":"exited 78",
         "gateway_platforms":{
           "matrix":{"state":"connected","error_code":null,"error_message":null,"needs_attention":false},
           "api_server":{"state":"fatal","error_code":"bind_failed","error_message":"in use","needs_attention":true}}}
        """;

    [Fact]
    public void Given_a_status_When_parsed_Then_it_carries_the_running_state_the_exit_reason_and_each_platform()
    {
        // Given / When
        var facts = GatewayFactsReader.Parse(J(Status), null);
        // Then
        Assert.True(facts.Running);
        Assert.Equal("exited 78", facts.ExitReason);
        Assert.Equal(["api_server", "matrix"], facts.Platforms.Select(p => p.Name));
        Assert.Equal(new PlatformFact("api_server", "fatal", "bind_failed", "in use", true), facts.Platforms[0]);
        Assert.Equal(new PlatformFact("matrix", "connected", null, null, false), facts.Platforms[1]);
    }

    [Fact]
    public void Given_a_status_of_a_stopped_gateway_When_parsed_Then_it_is_not_running()
    {
        // Given / When
        var facts = GatewayFactsReader.Parse(J("""{"gateway_running":false,"gateway_state":"stopped"}"""), null);
        // Then
        Assert.False(facts.Running);
        Assert.Empty(facts.Platforms);
    }

    [Fact]
    public void Given_a_status_without_the_running_field_When_parsed_Then_the_gateway_is_not_assumed_to_run()
    {
        // Given / When
        var facts = GatewayFactsReader.Parse(J("""{"version":"1.0.8"}"""), null);
        // Then
        Assert.False(facts.Running);
    }

    [Theory]
    [InlineData("""{"pid": 4, "argv": ["main.py", "gateway", "run", "--quiet", "--idle-exit", "--sessions-only"]}""", true)]
    [InlineData("""{"pid": 4, "argv": ["main.py", "gateway", "run", "--replace"]}""", false)]
    [InlineData("""{"pid": 4}""", false)]
    [InlineData("not json", false)]
    [InlineData(null, false)]
    public void Given_the_gateway_pid_record_When_parsed_Then_only_a_sessions_only_argv_makes_it_the_stand_in(string? pidFile, bool standIn)
    {
        // Given / When
        var facts = GatewayFactsReader.Parse(J("""{"gateway_running":true}"""), null, null, pidFile);
        // Then
        Assert.Equal(standIn, facts.SessionsOnly);
    }

    [Fact]
    public void Given_a_stopped_gateway_with_an_old_stand_in_pid_record_When_parsed_Then_it_is_not_called_a_stand_in()
    {
        // Given / When
        var facts = GatewayFactsReader.Parse(J("""{"gateway_running":false}"""), null, null, """{"argv":["--sessions-only"]}""");
        // Then
        Assert.False(facts.SessionsOnly);
    }

    private static string Job(string profile, bool enabled, string state, string schedule, double? age) =>
        $$"""{"profile":"{{profile}}","enabled":{{enabled.ToString().ToLowerInvariant()}},"state":"{{state}}","schedule":{{schedule}},"scheduler_heartbeat_age_s":{{(age?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null")}}}""";

    private const string Every2 = """{"kind":"interval","minutes":2}""";

    [Fact]
    public void Given_an_enabled_job_When_the_jobs_are_parsed_Then_the_scheduler_has_its_age_interval_and_count()
    {
        // Given
        var jobs = J($"[{Job("a", true, "scheduled", Every2, 983.5)}]");
        // When
        var scheduler = GatewayFactsReader.Scheduler(jobs);
        // Then
        Assert.Equal(new SchedulerFact(983.5, 2, 1), scheduler);
    }

    [Fact]
    public void Given_paused_and_disabled_jobs_When_the_jobs_are_parsed_Then_they_do_not_count()
    {
        // Given
        var jobs = J($"[{Job("a", true, "paused", Every2, 900)},{Job("a", false, "scheduled", Every2, 900)}]");
        // When / Then
        Assert.Null(GatewayFactsReader.Scheduler(jobs));
    }

    [Fact]
    public void Given_jobs_on_two_profiles_When_parsed_Then_the_stalest_profile_stands_for_the_scheduler()
    {
        // Given
        var jobs = J($"[{Job("a", true, "scheduled", Every2, 30)},{Job("b", true, "scheduled", """{"kind":"interval","minutes":15}""", 4000)},{Job("b", true, "scheduled", """{"kind":"interval","minutes":30}""", 4000)}]");
        // When
        var scheduler = GatewayFactsReader.Scheduler(jobs);
        // Then
        Assert.Equal(new SchedulerFact(4000, 15, 2), scheduler);
    }

    [Fact]
    public void Given_a_job_whose_heartbeat_is_unknown_When_parsed_Then_it_is_left_out()
    {
        // Given
        var jobs = J($"[{Job("a", true, "scheduled", Every2, null)}]");
        // When / Then
        Assert.Null(GatewayFactsReader.Scheduler(jobs));
    }

    [Fact]
    public void Given_a_job_on_a_cron_expression_When_parsed_Then_an_hour_is_assumed_between_its_runs()
    {
        // Given
        var jobs = J($"[{Job("a", true, "scheduled", """{"kind":"cron","expr":"0 9 * * *"}""", 100)}]");
        // When
        var scheduler = GatewayFactsReader.Scheduler(jobs);
        // Then
        Assert.Equal(60, scheduler?.ShortestIntervalMinutes);
    }

    [Fact]
    public void Given_two_jobs_on_one_profile_When_parsed_Then_the_freshest_heartbeat_shows_the_ticker_alive()
    {
        // Given
        var jobs = J($"[{Job("a", true, "scheduled", Every2, 4000)},{Job("a", true, "scheduled", Every2, 30)}]");
        // When
        var scheduler = GatewayFactsReader.Scheduler(jobs);
        // Then
        Assert.Equal(new SchedulerFact(30, 2, 2), scheduler);
    }

    [Fact]
    public void Given_jobs_without_a_profile_name_When_parsed_Then_they_count_as_one_scheduler()
    {
        // Given
        var jobs = J("[" + Job("a", true, "scheduled", Every2, 100).Replace("\"profile\":\"a\",", "") + "," + Job("a", true, "scheduled", Every2, 200).Replace("\"profile\":\"a\",", "") + "]");
        // When
        var scheduler = GatewayFactsReader.Scheduler(jobs);
        // Then
        Assert.Equal(new SchedulerFact(100, 2, 2), scheduler);
    }

    [Fact]
    public void Given_an_interval_job_of_zero_minutes_When_parsed_Then_it_does_not_count()
    {
        // Given
        var jobs = J($"[{Job("a", true, "scheduled", """{"kind":"interval","minutes":0}""", 900)}]");
        // When / Then
        Assert.Null(GatewayFactsReader.Scheduler(jobs));
    }

    [Fact]
    public void Given_a_one_time_job_When_the_jobs_are_parsed_Then_it_does_not_count()
    {
        // Given
        var jobs = J($"[{Job("a", true, "scheduled", """{"kind":"once","run_at":"2026-12-24T09:00:00Z"}""", 900)}]");
        // When / Then
        Assert.Null(GatewayFactsReader.Scheduler(jobs));
    }

    [Fact]
    public void Given_an_answer_that_is_not_a_list_When_the_jobs_are_parsed_Then_there_is_no_scheduler()
    {
        // Given / When / Then
        Assert.Null(GatewayFactsReader.Scheduler(J("""{"jobs":[]}""")));
        Assert.Null(GatewayFactsReader.Scheduler(null));
    }

    private sealed class ScriptedRest : IRestClient
    {
        public List<(string Method, string Path)> Calls { get; } = [];
        public Func<string, JsonNode?> Answer { get; set; } = _ => null;

        public Task<RestResponse> GetAsync(string path, string? profileHome, string? etag = null, CancellationToken ct = default)
        {
            Calls.Add(("GET", path));
            return Task.FromResult(new RestResponse(Answer(path), null, false));
        }

        public Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, string? profileHome, CancellationToken ct = default)
        {
            Calls.Add((method.Method, path));
            return Task.FromResult<JsonNode?>(null);
        }

        public void Dispose() { }
    }

    private static JsonNode? Route(string path) => path switch
    {
        "/api/status" => J("""{"gateway_running":true,"gateway_busy":false,"active_agents":0}"""),
        "/api/gateway/migrate/plan" => J("""{"profiles":[{"profile":"default","services":[]}]}"""),
        "/api/cron/jobs" => J("""[{"profile":"a","enabled":true,"state":"scheduled","schedule":{"kind":"interval","minutes":2},"scheduler_heartbeat_age_s":700}]"""),
        _ => null,
    };

    [Fact]
    public async Task Given_a_machine_with_files_When_read_Then_the_pid_record_and_the_jobs_are_read_with_GETs_only()
    {
        // Given
        var files = new MemoryMachineFiles("/u/.hermes");
        files.Put("/u/.hermes/gateway.pid", """{"argv":["main.py","gateway","run","--sessions-only"]}""");
        var rest = new ScriptedRest { Answer = Route };
        // When
        var facts = await new GatewayFactsReader(rest, () => null, files).ReadAsync();
        // Then
        Assert.True(facts.SessionsOnly);
        Assert.Equal(new SchedulerFact(700, 2, 1), facts.Scheduler);
        Assert.All(rest.Calls, c => Assert.Equal("GET", c.Method));
        Assert.Contains(rest.Calls, c => c.Path == "/api/cron/jobs");
    }

    [Fact]
    public async Task Given_a_machine_whose_pid_file_and_jobs_cannot_be_read_When_read_Then_the_rest_still_reads()
    {
        // Given
        var files = new MemoryMachineFiles("/u/.hermes") { Fail = (_, _) => "refused" };
        var rest = new ScriptedRest { Answer = path => path == "/api/cron/jobs" ? throw new GatewayRpcException("GET " + path, 500, "boom") : Route(path) };
        // When
        var facts = await new GatewayFactsReader(rest, () => null, files).ReadAsync();
        // Then
        Assert.False(facts.SessionsOnly);
        Assert.Null(facts.Scheduler);
        Assert.True(facts.Running);
    }

    [Fact]
    public async Task Given_a_reader_without_files_When_read_Then_the_pid_record_is_not_asked_for()
    {
        // Given
        var rest = new ScriptedRest { Answer = Route };
        // When
        var facts = await new GatewayFactsReader(rest, () => null).ReadAsync();
        // Then
        Assert.False(facts.SessionsOnly);
    }
}

public class GatewayWarningSnoozeTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 23, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Given_a_snoozed_warning_When_the_day_has_not_passed_Then_it_is_hidden_and_afterwards_it_returns()
    {
        // Given
        var layout = new ShellLayout().SnoozeGatewayWarning("no-service:h1", Now, TimeSpan.FromHours(24));
        // When / Then
        Assert.True(layout.IsGatewayWarningSnoozed("no-service:h1", Now + TimeSpan.FromHours(23)));
        Assert.False(layout.IsGatewayWarningSnoozed("no-service:h1", Now + TimeSpan.FromHours(24)));
    }

    [Fact]
    public void Given_two_snoozed_warnings_When_both_are_stored_Then_both_hold()
    {
        // Given
        var layout = new ShellLayout().SnoozeGatewayWarning("no-service:h1", Now, TimeSpan.FromHours(24)).SnoozeGatewayWarning("no-service:h2", Now, TimeSpan.FromHours(24));
        // When / Then
        Assert.True(layout.IsGatewayWarningSnoozed("no-service:h1", Now));
        Assert.True(layout.IsGatewayWarningSnoozed("no-service:h2", Now));
    }

    [Fact]
    public void Given_a_snoozed_warning_When_another_machine_is_asked_Then_it_is_not_snoozed()
    {
        // Given
        var layout = new ShellLayout().SnoozeGatewayWarning("no-service:h1", Now, TimeSpan.FromHours(24));
        // When / Then
        Assert.False(layout.IsGatewayWarningSnoozed("no-service:h2", Now));
    }

    [Fact]
    public void Given_an_old_snooze_When_another_is_stored_Then_the_old_one_is_dropped()
    {
        // Given
        var layout = new ShellLayout().SnoozeGatewayWarning("old", Now - TimeSpan.FromDays(3), TimeSpan.FromDays(1)).SnoozeGatewayWarning("new", Now, TimeSpan.FromDays(1));
        // When / Then
        Assert.Equal(["new"], layout.SnoozedGatewayWarnings.Keys);
    }

    [Fact]
    public void Given_a_snooze_When_the_layout_is_reloaded_Then_it_still_holds()
    {
        // Given
        var path = Path.Combine(Path.GetTempPath(), $"mercury-layout-{Guid.NewGuid():N}.json");
        try
        {
            new ShellLayoutStore(path).Update(l => l.SnoozeGatewayWarning("no-service:h1", Now, TimeSpan.FromHours(24)));
            // When
            var reloaded = new ShellLayoutStore(path);
            // Then
            Assert.True(reloaded.Layout.IsGatewayWarningSnoozed("no-service:h1", Now));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
