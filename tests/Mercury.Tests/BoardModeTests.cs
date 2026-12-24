using Mercury.Core.Groups;
using Mercury.Core.Groups.Board;
using Mercury.Core.Groups.Store;

namespace Mercury.Tests;

/// <summary>A group tracks its work either in its own file (a <c>### member</c> section each, a Hand-offs log) or on an external
/// task board (a generic column workflow); the rules and the file's Board section follow the mode.</summary>
public class BoardModeTests
{
    private static readonly BoardConfig Board = new(BoardKind.Vikunja, "https://board.example", "12", 2, new Dictionary<string, string>());

    private static GroupFile Parse(string text) => GroupFileParser.Parse(text, "group.md").Group ?? throw new Xunit.Sdk.XunitException("unparsable");

    // A file as Mercury makes it for a group without a board, with two members (each with a ### section) and a note in one.
    private static string FileModeGroup()
    {
        var text = GroupTemplates.NewFile("Crew", "Ship it", "acme/crew", GroupTemplates.DefaultRules, new GroupOptions(null, true, null, []));
        text = GroupFileEditor.AddMember(text, new GroupMember("ada", "studio", ["macos"], "studio/ada"));
        text = GroupFileEditor.AddMember(text, new GroupMember("bo", "tower", ["linux"], "tower/bo"));
        return text.Replace("### studio/ada\n", "### studio/ada\n- Now: porting the parser\n", StringComparison.Ordinal)
            .Replace("<!-- Newest first. One line each: date, from → to, what, status. -->", "<!-- Newest first. One line each: date, from → to, what, status. -->\n2026-12-01, Ada → Bo, run the suite, done", StringComparison.Ordinal);
    }

    private static string BoardBodyOf(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var start = Array.FindIndex(lines, l => l.TrimEnd() == "## Board") + 1;
        var end = Array.FindIndex(lines, start, l => l.StartsWith("## ", StringComparison.Ordinal) || l.StartsWith("### ", StringComparison.Ordinal));
        return string.Join("\n", lines[start..(end < 0 ? lines.Length : end)]).Trim();
    }

    // ---- the two texts ----

    [Fact]
    public void Given_the_task_board_mode_When_its_track_rule_is_read_Then_it_is_the_agreed_bullet()
    {
        Assert.Equal("- Track your work on the task board, not in the group file: move your card when you start, finish or get blocked, and post results as comments on it.", BoardModeText.TaskTrackRule);
        Assert.Equal(BoardModeText.TaskTrackRule, StoreRules.TaskBoardRule);
        Assert.Equal(BoardModeText.TaskTrackRule, BoardModeText.TrackRule(taskBoard: true));
    }

