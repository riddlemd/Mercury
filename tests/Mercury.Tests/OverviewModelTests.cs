using System.Text.Json.Nodes;
using Mercury.Core.Agents;
using Mercury.Core.Chat;
using Mercury.Core.ChatItems;
using Mercury.Core.Overview;

namespace Mercury.Tests;

public class OverviewModelTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 5, 12, 0, 0, TimeSpan.Zero);

    private static ChatItem File(string name, DateTimeOffset? time = null) => new($"/w/{name}", ChatItemKind.File, $"/w/{name}", name, time ?? Now);
    private static ChatItem Image(string name, DateTimeOffset? time = null) => new($"/w/{name}", ChatItemKind.Image, $"/w/{name}", name, time ?? Now);
    private static ChatItem Link(string url, DateTimeOffset? time = null) => new(url, ChatItemKind.Link, url, url, time ?? Now);

    private static ChatItemsSnapshot Snap(IEnumerable<ChatItem> files, IEnumerable<ChatItem>? links = null) =>
        new([], [.. files], [.. links ?? []]);

    // ---- status ----

    [Theory]
    [InlineData(false, 0, OverviewStatus.Idle, "Idle")]
    [InlineData(true, 0, OverviewStatus.Working, "Working")]
    [InlineData(false, 2, OverviewStatus.WaitingOnYou, "Waiting on you")]
    [InlineData(true, 1, OverviewStatus.WaitingOnYou, "Waiting on you")]
    public void Given_a_chat_When_its_status_is_read_Then_waiting_beats_working_beats_idle(bool busy, int prompts, OverviewStatus status, string word)
    {
        // Given / When
        var result = OverviewPlan.StatusOf(busy, prompts);

        // Then
        Assert.Equal(status, result);
        Assert.Equal(word, OverviewPlan.Word(result));
    }

    [Fact]
    public void Given_this_device_When_the_machine_line_is_asked_Then_there_is_none_and_a_remote_names_itself()
    {
        // Given / When / Then
        Assert.Null(OverviewPlan.MachineLine(true, "This device"));
        Assert.Equal("Studio", OverviewPlan.MachineLine(false, "Studio"));
    }

    // ---- section order ----

    [Fact]
    public void Given_nothing_waiting_When_sections_are_planned_Then_needs_is_left_out()
    {
        // Given / When
        var sections = OverviewPlan.Sections(needs: 0);

        // Then
        Assert.Equal(["agent", "schedules", "items"], sections);
    }

    [Fact]
    public void Given_something_waiting_When_sections_are_planned_Then_needs_follows_the_agent_header()
    {
        // Given / When
        var sections = OverviewPlan.Sections(needs: 1);

        // Then
        Assert.Equal(["agent", "needs", "schedules", "items"], sections);
    }

    // ---- needs you ----

    [Fact]
    public void Given_an_approval_and_a_question_When_rows_are_built_Then_each_says_what_waits_and_names_its_card()
    {
        // Given
        var approval = new PendingPrompt { Id = "p1", Kind = PromptKind.Approval, Command = "rm -rf build", Description = "Delete the build folder" };
        var question = new PendingPrompt { Id = "p2", Kind = PromptKind.Clarify, Questions = [new PromptQuestion("q", "Which branch?", [], false)] };

        // When
        var rows = OverviewNeeds.Rows([approval, question]);

        // Then
        Assert.Equal(2, rows.Count);
        Assert.Equal(("p1", "Approval", "Delete the build folder"), (rows[0].PromptId, rows[0].Label, rows[0].Text));
        Assert.Equal(("p2", "Question", "Which branch?"), (rows[1].PromptId, rows[1].Label, rows[1].Text));
    }

    [Fact]
    public void Given_prompts_with_no_words_When_rows_are_built_Then_the_fallbacks_read_plainly()
    {
        // Given
        var approval = new PendingPrompt { Id = "p1", Kind = PromptKind.Approval };
        var question = new PendingPrompt { Id = "p2", Kind = PromptKind.Clarify };

        // When
        var rows = OverviewNeeds.Rows([approval, question]);

        // Then
        Assert.Equal("Approval needed", rows[0].Text);
        Assert.Equal("A question needs your answer", rows[1].Text);
    }

    [Fact]
    public void Given_an_approval_with_only_a_command_When_rows_are_built_Then_the_command_is_shown()
    {
        // Given
        var approval = new PendingPrompt { Id = "p1", Kind = PromptKind.Approval, Command = "  ls -la  " };

        // When
        var rows = OverviewNeeds.Rows([approval]);

        // Then
        Assert.Equal("ls -la", rows[0].Text);
    }

    // ---- items ----

    [Fact]
    public void Given_files_images_and_links_When_chips_are_built_Then_only_present_kinds_show_with_counts_after_all()
    {
        // Given
        var snapshot = Snap([File("a.txt"), Image("b.png"), Image("c.png")], [Link("https://example.com/x")]);

        // When
        var chips = OverviewItems.Chips(snapshot);

        // Then
        Assert.Equal([(ItemFilter.All, 4), (ItemFilter.Files, 1), (ItemFilter.Links, 1), (ItemFilter.Images, 2)], chips.Select(c => (c.Filter, c.Count)));
    }

    [Fact]
    public void Given_only_files_When_chips_are_built_Then_images_and_links_are_not_offered()
    {
        // Given
        var snapshot = Snap([File("a.txt")]);

        // When
        var chips = OverviewItems.Chips(snapshot);

        // Then
        Assert.Equal([ItemFilter.All, ItemFilter.Files], chips.Select(c => c.Filter));
    }

    [Fact]
    public void Given_no_items_When_chips_are_built_Then_there_are_none()
    {
        // Given / When / Then
        Assert.Empty(OverviewItems.Chips(ChatItemsSnapshot.Empty));
    }

    [Fact]
    public void Given_a_filter_that_is_no_longer_present_When_rows_are_built_Then_all_shows()
    {
        // Given
        var snapshot = Snap([File("a.txt")]);

        // When
        var effective = OverviewItems.Effective(snapshot, ItemFilter.Images);
        var rows = OverviewItems.Rows(snapshot, ItemFilter.Images);

        // Then
        Assert.Equal(ItemFilter.All, effective);
        Assert.Single(rows);
    }

    [Fact]
    public void Given_mixed_items_When_rows_are_built_for_all_Then_they_are_newest_first()
    {
        // Given
        var snapshot = Snap([File("old.txt", Now.AddHours(-3)), Image("new.png", Now)], [Link("https://example.com/guide", Now.AddHours(-1))]);

        // When
        var rows = OverviewItems.Rows(snapshot, ItemFilter.All);

        // Then
        Assert.Equal(["new.png", "Guide", "old.txt"], rows.Select(r => r.Title));
    }

    [Fact]
    public void Given_each_kind_When_rows_are_filtered_Then_only_that_kind_remains_with_its_tag()
    {
        // Given
        var snapshot = Snap([File("notes.md"), Image("shot.PNG")], [Link("https://example.com/some-guide")]);

        // When
        var files = OverviewItems.Rows(snapshot, ItemFilter.Files);
        var images = OverviewItems.Rows(snapshot, ItemFilter.Images);
        var links = OverviewItems.Rows(snapshot, ItemFilter.Links);

        // Then
        Assert.Equal([("notes.md", "MD")], files.Select(r => (r.Title, r.Tag)));
        Assert.Equal([("shot.PNG", "PNG")], images.Select(r => (r.Title, r.Tag)));
        Assert.Equal([("Some Guide", "LINK")], links.Select(r => (r.Title, r.Tag)));
    }

    [Fact]
    public void Given_an_empty_chat_When_the_items_note_is_asked_Then_it_says_where_files_will_show()
    {
        // Given / When / Then
        Assert.Equal("Files from this chat show up here", OverviewCopy.ItemsEmpty);
        Assert.Equal("No schedules for this agent", OverviewCopy.SchedulesEmpty);
    }

    // ---- schedules ----

    private static RoutineRow Job(string id, string name, bool enabled = true, string state = "scheduled", DateTimeOffset? next = null, string? lastStatus = null, bool noAgent = false) =>
        new(id, name, "every 1h", enabled, state, lastStatus, null, next, null, "", noAgent);

    [Fact]
    public void Given_a_scheduled_job_When_its_row_is_built_Then_it_names_the_next_run_and_offers_pause()
    {
        // Given
        var job = Job("j1", "Daily digest", next: Now.AddHours(2));

        // When
        var row = OverviewSchedules.Row(job, Now);

        // Then
        Assert.Equal("Daily digest", row.Name);
        Assert.Equal("Next in 2h", row.When);
        Assert.True(row.CanToggle);
        Assert.False(row.Paused);
        Assert.Equal("Pause Daily digest", row.ToggleLabel);
        Assert.Equal("pause", row.ToggleAction);
    }

    [Fact]
    public void Given_a_paused_job_When_its_row_is_built_Then_it_says_paused_and_offers_resume()
    {
        // Given
        var job = Job("j1", "Daily digest", enabled: false, state: "paused", next: Now.AddHours(2));

        // When
        var row = OverviewSchedules.Row(job, Now);

        // Then
        Assert.Equal("Paused", row.When);
        Assert.True(row.Paused);
        Assert.Equal("Resume Daily digest", row.ToggleLabel);
        Assert.Equal("resume", row.ToggleAction);
    }

    [Fact]
    public void Given_a_finished_job_When_its_row_is_built_Then_it_cannot_be_toggled()
    {
        // Given
        var job = Job("j1", "One shot", state: "completed");

        // When
        var row = OverviewSchedules.Row(job, Now);

        // Then
        Assert.Equal("Done", row.When);
        Assert.False(row.CanToggle);
    }

    [Fact]
    public void Given_a_scheduled_job_with_no_known_next_run_When_its_row_is_built_Then_it_shows_its_schedule()
    {
        // Given
        var job = Job("j1", "Odd one");

        // When
        var row = OverviewSchedules.Row(job, Now);

        // Then
        Assert.Equal("every 1h", row.When);
    }

    [Fact]
    public void Given_a_failing_job_When_its_row_is_built_Then_the_last_failure_is_noted()
    {
        // Given
        var job = Job("j1", "Flaky", next: Now.AddMinutes(30), lastStatus: "error");

        // When
        var row = OverviewSchedules.Row(job, Now);

        // Then
        Assert.Equal("Next in 30m · last run failed", row.When);
        Assert.True(row.Failing);
    }

    [Fact]
    public void Given_the_board_check_job_When_its_row_is_built_Then_it_uses_the_page_wording()
    {
        // Given
        var job = Job("j1", Mercury.Core.Groups.Board.BoardNames.AgentJobName, next: Now.AddMinutes(5));

        // When
        var row = OverviewSchedules.Row(job, Now);

        // Then
        Assert.Equal("Board check", row.Name);
    }

    [Fact]
    public void Given_a_machine_that_is_offline_When_the_section_is_described_Then_it_is_a_one_line_note_with_no_rows()
    {
        // Given / When
        var section = OverviewSchedules.Describe(online: false, loaded: false, failed: false, jobs: [], machine: "Studio", Now);

        // Then
        Assert.Equal(SchedulePhase.Unavailable, section.Phase);
        Assert.Equal("Schedules aren't available while Studio is offline", section.Note);
        Assert.Empty(section.Rows);
    }

    [Fact]
    public void Given_a_machine_whose_cron_route_fails_When_the_section_is_described_Then_the_note_never_carries_the_error()
    {
        // Given / When
        var section = OverviewSchedules.Describe(online: true, loaded: true, failed: true, jobs: [], machine: "Studio", Now);

        // Then
        Assert.Equal(SchedulePhase.Unavailable, section.Phase);
        Assert.Equal("Couldn't read schedules from Studio", section.Note);
    }

    [Fact]
    public void Given_a_read_still_running_When_the_section_is_described_Then_it_says_loading()
    {
        // Given / When
        var section = OverviewSchedules.Describe(online: true, loaded: false, failed: false, jobs: [], machine: "Studio", Now);

        // Then
        Assert.Equal(SchedulePhase.Loading, section.Phase);
        Assert.Equal("Loading…", section.Note);
    }

    [Fact]
    public void Given_an_agent_with_no_jobs_When_the_section_is_described_Then_the_empty_wording_shows()
    {
        // Given / When
        var section = OverviewSchedules.Describe(online: true, loaded: true, failed: false, jobs: [], machine: "Studio", Now);

        // Then
        Assert.Equal(SchedulePhase.Empty, section.Phase);
        Assert.Equal("No schedules for this agent", section.Note);
    }

    [Fact]
    public void Given_jobs_When_the_section_is_described_Then_rows_follow_in_order()
    {
        // Given
        var jobs = new[] { Job("a", "First"), Job("b", "Second") };

        // When
        var section = OverviewSchedules.Describe(online: true, loaded: true, failed: false, jobs, machine: "Studio", Now);

        // Then
        Assert.Equal(SchedulePhase.Rows, section.Phase);
        Assert.Null(section.Note);
        Assert.Equal(["First", "Second"], section.Rows.Select(r => r.Name));
    }
}