    [Fact]
    public void Given_the_file_mode_When_its_track_rule_is_read_Then_it_is_todays_template_bullet()
    {
        Assert.Equal("- Keep your Board section below current: update it when you start, finish or get blocked.", BoardModeText.FileTrackRule);
        Assert.Equal(BoardModeText.FileTrackRule, StoreRules.FileBoardRule);
        Assert.Equal(BoardModeText.FileTrackRule, BoardModeText.TrackRule(taskBoard: false));
        Assert.Contains(BoardModeText.FileTrackRule, GroupTemplates.DefaultRules, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_the_file_mode_When_its_board_text_is_read_Then_each_member_keeps_its_own_section()
    {
        Assert.StartsWith("Each member keeps its own section current: update it when you start, finish or get blocked on something the others should know.", BoardModeText.FileBoardBody, StringComparison.Ordinal);
        Assert.Equal(BoardModeText.FileBoardBody, BoardModeText.BoardBody(taskBoard: false, oldNotes: true));
    }

    [Fact]
    public void Given_the_task_board_mode_When_its_board_text_is_read_Then_it_is_a_generic_column_workflow_with_optional_backlog_and_review()
    {
        var text = BoardModeText.TaskBoardBody;

        Assert.StartsWith("Work is tracked on the group's task board, not in the group file.", text, StringComparison.Ordinal);
        Assert.Contains("Pick up only the cards assigned to you from the to-do column; leave unassigned cards for the user to assign.", text, StringComparison.Ordinal);
        Assert.Contains("in-progress column", text, StringComparison.Ordinal);
        Assert.Contains("Before starting a card, check you aren't already working on it in another chat.", text, StringComparison.Ordinal);
        Assert.Contains("goes back to the to-do column with a comment saying what it waits on", text, StringComparison.Ordinal);
        Assert.Contains("waiting on the user, another member or an outside event", text, StringComparison.Ordinal);
        Assert.Contains("If the board has a Backlog column, never pull from it", text, StringComparison.Ordinal);
        Assert.Contains("If it has a Review column, every finished card goes there for a person to check; only a person moves a card from Review to Done, never you.", text, StringComparison.Ordinal);
        Assert.Contains("Without a Review column, move your finished card to Done yourself.", text, StringComparison.Ordinal);
        Assert.Contains("assign the card to their board account and comment on it", text, StringComparison.Ordinal);
        Assert.Contains("Post results as comments on the card", text, StringComparison.Ordinal);
        Assert.DoesNotContain("###", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Hand-offs", text, StringComparison.Ordinal);
        Assert.DoesNotContain("## ", text, StringComparison.Ordinal);
        Assert.DoesNotContain("front matter", text, StringComparison.Ordinal);
        Assert.DoesNotContain("below", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_the_task_board_track_rule_When_read_Then_it_does_not_send_the_bot_to_a_section_it_is_not_given()
    {
        Assert.DoesNotContain("Board below", BoardModeText.TaskTrackRule, StringComparison.Ordinal);
        Assert.DoesNotContain("see Board", BoardModeText.TaskTrackRule, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_the_task_board_mode_with_old_notes_When_its_board_text_is_read_Then_it_points_at_the_read_only_old_notes_section()
    {
        var withNotes = BoardModeText.BoardBody(taskBoard: true, oldNotes: true);

        Assert.StartsWith(BoardModeText.TaskBoardBody, withNotes, StringComparison.Ordinal);
        Assert.Equal("## Old notes (from before the task board; read-only)", BoardModeText.OldNotesHeading);
        Assert.Contains("Old notes", withNotes, StringComparison.Ordinal);
        Assert.Contains("read-only", withNotes, StringComparison.Ordinal);
        Assert.DoesNotContain("## ", withNotes, StringComparison.Ordinal);
        Assert.Equal(BoardModeText.TaskBoardBody, BoardModeText.BoardBody(taskBoard: true, oldNotes: false));
    }

    // ---- the workflow reaches the bot in its rules ----

    [Fact]
    public void Given_a_task_board_When_the_rules_are_pushed_Then_the_column_workflow_follows_the_file_note_and_precedes_the_board_line()
    {
        var line = BoardRules.Line(Board, "ada-board")!;

        var pushed = StoreRules.For("Be kind.\n" + BoardModeText.FileTrackRule, "/h/g/group.md", "Ada", line);

        var file = pushed.IndexOf(StoreRules.FileNotForTasksLine("/h/g/group.md"), StringComparison.Ordinal);
        var flow = pushed.IndexOf(BoardModeText.TaskBoardBody, StringComparison.Ordinal);
        Assert.True(file > 0 && flow > file && pushed.IndexOf(line, StringComparison.Ordinal) > flow);
        Assert.Equal(StoreRules.FileNotForTasksLine("/h/g/group.md") + "\n\n" + BoardModeText.TaskBoardBody + "\n\n" + line, pushed[file..]);
        Assert.DoesNotContain("Board below", pushed, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_no_task_board_When_the_rules_are_pushed_Then_the_column_workflow_is_not_in_them()
    {
        var pushed = StoreRules.For("Be kind.", "/h/g/group.md", "Ada", null);

        Assert.DoesNotContain("task board", pushed.Replace(StoreRules.BoardLine("/h/g/group.md", "Ada"), ""), StringComparison.Ordinal);
    }

    // ---- new groups ----

    [Fact]
    public void Given_no_board_When_a_new_group_file_is_made_Then_it_is_as_before_with_member_sections_and_a_hand_offs_log()
    {
        var text = GroupTemplates.NewFile("Crew", null, null, GroupTemplates.DefaultRules, new GroupOptions(null, false, null, []));

        Assert.Contains(BoardModeText.FileTrackRule, text, StringComparison.Ordinal);
        Assert.Equal(BoardModeText.FileBoardBody, BoardBodyOf(text));
        Assert.Contains("## Hand-offs", text, StringComparison.Ordinal);
        Assert.Equal(text, GroupTemplates.NewFile("Crew", null, null, GroupTemplates.DefaultRules, new GroupOptions(null, false, null, []), BoardConfig.None));
    }

    [Fact]
    public void Given_a_board_When_a_new_group_file_is_made_Then_it_starts_with_the_task_board_texts_and_no_hand_offs_log()
    {
        // When
        var text = GroupTemplates.NewFile("Crew", null, null, GroupTemplates.DefaultRules, new GroupOptions(null, false, null, []), Board);

        // Then
        Assert.Contains(BoardModeText.TaskTrackRule, text, StringComparison.Ordinal);
        Assert.DoesNotContain(BoardModeText.FileTrackRule, text, StringComparison.Ordinal);
        Assert.Equal(BoardModeText.TaskBoardBody, BoardBodyOf(text));
        Assert.DoesNotContain("Hand-offs", text, StringComparison.Ordinal);
        Assert.DoesNotContain("### ", text, StringComparison.Ordinal);
        Assert.True(Parse(text).Board.Same(Board));
    }

    [Fact]
    public void Given_a_group_with_a_task_board_When_a_member_is_added_Then_no_member_section_is_made_in_the_file()
    {
        var text = GroupTemplates.NewFile("Crew", null, null, GroupTemplates.DefaultRules, new GroupOptions(null, false, null, []), Board);

        var added = GroupFileEditor.AddMember(text, new GroupMember("ada", "studio", [], "studio/ada"));

        Assert.DoesNotContain("### studio/ada", added, StringComparison.Ordinal);
        Assert.Single(Parse(added).Members);
    }

    // ---- rules pushed to a member ----

    [Theory]
    [InlineData("- Keep your Board section below current: update it when you start, finish or get blocked.")]
    [InlineData("- Keep your Board section updated, always. Tell the others.")]
    [InlineData("- Track your work on the task board (see Board below): move your cards when you start, finish or get blocked.")]
    [InlineData("- Track your work on the task board, not in the group file: comment on the task when you start, finish or get blocked.")]
    public void Given_a_task_board_When_rules_with_any_track_bullet_are_pushed_Then_that_whole_line_becomes_the_task_board_bullet(string bullet)
    {
        // Given
        var rules = "- Ask first.\n" + bullet + "\n- Shared work lands in the repo.";

        // When
        var pushed = StoreRules.For(rules, "/h/g/group.md", "Ada", BoardRules.Line(Board, "ada-board"));

        // Then
        Assert.StartsWith("- Ask first.\n" + BoardModeText.TaskTrackRule + "\n- Shared work lands in the repo.\n\n", pushed, StringComparison.Ordinal);
        Assert.DoesNotContain(bullet, pushed.Replace(BoardModeText.TaskTrackRule, "", StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("- Track your work on the task board, not in the group file: move your card when you start, finish or get blocked, and post results as comments on it.")]
    [InlineData("- Track your work on the task board (see Board below): move your cards.")]
    [InlineData("- Keep your Board section below current: update it when you start, finish or get blocked.")]
    public void Given_no_task_board_When_rules_with_any_track_bullet_are_pushed_Then_that_line_is_the_file_bullet_and_the_board_line_is_the_file_one(string bullet)
    {
        // When
        var pushed = StoreRules.For("- Ask first.\n" + bullet + "\n- Last.", "/h/g/group.md", "Ada", null);

        // Then
        Assert.StartsWith("- Ask first.\n" + BoardModeText.FileTrackRule + "\n- Last.\n\nYour board is `/h/g/group.md`", pushed, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_rules_that_mention_the_bullet_mid_line_or_not_at_all_When_pushed_Then_only_bullets_starting_that_way_change()
    {
        var rules = "Keep your Board section below current is a rule.\n  - Track your work on the task board indented.\n- Other rule.";

        var pushed = StoreRules.For(rules, "/p", "Ada", BoardRules.Line(Board, "ada-board"));

        Assert.StartsWith(rules + "\n\n", pushed, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_windows_line_endings_When_the_bullet_is_swapped_Then_the_other_lines_are_kept_exactly()
    {
        Assert.Equal("a\r\n" + BoardModeText.TaskTrackRule + "\r\nb", BoardModeText.SwapTrackRule("a\r\n" + BoardModeText.FileTrackRule + "\r\nb", taskBoard: true));
    }

    // ---- switching a group's mode rewrites its file ----

    [Fact]
    public void Given_a_file_mode_group_When_a_board_is_set_Then_the_bullet_and_the_board_text_change_and_the_notes_move_to_old_notes()
    {
        // Given
        var text = FileModeGroup();

        // When
        var result = GroupFileEditor.SetBoardMode(text, Board);

        // Then
        Assert.Contains(BoardModeText.TaskTrackRule, result, StringComparison.Ordinal);
        Assert.DoesNotContain(BoardModeText.FileTrackRule, result, StringComparison.Ordinal);
        Assert.Equal(BoardModeText.BoardBody(taskBoard: true, oldNotes: true), BoardBodyOf(result));
        Assert.Single(result.Split('\n'), l => l == BoardModeText.OldNotesHeading);
        Assert.Contains(BoardModeText.OldNotesHeading + "\n\n### studio/ada\n- Now: porting the parser\n", result, StringComparison.Ordinal);
        Assert.Contains("### Hand-offs\n<!-- Newest first.", result, StringComparison.Ordinal);
        Assert.Contains("2026-12-01, Ada → Bo, run the suite, done", result, StringComparison.Ordinal);
        Assert.DoesNotContain("### tower/bo", result, StringComparison.Ordinal);
        Assert.DoesNotContain("\n## Hand-offs", result, StringComparison.Ordinal);
        var group = Parse(result);
        Assert.True(group.Board.Same(Board));
        Assert.Equal(2, group.Members.Count);
        Assert.True(group.Options.Handoff);
    }

    [Fact]
    public void Given_member_sections_and_a_log_that_are_empty_When_a_board_is_set_Then_they_are_removed_and_no_old_notes_are_made()
    {
        var text = FileModeGroup().Replace("- Now: porting the parser\n", "", StringComparison.Ordinal)
            .Replace("\n2026-12-01, Ada → Bo, run the suite, done", "", StringComparison.Ordinal)
            .Replace("### tower/bo\n", "### tower/bo\n<!-- nothing yet\nsecond comment line -->\n\n", StringComparison.Ordinal);

        var result = GroupFileEditor.SetBoardMode(text, Board);

        Assert.DoesNotContain("###", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Hand-offs", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Old notes", result, StringComparison.Ordinal);
        Assert.Equal(BoardModeText.TaskBoardBody, BoardBodyOf(result));
        Assert.Equal(2, Parse(result).Members.Count);
    }

    [Fact]
    public void Given_an_empty_log_but_a_note_When_a_board_is_set_Then_only_the_note_is_kept()
    {
        var text = FileModeGroup().Replace("\n2026-12-01, Ada → Bo, run the suite, done", "", StringComparison.Ordinal);

        var result = GroupFileEditor.SetBoardMode(text, Board);

        Assert.Contains("### studio/ada\n- Now: porting the parser", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Hand-offs", result, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_a_task_board_group_When_its_board_is_removed_Then_the_file_bullet_text_sections_and_log_come_back_and_the_old_notes_stay()
    {
        // Given
        var onBoard = GroupFileEditor.SetBoardMode(FileModeGroup(), Board);

        // When
        var back = GroupFileEditor.SetBoardMode(onBoard, BoardConfig.None);

        // Then
        Assert.Contains(BoardModeText.FileTrackRule, back, StringComparison.Ordinal);
        Assert.DoesNotContain(BoardModeText.TaskTrackRule, back, StringComparison.Ordinal);
        Assert.Equal(BoardModeText.FileBoardBody, BoardBodyOf(back));
        var lines = back.Split('\n');
        var board = Array.IndexOf(lines, "## Board");
        var old = Array.IndexOf(lines, BoardModeText.OldNotesHeading);
        Assert.Equal(["### studio/ada", "### tower/bo"], lines.Where((l, i) => i > board && i < old && l.StartsWith("### ", StringComparison.Ordinal)).ToArray());
        Assert.Equal(1, lines.Count(l => l == "## Hand-offs"));
        Assert.True(Array.IndexOf(lines, "## Hand-offs") > old);
        Assert.Contains("### studio/ada\n- Now: porting the parser", back, StringComparison.Ordinal);
        Assert.False(Parse(back).Board.IsSet);
    }

    [Fact]
    public void Given_notes_moved_once_When_the_group_goes_to_a_board_again_Then_there_is_still_one_old_notes_heading_holding_both()
    {
        var back = GroupFileEditor.SetBoardMode(GroupFileEditor.SetBoardMode(FileModeGroup(), Board), BoardConfig.None)
            .Replace("### tower/bo\n", "### tower/bo\n- Now: second round\n", StringComparison.Ordinal);

        var again = GroupFileEditor.SetBoardMode(back, Board);

        Assert.Single(again.Split('\n'), l => l == BoardModeText.OldNotesHeading);
        Assert.Contains("- Now: porting the parser", again, StringComparison.Ordinal);
        Assert.Contains("### tower/bo\n- Now: second round", again, StringComparison.Ordinal);
        Assert.DoesNotContain("\n## Hand-offs", again, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_a_task_board_group_without_notes_When_its_board_is_removed_Then_the_file_text_and_an_empty_log_come_back()
    {
        var fresh = GroupTemplates.NewFile("Crew", null, null, GroupTemplates.DefaultRules, new GroupOptions(null, false, null, []), Board);

        var back = GroupFileEditor.SetBoardMode(fresh, BoardConfig.None);

        Assert.Contains(BoardModeText.FileTrackRule, back, StringComparison.Ordinal);
        Assert.Equal(BoardModeText.FileBoardBody, BoardBodyOf(back));
        Assert.DoesNotContain("Old notes", back, StringComparison.Ordinal);
        Assert.Contains("\n## Hand-offs\n<!-- Newest first. One line each: date, from → to, what, status. -->\n", back, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_members_in_a_task_board_group_When_the_board_is_removed_Then_each_gets_an_empty_section_again()
    {
        var onBoard = GroupFileEditor.SetBoardMode(FileModeGroup(), Board);
        onBoard = GroupFileEditor.SetBoardMode(GroupFileEditor.SetBoardMode(onBoard, BoardConfig.None), Board);

        var back = GroupFileEditor.SetBoardMode(onBoard, BoardConfig.None);

        Assert.Contains("## Board\n" + BoardModeText.FileBoardBody + "\n\n### studio/ada\n\n### tower/bo\n\n" + BoardModeText.OldNotesHeading, back, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_a_task_board_group_When_only_the_board_details_change_Then_the_rules_and_board_text_are_left_as_they_are()
    {
        // Given the person edited the board text by hand
        var onBoard = GroupFileEditor.SetBoardMode(FileModeGroup(), Board).Replace("Work is tracked", "Our work is tracked", StringComparison.Ordinal);
        var edited = onBoard.Replace(BoardModeText.TaskTrackRule, BoardModeText.TaskTrackRule + " Be quick.", StringComparison.Ordinal);

        // When
        var result = GroupFileEditor.SetBoardMode(edited, Board with { EveryMinutes = 5 });

        // Then
        Assert.Contains("Be quick.", result, StringComparison.Ordinal);
        Assert.Equal(5, Parse(result).Board.EveryMinutes);
        Assert.Equal(edited.Replace("every: 2", "every: 5", StringComparison.Ordinal), result);
    }

    [Fact]
    public void Given_a_hand_written_track_bullet_When_a_board_is_set_Then_the_whole_line_is_replaced()
    {
        var text = FileModeGroup().Replace(BoardModeText.FileTrackRule, "- Keep your Board section short and true, and ping me.", StringComparison.Ordinal);

        var result = GroupFileEditor.SetBoardMode(text, Board);

        Assert.Contains("\n" + BoardModeText.TaskTrackRule + "\n", result, StringComparison.Ordinal);
        Assert.DoesNotContain("ping me", result, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_a_file_without_a_board_section_When_a_board_is_set_Then_only_the_bullet_changes_and_no_section_is_added()
    {
        var text = "---\ngroup: Crew\nmembers:\n  - name: Ada\n    profile: ada\n    machine: studio\n    tags: []\n    reach: studio/ada\n---\n\n# Rules\n\n" + BoardModeText.FileTrackRule + "\n";

        var result = GroupFileEditor.SetBoardMode(text, Board);

        Assert.Contains(BoardModeText.TaskTrackRule, result, StringComparison.Ordinal);
        Assert.DoesNotContain("## Board", result, StringComparison.Ordinal);
        Assert.True(Parse(result).Board.Same(Board));
    }

    [Fact]
    public void Given_a_file_with_no_track_bullet_When_a_board_is_set_Then_none_is_added()
    {
        var text = FileModeGroup().Replace(BoardModeText.FileTrackRule + "\n", "", StringComparison.Ordinal);

        var result = GroupFileEditor.SetBoardMode(text, Board);

        Assert.DoesNotContain("Track your work", result, StringComparison.Ordinal);
        Assert.Equal(BoardModeText.BoardBody(taskBoard: true, oldNotes: true), BoardBodyOf(result));
    }

    [Fact]
    public void Given_a_windows_file_When_a_board_is_set_Then_every_line_keeps_its_windows_ending()
    {
        var text = FileModeGroup().Replace("\n", "\r\n", StringComparison.Ordinal);

        var result = GroupFileEditor.SetBoardMode(text, Board);

        Assert.DoesNotContain("\r\r", result, StringComparison.Ordinal);
        Assert.Equal(result.Count(c => c == '\n'), result.Count(c => c == '\r'));
        Assert.Contains(BoardModeText.TaskTrackRule, result, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_the_new_mode_already_in_the_file_When_the_board_is_set_again_Then_nothing_changes()
    {
        var once = GroupFileEditor.SetBoardMode(FileModeGroup(), Board);

        Assert.Same(once, GroupFileEditor.SetBoardMode(once, Board));
    }

    [Fact]
    public void Given_a_board_text_that_cannot_be_replaced_without_eating_notes_When_a_board_is_set_Then_the_edit_is_refused()
    {
        // Given an unclosed code fence in the board text hides the member notes from a fence-aware reader
        var text = FileModeGroup().Replace("## Board\n", "## Board\n```\nunclosed\n", StringComparison.Ordinal);

        // Then
        var error = Assert.Throws<GroupEditException>(() => GroupFileEditor.SetBoardMode(text, Board));
        Assert.Contains("couldn't be updated safely", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_a_fenced_board_heading_in_the_rules_When_a_board_is_set_Then_the_real_board_section_is_the_one_rewritten()
    {
        var text = FileModeGroup().Replace("- Ask the member", "```\n## Board\nexample\n```\n- Ask the member", StringComparison.Ordinal);

        var result = GroupFileEditor.SetBoardMode(text, Board);

        Assert.Contains("```\n## Board\nexample\n```", result, StringComparison.Ordinal);
        Assert.Contains(BoardModeText.TaskBoardBody, result, StringComparison.Ordinal);
    }

    // ---- what the confirm lists ----

    [Fact]
    public void Given_a_file_mode_group_When_a_board_is_about_to_be_set_Then_the_confirm_lists_every_rewrite()
    {
        var changes = GroupFileEditor.BoardModeChanges(FileModeGroup(), Board);

        Assert.Equal(new[]
        {
            "Rules: track-your-work line → task board",
            "Board section text → column workflow",
            "Empty member sections and Hand-offs log → removed",
            "Notes in member sections and Hand-offs → moved under “Old notes” (read-only)",
        }, changes);
    }

    [Fact]
    public void Given_a_task_board_group_When_the_board_is_about_to_be_removed_Then_the_confirm_lists_the_way_back()
    {
        var onBoard = GroupFileEditor.SetBoardMode(FileModeGroup(), Board);

        var changes = GroupFileEditor.BoardModeChanges(onBoard, BoardConfig.None);

        Assert.Equal(new[]
        {
            "Rules: track-your-work line → group file",
            "Board section text → per-member sections",
            "Member sections and Hand-offs log → recreated (empty)",
        }, changes);
    }

    [Fact]
    public void Given_a_task_board_group_left_with_file_mode_parts_When_its_board_is_saved_again_Then_the_confirm_lists_the_cleanup()
    {
        // Given: already on a board, but with a hand-reworded bullet, its own Board text and the empty sections and log of the file mode
        var leftover = SetBoardOnly(FileModeGroup().Replace("- Now: porting the parser\n", "", StringComparison.Ordinal)
            .Replace("\n2026-12-01, Ada → Bo, run the suite, done", "", StringComparison.Ordinal)
            .Replace(BoardModeText.FileTrackRule, "- Track your work on the task board (see Board below): move your cards.", StringComparison.Ordinal));

        // When
        var changes = GroupFileEditor.BoardModeChanges(leftover, Board with { EveryMinutes = 5 });

        // Then
        Assert.Equal(new[]
        {
            "Rules: track-your-work line → task board",
            "Board section text → column workflow",
            "Empty member sections and Hand-offs log → removed",
        }, changes);
    }

    [Fact]
    public void Given_a_task_board_group_left_with_file_mode_parts_When_its_board_is_saved_again_Then_the_file_is_cleaned_up()
    {
        // Given
        var leftover = SetBoardOnly(FileModeGroup().Replace("- Now: porting the parser\n", "", StringComparison.Ordinal)
            .Replace("\n2026-12-01, Ada → Bo, run the suite, done", "", StringComparison.Ordinal));

        // When
        var result = GroupFileEditor.SetBoardMode(leftover, Board with { EveryMinutes = 5 });

        // Then
        Assert.DoesNotContain("###", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Hand-offs", result, StringComparison.Ordinal);
        Assert.Contains(BoardModeText.TaskTrackRule, result, StringComparison.Ordinal);
        Assert.Equal(BoardModeText.TaskBoardBody, BoardBodyOf(result));
        Assert.Equal(5, Parse(result).Board.EveryMinutes);
    }

    // A file put on a board by the old Mercury: the board block set, nothing else rewritten.
    private static string SetBoardOnly(string text) => GroupFileEditor.SetBoard(text, Board);

    [Fact]
    public void Given_a_board_group_with_its_own_board_text_When_rules_are_pushed_Then_that_text_travels_instead_of_the_shipped_workflow()
    {
        // Given
        var own = "Columns:\n1. **Backlog**: never pull.\n\nPost results as comments on the card.";

        // When
        var pushed = StoreRules.For("Be kind.", "/h/g/group.md", "Ada", BoardRules.Line(Board, "ada-board"), own);

        // Then
        Assert.Contains(own, pushed, StringComparison.Ordinal);
        Assert.DoesNotContain(BoardModeText.TaskBoardBody, pushed, StringComparison.Ordinal);
        Assert.True(pushed.IndexOf(own, StringComparison.Ordinal) < pushed.IndexOf("- Board:", StringComparison.Ordinal));
    }

    [Fact]
    public void Given_a_board_group_with_a_blank_board_section_When_rules_are_pushed_Then_the_shipped_workflow_travels()
    {
        // When
        var pushed = StoreRules.For("Be kind.", "/h/g/group.md", "Ada", BoardRules.Line(Board, "ada-board"), "  \n");

        // Then
        Assert.Contains(BoardModeText.TaskBoardBody.Replace("\r\n", "\n"), pushed, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_a_group_body_When_its_board_text_is_read_Then_it_is_the_board_section_up_to_the_next_heading()
    {
        // Given
        var body = "Rules here.\n\n## Board\n\nColumns: A, B.\n\n```\n## not a heading\n```\n\n### studio/ada\nnotes\n";

        // When
        var text = GroupFileEditor.BoardText(body);

        // Then
        Assert.Equal("Columns: A, B.\n\n```\n## not a heading\n```", text);
        Assert.Equal("", GroupFileEditor.BoardText("Rules only.\n"));
    }

    [Fact]
    public void Given_a_board_section_with_the_old_notes_pointer_When_its_board_text_is_read_Then_the_pointer_is_left_out()
    {
        // Given
        var body = "## Board\n" + BoardModeText.TaskBoardBody + "\n\n" + BoardModeText.OldNotesNote + "\n\n" + BoardModeText.OldNotesHeading + "\n### studio/ada\nx\n";

        // When
        var text = GroupFileEditor.BoardText(body);

        // Then
        Assert.Equal(BoardModeText.TaskBoardBody.Replace("\r\n", "\n").Trim(), text);
    }

    [Fact]
    public void Given_a_board_group_with_only_leftover_member_sections_When_its_board_is_saved_again_Then_they_are_removed()
    {
        // Given
        var leftover = SetBoardOnly(FileModeGroup().Replace("- Now: porting the parser\n", "", StringComparison.Ordinal))
            .Replace("## Hand-offs", "## Later", StringComparison.Ordinal);

        // When
        var result = GroupFileEditor.SetBoardMode(leftover, Board);

        // Then
        Assert.DoesNotContain("### studio/ada", result, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_a_board_group_without_a_board_section_When_its_board_is_saved_again_Then_its_hand_edited_bullet_is_kept()
    {
        // Given
        var noSection = GroupFileEditor.SetBoard(NoSection + BoardModeText.TaskTrackRule + " Be quick.\n", Board);

        // When
        var result = GroupFileEditor.SetBoardMode(noSection, Board with { EveryMinutes = 5 });

        // Then
        Assert.Contains("Be quick.", result, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_a_converted_group_whose_old_notes_hold_member_sections_When_its_board_is_saved_again_Then_nothing_is_rewritten()
    {
        // Given: notes moved under Old notes keep their ### headings
        var converted = GroupFileEditor.SetBoardMode(FileModeGroup(), Board);

        // When
        var changes = GroupFileEditor.BoardModeChanges(converted, Board with { EveryMinutes = 5 });

        // Then
        Assert.Contains("### studio/ada", converted, StringComparison.Ordinal);
        Assert.Empty(changes);
    }

    [Fact]
    public void Given_a_board_group_with_only_a_leftover_hand_offs_log_When_its_board_is_saved_again_Then_the_log_is_cleaned_up()
    {
        // Given
        var leftover = SetBoardOnly(FileModeGroup().Replace("- Now: porting the parser\n", "", StringComparison.Ordinal)
            .Replace("\n2026-12-01, Ada → Bo, run the suite, done", "", StringComparison.Ordinal)
            .Replace("### studio/ada\n", "", StringComparison.Ordinal).Replace("### tower/bo\n", "", StringComparison.Ordinal));

        // When
        var result = GroupFileEditor.SetBoardMode(leftover, Board);

        // Then
        Assert.DoesNotContain("Hand-offs", result, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_the_same_mode_or_nothing_to_rewrite_When_the_confirm_is_asked_Then_it_lists_only_what_would_change()
    {
        var onBoard = GroupFileEditor.SetBoardMode(FileModeGroup(), Board);
        Assert.Empty(GroupFileEditor.BoardModeChanges(onBoard, Board with { EveryMinutes = 9 }));
        Assert.Empty(GroupFileEditor.BoardModeChanges(FileModeGroup(), BoardConfig.None));

        var noBullet = FileModeGroup().Replace(BoardModeText.FileTrackRule + "\n", "", StringComparison.Ordinal);
        Assert.DoesNotContain("Rules: track-your-work line → task board", GroupFileEditor.BoardModeChanges(noBullet, Board));
        Assert.Contains("Board section text → column workflow", GroupFileEditor.BoardModeChanges(noBullet, Board));

        var noSection = NoSection + BoardModeText.FileTrackRule + "\n";
        Assert.Equal(new[] { "Rules: track-your-work line → task board" }, GroupFileEditor.BoardModeChanges(noSection, Board));

        var emptyOnly = GroupTemplates.NewFile("Crew", null, null, GroupTemplates.DefaultRules, new GroupOptions(null, false, null, []));
        Assert.Equal(new[] { "Rules: track-your-work line → task board", "Board section text → column workflow", "Empty member sections and Hand-offs log → removed" },
            GroupFileEditor.BoardModeChanges(emptyOnly, Board));
    }

    // ---- edges of the rewrite ----

    private const string NoSection = "---\ngroup: Crew\nmembers:\n  - name: Ada\n    profile: ada\n    machine: studio\n    tags: []\n    reach: studio/ada\n---\n\n";

    [Fact]
    public void Given_the_old_notes_note_When_the_task_board_text_is_made_Then_a_blank_line_separates_it_from_the_workflow()
    {
        Assert.Equal(BoardModeText.TaskBoardBody + "\n\n" + BoardModeText.OldNotesNote, BoardModeText.BoardBody(taskBoard: true, oldNotes: true));
    }

    [Fact]
    public void Given_an_indented_bullet_and_a_bullet_in_a_member_note_When_a_board_is_set_Then_only_the_rules_bullet_at_the_line_start_changes()
    {
        var text = FileModeGroup().Replace("- Now: porting the parser", "- Keep your Board section short.\n  - Track your work on the task board indented", StringComparison.Ordinal);

        var result = GroupFileEditor.SetBoardMode(text, Board);

        Assert.Contains("### studio/ada\n- Keep your Board section short.\n  - Track your work on the task board indented", result, StringComparison.Ordinal);
        Assert.Single(result.Split('\n'), l => l == BoardModeText.TaskTrackRule);
    }

    [Fact]
    public void Given_an_indented_bullet_in_the_rules_When_a_board_is_set_Then_it_is_not_taken_for_the_track_rule()
    {
        var text = FileModeGroup().Replace(BoardModeText.FileTrackRule, "  " + BoardModeText.FileTrackRule, StringComparison.Ordinal);

        var changes = GroupFileEditor.BoardModeChanges(text, Board);

        Assert.DoesNotContain("Rules: track-your-work line → task board", changes);
        Assert.Contains("Board section text → column workflow", changes);
    }

    [Fact]
    public void Given_the_rules_already_hold_the_task_bullet_When_a_board_is_about_to_be_set_Then_the_confirm_lists_only_the_board_text()
    {
        var text = FileModeGroup().Replace(BoardModeText.FileTrackRule, BoardModeText.TaskTrackRule, StringComparison.Ordinal);

        Assert.DoesNotContain("Rules: track-your-work line → task board", GroupFileEditor.BoardModeChanges(text, Board));
    }

    [Fact]
    public void Given_a_text_that_is_not_a_group_file_When_the_confirm_is_asked_Then_it_lists_nothing()
    {
        Assert.Empty(GroupFileEditor.BoardModeChanges("just some notes", Board));
    }

    [Fact]
    public void Given_a_last_bullet_without_a_final_line_ending_When_a_board_is_set_Then_none_is_added()
    {
        var result = GroupFileEditor.SetBoardMode(NoSection + BoardModeText.FileTrackRule, Board);

        Assert.EndsWith("\n" + BoardModeText.TaskTrackRule, result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("### studio/ada\nnote\n", true)]
    [InlineData("### studio/ada\n\n", false)]
    [InlineData("## Hand-offs\nsome log line\n", true)]
    [InlineData("## Hand-offs\n<!-- empty -->\n", false)]
    [InlineData("", false)]
    public void Given_notes_or_a_log_below_the_board_text_When_a_board_is_set_Then_the_old_notes_line_is_added_only_for_what_is_kept(string below, bool noted)
    {
        var text = NoSection + "## Board\nOld text.\n\n" + below;

        var result = GroupFileEditor.SetBoardMode(text, Board);

        Assert.Equal(noted, result.Contains(BoardModeText.OldNotesNote, StringComparison.Ordinal));
        Assert.Equal(noted, result.Contains(BoardModeText.OldNotesHeading, StringComparison.Ordinal));
        Assert.Contains(BoardModeText.TaskBoardBody, result, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_the_board_text_is_last_in_the_file_When_a_board_is_removed_Then_only_the_log_follows_it()
    {
        var fresh = GroupTemplates.NewFile("Crew", null, null, GroupTemplates.DefaultRules, new GroupOptions(null, false, null, []), Board);

        var back = GroupFileEditor.SetBoardMode(fresh, BoardConfig.None);

        Assert.EndsWith("\n## Board\n" + BoardModeText.FileBoardBody + "\n\n## Hand-offs\n<!-- Newest first. One line each: date, from → to, what, status. -->\n", back, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_a_board_heading_as_the_last_line_without_a_line_ending_When_a_board_is_set_Then_the_text_starts_on_its_own_line()
    {
        var result = GroupFileEditor.SetBoardMode(NoSection + "## Board", Board);

        Assert.EndsWith("\n## Board\n" + BoardModeText.TaskBoardBody + "\n", result, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_a_top_level_heading_after_the_board_text_When_a_board_is_set_Then_the_text_stops_there_and_the_heading_stays()
    {
        var text = NoSection + "## Board\nOld text.\n\n# Appendix\nKeep me.\n";

        var result = GroupFileEditor.SetBoardMode(text, Board);

        Assert.Contains(BoardModeText.TaskBoardBody + "\n\n# Appendix\nKeep me.\n", result, StringComparison.Ordinal);
        Assert.DoesNotContain("Old text.", result, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_a_board_text_whose_open_fence_would_swallow_the_hand_offs_log_When_a_board_is_set_Then_the_edit_is_refused()
    {
        var text = NoSection + "## Board\n```\nunclosed\n\n## Hand-offs\nlog\n";

        Assert.Throws<GroupEditException>(() => GroupFileEditor.SetBoardMode(text, Board));
    }

    // ---- Mercury never makes member sections in a task-board group ----

    [Fact]
    public void Given_a_task_board_group_When_a_member_machine_has_edited_its_old_section_Then_the_board_merge_does_not_bring_it_back()
    {
        // Given a home in task-board mode and a member's mirror still in file mode with a changed section
        var mirror = FileModeGroup().Replace("- Now: porting the parser", "- Now: something new", StringComparison.Ordinal);
        var home = GroupFileEditor.SetBoardMode(FileModeGroup(), Board);
        var recorded = new Dictionary<string, string> { ["ada@studio"] = "old-hash" };

        // When
        var result = BoardMerge.Merge(home, [new("ada@studio", "studio/ada", mirror)], recorded);

        // Then
        Assert.Equal(home, result.Text);
        Assert.False(result.Changed);
    }

    [Fact]
    public void Given_a_file_mode_group_When_a_member_machine_has_edited_its_section_Then_the_board_merge_still_takes_it()
    {
        var mirror = FileModeGroup().Replace("- Now: porting the parser", "- Now: something new", StringComparison.Ordinal);

        var result = BoardMerge.Merge(FileModeGroup(), [new("ada@studio", "studio/ada", mirror)], new Dictionary<string, string> { ["ada@studio"] = "old-hash" });

        Assert.True(result.Changed);
        Assert.Contains("- Now: something new", result.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_the_log_lies_above_the_old_notes_When_more_notes_move_Then_they_join_the_old_notes_and_the_log_is_handled()
    {
        var text = NoSection + "## Board\nOld text.\n\n### studio/ada\nnew note\n\n## Hand-offs\nlog line\n\n" + BoardModeText.OldNotesHeading + "\n\n### Zed\nolder note\n\n# Appendix\nz\n";

        var result = GroupFileEditor.SetBoardMode(text, Board);

        Assert.Single(result.Split('\n'), l => l == BoardModeText.OldNotesHeading);
        Assert.DoesNotContain("\n## Hand-offs", result, StringComparison.Ordinal);
        Assert.EndsWith(BoardModeText.OldNotesHeading + "\n\n### Zed\nolder note\n\n### studio/ada\nnew note\n\n### Hand-offs\nlog line\n\n# Appendix\nz\n", result, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("```")]
    [InlineData("~~~")]
    public void Given_a_fenced_block_with_a_heading_inside_the_board_text_When_a_board_is_set_Then_the_whole_old_text_goes_and_the_notes_stay(string fence)
    {
        var text = FileModeGroup().Replace("## Board\n", "## Board\n" + fence + "\n### not a heading\n" + fence + "\n", StringComparison.Ordinal);

        var result = GroupFileEditor.SetBoardMode(text, Board);

        Assert.DoesNotContain("not a heading", result, StringComparison.Ordinal);
        Assert.Contains("### studio/ada\n- Now: porting the parser", result, StringComparison.Ordinal);
    }

    // ---- one part of the rewrite alone ----

    private static string OnBoard(string rest) => GroupFileEditor.SetBoard(NoSection + rest, Board);

    [Fact]
    public void Given_only_an_empty_member_section_to_remove_When_a_board_is_set_Then_it_is_removed()
    {
        var text = NoSection + "## Board\n" + BoardModeText.TaskBoardBody + "\n\n### studio/ada\n\n";

        var result = GroupFileEditor.SetBoardMode(text, Board);

        Assert.DoesNotContain("### studio/ada", result, StringComparison.Ordinal);
        Assert.Equal(["Empty member sections and Hand-offs log → removed"], GroupFileEditor.BoardModeChanges(text, Board));
    }

    [Fact]
    public void Given_only_a_note_to_move_When_a_board_is_set_Then_it_is_moved_under_old_notes()
    {
        var text = NoSection + "## Board\n" + BoardModeText.BoardBody(true, true) + "\n\n### studio/ada\nnote\n";

        var result = GroupFileEditor.SetBoardMode(text, Board);

        Assert.Contains(BoardModeText.OldNotesHeading + "\n\n### studio/ada\nnote\n", result, StringComparison.Ordinal);
        Assert.Equal(["Notes in member sections and Hand-offs → moved under “Old notes” (read-only)"], GroupFileEditor.BoardModeChanges(text, Board));
    }

    [Fact]
    public void Given_old_notes_already_in_the_file_and_nothing_to_move_When_a_board_is_set_Then_the_board_text_still_points_at_them()
    {
        var text = NoSection + "## Board\nOld text.\n\n### studio/ada\n\n" + BoardModeText.OldNotesHeading + "\n\n### Zed\nolder\n";

        var result = GroupFileEditor.SetBoardMode(text, Board);

        Assert.Equal(BoardModeText.BoardBody(true, true), BoardBodyOf(result));
        Assert.Single(result.Split('\n'), l => l == BoardModeText.OldNotesHeading);
    }

    [Fact]
    public void Given_an_empty_log_at_the_end_after_old_notes_When_a_board_is_set_Then_no_blank_lines_trail_the_file()
    {
        var text = NoSection + "## Board\nOld text.\n\n" + BoardModeText.OldNotesHeading + "\n\n### Zed\nolder note\n\n## Hand-offs\n<!-- empty -->\n";

        var result = GroupFileEditor.SetBoardMode(text, Board);

        Assert.EndsWith("### Zed\nolder note\n", result, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_the_file_texts_already_right_but_sections_missing_When_the_board_is_removed_Then_only_the_sections_and_log_are_recreated()
    {
        var text = OnBoard("## Board\n" + BoardModeText.FileBoardBody + "\n\n## Hand-offs\n<!-- x -->\n");

        var result = GroupFileEditor.SetBoardMode(text, BoardConfig.None);

        Assert.Contains(BoardModeText.FileBoardBody + "\n\n### studio/ada\n\n## Hand-offs", result, StringComparison.Ordinal);
        Assert.Equal(["Member sections and Hand-offs log → recreated (empty)"], GroupFileEditor.BoardModeChanges(text, BoardConfig.None));
    }

    [Fact]
    public void Given_a_file_that_ends_without_a_line_ending_When_the_board_is_removed_Then_the_new_section_and_log_start_on_their_own_lines()
    {
        var text = OnBoard("## Board\n" + BoardModeText.TaskBoardBody);

        var result = GroupFileEditor.SetBoardMode(text, BoardConfig.None);

        Assert.Contains(BoardModeText.FileBoardBody + "\n\n### studio/ada\n\n## Hand-offs\n", result, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_a_board_heading_with_no_line_ending_as_the_last_line_When_the_board_is_removed_Then_the_text_starts_on_its_own_line()
    {
        var text = OnBoard("## Board");

        var result = GroupFileEditor.SetBoardMode(text, BoardConfig.None);

        Assert.Contains("\n## Board\n" + BoardModeText.FileBoardBody + "\n\n### studio/ada\n", result, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_a_top_level_heading_after_the_board_text_When_the_board_is_removed_Then_the_text_stops_there_and_the_heading_stays()
    {
        var text = OnBoard("## Board\n" + BoardModeText.TaskBoardBody + "\n\n# Appendix\nKeep me.\n");

        var result = GroupFileEditor.SetBoardMode(text, BoardConfig.None);

        Assert.Contains("# Appendix\nKeep me.\n", result, StringComparison.Ordinal);
        Assert.Equal(BoardModeText.FileBoardBody, BoardBodyOf(result));
    }

    [Fact]
    public void Given_the_file_text_already_right_and_unterminated_When_the_board_is_removed_Then_the_log_starts_on_its_own_line_after_a_blank()
    {
        var text = OnBoard("## Board\n" + BoardModeText.FileBoardBody);

        var result = GroupFileEditor.SetBoardMode(text, BoardConfig.None);

        Assert.Contains(BoardModeText.FileBoardBody + "\n\n### studio/ada\n\n## Hand-offs\n", result, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_an_older_file_whose_board_section_is_headed_by_the_old_display_name_When_its_section_is_looked_up_Then_that_heading_is_used_until_a_reach_heading_exists()
    {
        // Given
        var old = NoSection + "## Board\n### Ada\nnote\n";
        var member = Parse(old).Members[0];

        // When
        var name = BoardSections.NameIn(old, member);
        var both = BoardSections.NameIn(old + "\n### studio/ada\nnew\n", member);

        // Then
        Assert.Equal("Ada", name);
        Assert.Equal("### Ada\nnote", BoardSections.Section(old, name));
        Assert.Equal("studio/ada", both);
        Assert.Equal("studio/ada", BoardSections.NameIn(NoSection + "## Board\n", member));
    }
}
