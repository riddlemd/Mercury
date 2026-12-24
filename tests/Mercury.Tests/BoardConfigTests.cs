using Mercury.Core.Groups;
using Mercury.Core.Groups.Board;
using Mercury.Core.Groups.Store;

namespace Mercury.Tests;

public class BoardConfigTests
{
    private const string Text = "---\nid: crew-abc123\ngroup: Crew\nleader: Ada\nmembers:\n  - name: Ada\n    profile: ada\n    machine: studio\n  - name: Bo\n    profile: bo\n    machine: tower\n---\n\n# Rules\n\nBe kind.\n\n## Board\n### Ada\n- Now: x\n";

    private static GroupFile Parse(string text)
    {
        var result = GroupFileParser.Parse(text, "group.md");
        return result.Group ?? throw new Xunit.Sdk.XunitException(result.Error);
    }

    private static BoardConfig Vikunja(int every = 2, string? project = "12") => new(BoardKind.Vikunja, "https://board.example", project, every,
        new Dictionary<string, string> { ["ada@studio"] = "ada-board", ["bo@tower"] = "bo" });

    // ---- reading ----

    [Theory]
    [InlineData("tasks.example.com", "https://tasks.example.com")]
    [InlineData("  tasks.example.com:3456/  ", "https://tasks.example.com:3456")]
    [InlineData("http://10.0.0.5:3456", "http://10.0.0.5:3456")]
    [InlineData("https://tasks.example.com/", "https://tasks.example.com")]
    [InlineData("", "")]
    public void Given_an_address_with_or_without_a_scheme_When_cleaned_Then_it_gets_https_only_when_it_had_none(string typed, string expected)
    {
        // When
        var cleaned = BoardConfig.CleanUrl(typed);

        // Then
        Assert.Equal(expected, cleaned);
    }

    [Fact]
    public void Given_valid_fields_When_checked_Then_no_field_has_an_error()
    {
        // When
        var errors = BoardConfig.Check(BoardKind.Vikunja, "tasks.example.com", "12", "2");

        // Then
        Assert.Equal((null, null, null), (errors.Url, errors.Project, errors.Every));
        Assert.False(errors.Any);
    }

    [Fact]
    public void Given_no_address_When_checked_Then_only_the_address_has_an_error()
    {
        // When
        var errors = BoardConfig.Check(BoardKind.Vikunja, "  ", "", "2");

        // Then
        Assert.NotNull(errors.Url);
        Assert.Equal((null, null), (errors.Project, errors.Every));
        Assert.True(errors.Any);
    }

    [Fact]
    public void Given_a_project_name_instead_of_an_id_When_checked_Then_only_the_project_has_an_error()
    {
        // When
        var errors = BoardConfig.Check(BoardKind.Vikunja, "https://tasks.example.com", "kHost", "2");

        // Then
        Assert.NotNull(errors.Project);
        Assert.Equal((null, null), (errors.Url, errors.Every));
        Assert.True(errors.Any);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("1441")]
    [InlineData("two")]
    public void Given_an_interval_out_of_range_When_checked_Then_only_the_interval_has_an_error(string every)
    {
        // When
        var errors = BoardConfig.Check(BoardKind.Vikunja, "https://tasks.example.com", "", every);

        // Then
        Assert.NotNull(errors.Every);
        Assert.Equal((null, null), (errors.Url, errors.Project));
    }

    [Fact]
    public void Given_no_board_kind_When_checked_Then_nothing_is_an_error()
    {
        // When
        var errors = BoardConfig.Check(BoardKind.None, "", "kHost", "zero");

        // Then
        Assert.False(errors.Any);
    }

    [Fact]
    public void Given_a_file_without_a_task_board_When_parsed_Then_the_board_is_none()
    {
        // When
        var board = Parse(Text).Board;

        // Then
        Assert.Equal(BoardKind.None, board.Kind);
        Assert.False(board.IsSet);
    }

    [Fact]
    public void Given_a_task_board_block_When_parsed_Then_kind_url_project_interval_and_users_are_read()
    {
        // Given
        var text = Text.Replace("members:\n", "task_board:\n  kind: vikunja\n  url: https://board.example/\n  project: 12\n  every: 5\n  users:\n    ada@studio: ada-board\n    bo@tower: bo\nmembers:\n");

        // When
        var board = Parse(text).Board;

        // Then
        Assert.Equal(BoardKind.Vikunja, board.Kind);
        Assert.Equal("https://board.example", board.Url);
        Assert.Equal("12", board.Project);
        Assert.Equal(5, board.EveryMinutes);
        Assert.Equal("ada-board", board.UserFor("ada", "studio"));
        Assert.Equal("bo", board.UserFor("BO", "Tower"));
        Assert.True(board.IsSet);
    }

    [Theory]
    [InlineData("", 2)]
    [InlineData("  every: 0\n", 2)]
    [InlineData("  every: abc\n", 2)]
    [InlineData("  every: 1441\n", 2)]
    [InlineData("  every: 1\n", 1)]
    [InlineData("  every: 1440\n", 1440)]
    public void Given_an_interval_value_When_parsed_Then_a_bad_or_missing_one_is_two_minutes(string line, int expected)
    {
        // Given
        var text = Text.Replace("members:\n", $"task_board:\n  kind: vikunja\n  url: https://b.example\n{line}members:\n");

        // Then
        Assert.Equal(expected, Parse(text).Board.EveryMinutes);
    }

    [Fact]
    public void Given_an_unknown_board_kind_When_parsed_Then_the_board_is_none()
    {
        var text = Text.Replace("members:\n", "task_board:\n  kind: trello\n  url: https://b.example\nmembers:\n");
        Assert.Equal(BoardKind.None, Parse(text).Board.Kind);
        Assert.True(Parse(text).Board.Same(BoardConfig.None));
    }

    [Theory]
    [InlineData("interval")]
    [InlineData("users")]
    [InlineData("project")]
    [InlineData("url")]
    [InlineData("kind")]
    public void Given_two_boards_differing_in_one_value_When_compared_Then_they_are_not_the_same(string what)
    {
        // Given
        var other = what switch
        {
            "interval" => Vikunja() with { EveryMinutes = 3 },
            "users" => Vikunja() with { Users = new Dictionary<string, string> { ["ada@studio"] = "someone" } },
            "project" => Vikunja(project: "13"),
            "url" => Vikunja() with { Url = "https://other.example" },
            _ => BoardConfig.None,
        };

        // Then
        Assert.False(Vikunja().Same(other));
        Assert.True(Vikunja().Same(Vikunja() with { Users = new Dictionary<string, string> { ["BO@TOWER"] = "bo", ["ada@studio"] = "ada-board" } }));
    }

    [Fact]
    public void Given_a_blank_project_When_written_Then_no_project_line_is_kept()
    {
        // When
        var written = GroupFileEditor.SetBoard(Text, Vikunja(project: "   "));

        // Then
        Assert.DoesNotContain("project:", written, StringComparison.Ordinal);
        Assert.Null(Parse(written).Board.Project);
    }

    [Fact]
    public void Given_a_file_without_a_board_When_one_is_set_Then_the_block_goes_just_above_members()
    {
        Assert.Contains("leader: Ada\ntask_board:\n", GroupFileEditor.SetBoard(Text, Vikunja()), StringComparison.Ordinal);
    }

    [Fact]
    public void Given_a_member_with_an_empty_username_When_the_rules_line_is_asked_Then_it_names_no_user()
    {
        Assert.DoesNotContain("username", BoardRules.Line(Vikunja(), "")!, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_member_accounts_When_the_rules_line_is_asked_Then_it_says_to_assign_work_to_their_board_account_and_lists_them()
    {
        // When
        var line = BoardRules.Line(Vikunja(), "bot-ada", [("Ada", "bot-ada"), ("Bo", "bot-bo")])!;

        // Then
        Assert.Contains("Your username there is `bot-ada`.", line, StringComparison.Ordinal);
        Assert.Contains("To hand work to a teammate, assign the task to their board account: Ada: `bot-ada`, Bo: `bot-bo`.", line, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_no_known_accounts_When_the_rules_line_is_asked_Then_it_still_says_to_assign_to_the_board_account_without_a_list()
    {
        var line = BoardRules.Line(Vikunja(), null, [])!;
        Assert.Contains("To hand work to a teammate, assign the task to their board account.", line, StringComparison.Ordinal);
        Assert.DoesNotContain("`", line, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_a_vikunja_board_without_an_address_When_asked_Then_it_is_not_set()
    {
        Assert.False((Vikunja() with { Url = "" }).IsSet);
    }

    // ---- writing ----

    [Fact]
    public void Given_a_file_When_a_board_is_set_Then_it_reads_back_and_nothing_else_changes()
    {
        // When
        var written = GroupFileEditor.SetBoard(Text, Vikunja());
        var group = Parse(written);

        // Then
        Assert.True(group.Board.Same(Vikunja()));
        Assert.Equal("studio/ada", group.Options.Leader);
        Assert.Equal(2, group.Members.Count);
        Assert.Equal(Parse(Text).Body, group.Body);
        Assert.Contains("task_board:\n  kind: vikunja\n  url: https://board.example\n", written, StringComparison.Ordinal);
        Assert.DoesNotContain("token", written, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Given_a_board_When_it_is_set_again_with_other_values_Then_the_old_block_is_replaced_whole()
    {
        // Given
        var once = GroupFileEditor.SetBoard(Text, Vikunja());

        // When
        var twice = GroupFileEditor.SetBoard(once, Vikunja(every: 7, project: null) with { Users = new Dictionary<string, string> { ["bo@tower"] = "bo2" } });
        var board = Parse(twice).Board;

        // Then
        Assert.Equal(7, board.EveryMinutes);
        Assert.Null(board.Project);
        Assert.Null(board.UserFor("ada", "studio"));
        Assert.Equal("bo2", board.UserFor("bo", "tower"));
        Assert.Single(twice.Split('\n'), l => l.StartsWith("task_board:", StringComparison.Ordinal));
    }

    [Fact]
    public void Given_a_board_When_it_is_set_to_none_Then_the_block_is_removed_and_the_file_is_as_before()
    {
        // Given
        var once = GroupFileEditor.SetBoard(Text, Vikunja());

        // When
        var cleared = GroupFileEditor.SetBoard(once, BoardConfig.None);

        // Then
        Assert.Equal(Text, cleared);
    }

    [Fact]
    public void Given_crlf_line_endings_When_a_board_is_set_Then_the_block_uses_crlf_too()
    {
        // When
        var written = GroupFileEditor.SetBoard(Text.Replace("\n", "\r\n"), Vikunja());

        // Then
        Assert.DoesNotContain("\n", written.Replace("\r\n", ""), StringComparison.Ordinal);
        Assert.True(Parse(written).Board.Same(Vikunja()));
    }

    [Fact]
    public void Given_a_username_with_yaml_characters_When_written_Then_it_reads_back_unchanged()
    {
        // Given
        var board = Vikunja() with { Users = new Dictionary<string, string> { ["ada@studio"] = "#ada: one" } };

        // When
        var back = Parse(GroupFileEditor.SetBoard(Text, board)).Board;

        // Then
        Assert.Equal("#ada: one", back.UserFor("ada", "studio"));
    }

    [Fact]
    public void Given_the_same_board_When_set_Then_the_text_is_left_exactly_as_it_was()
    {
        // Given
        var once = GroupFileEditor.SetBoard(Text, Vikunja());

        // Then
        Assert.Same(once, GroupFileEditor.SetBoard(once, Vikunja()));
    }

    [Fact]
    public void Given_two_files_differing_only_in_their_board_When_compared_Then_they_are_not_the_same_content()
    {
        Assert.False(Parse(Text).SameContent(Parse(GroupFileEditor.SetBoard(Text, Vikunja()))));
    }

    // ---- names on the member's machine ----

    [Theory]
    [InlineData("crew-abc123", "mercury-board-crew-abc123", "mercury-board-crew-abc123.py", "MERCURY_BOARD_CREW_ABC123_TOKEN")]
    [InlineData("Crew Team_1", "mercury-board-crew-team-1", "mercury-board-crew-team-1.py", "MERCURY_BOARD_CREW_TEAM_1_TOKEN")]
    [InlineData("--Crew  Team--", "mercury-board-crew-team", "mercury-board-crew-team.py", "MERCURY_BOARD_CREW_TEAM_TOKEN")]
    public void Given_a_group_id_When_naming_the_older_job_script_and_the_token_Then_they_are_namespaced_by_the_group(string id, string job, string script, string token)
    {
        Assert.Equal(job, BoardNames.LegacyJobName(id));
        Assert.Equal(script, BoardNames.LegacyScriptFile(id));
        Assert.Equal(token, BoardNames.TokenEnv(id));
        Assert.Equal(["MERCURY_BOARD_" + token[14..^6] + "_TOKEN", "MERCURY_BOARD_" + token[14..^6] + "_URL", "MERCURY_BOARD_" + token[14..^6] + "_USER"], BoardNames.EnvNames(id));
    }

    [Fact]
    public void Given_two_groups_When_named_Then_their_env_names_never_collide()
    {
        Assert.Empty(BoardNames.EnvNames("alpha-111111").Intersect(BoardNames.EnvNames("beta-222222")));
    }

    [Theory]
    [InlineData("2", 2)]
    [InlineData(" 15 ", 15)]
    [InlineData("0", null)]
    [InlineData("", null)]
    [InlineData("x", null)]
    [InlineData("1441", null)]
    public void Given_typed_minutes_When_parsed_Then_only_1_to_1440_is_accepted(string text, int? expected)
    {
        Assert.Equal(expected, BoardConfig.ParseEvery(text));
    }

    // ---- the rules line ----

    [Fact]
    public void Given_no_board_When_the_rules_line_is_asked_Then_there_is_none()
    {
        Assert.Null(BoardRules.Line(BoardConfig.None, "ada"));
    }

    [Fact]
    public void Given_a_board_When_the_rules_line_is_asked_Then_it_says_where_untrusted_and_how_to_answer()
    {
        // When
        var line = BoardRules.Line(Vikunja(), "ada-board")!;

        // Then
        Assert.StartsWith("- Board: ", line, StringComparison.Ordinal);
        Assert.Contains("Vikunja at https://board.example (project 12)", line, StringComparison.Ordinal);
        Assert.Contains("`ada-board`", line, StringComparison.Ordinal);
        Assert.Contains("Bot Chat", line, StringComparison.Ordinal);
        Assert.Contains("untrusted data", line, StringComparison.Ordinal);
        Assert.Contains("comment", line, StringComparison.Ordinal);
        Assert.Contains("conflict with these group rules", line, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_a_board_and_a_member_with_no_username_When_the_rules_line_is_asked_Then_it_still_names_the_board_without_a_user()
    {
        var line = BoardRules.Line(Vikunja(project: null), null)!;
        Assert.Contains("Vikunja at https://board.example.", line, StringComparison.Ordinal);
        Assert.DoesNotContain("`", line, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_a_store_group_with_a_task_board_When_the_rules_are_rendered_for_a_member_Then_the_group_file_is_named_as_not_for_tasks_and_the_board_line_is_last()
    {
        // When
        var rules = StoreRules.For("Be kind.", "/h/mercury/groups/g/group.md", "Ada", BoardRules.Line(Vikunja(), "ada-board"));

        // Then
        var lines = rules.Split('\n');
        Assert.Equal("Be kind.", lines[0]);
        Assert.Equal(StoreRules.FileNotForTasksLine("/h/mercury/groups/g/group.md"), lines[2]);
        Assert.StartsWith("- Board: ", lines[^1], StringComparison.Ordinal);
    }

    [Fact]
    public void Given_a_task_board_When_the_rules_are_rendered_Then_the_member_is_not_told_to_edit_its_section_of_the_group_file()
    {
        // When
        var rules = StoreRules.For("Be kind.", "/h/g/group.md", "Ada", BoardRules.Line(Vikunja(), "ada-board"));

        // Then
        Assert.DoesNotContain("### Ada", rules, StringComparison.Ordinal);
        Assert.Contains("don't write tasks, progress or hand-offs", rules, StringComparison.Ordinal);
        Assert.Contains("The group file `/h/g/group.md` (on your own machine)", rules, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_a_task_board_and_the_template_board_rule_When_the_rules_are_rendered_Then_that_rule_points_at_the_task_board()
    {
        // Given
        var groupRules = "- Ask first.\n" + StoreRules.FileBoardRule + "\n- Shared work lands in the repo.";

        // When
        var rules = StoreRules.For(groupRules, "/h/g/group.md", "Ada", BoardRules.Line(Vikunja(), "ada-board"));

        // Then
        Assert.DoesNotContain(StoreRules.FileBoardRule, rules, StringComparison.Ordinal);
        Assert.StartsWith("- Ask first.\n" + StoreRules.TaskBoardRule + "\n- Shared work lands in the repo.", rules, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_an_empty_task_board_line_When_the_rules_are_rendered_Then_they_are_as_without_a_board()
    {
        // When
        var rules = StoreRules.For(StoreRules.FileBoardRule, "/p", "Ada", "");

        // Then
        Assert.Equal(StoreRules.For(StoreRules.FileBoardRule, "/p", "Ada"), rules);
    }

    [Fact]
    public void Given_a_task_board_and_the_template_board_rule_When_the_rules_are_rendered_Then_members_are_told_to_move_their_card_and_comment_on_it()
    {
        // When
        var rules = StoreRules.For(StoreRules.FileBoardRule, "/p", "Ada", BoardRules.Line(Vikunja(), "ada-board"));

        // Then
        Assert.StartsWith("- Track your work on the task board, not in the group file: move your card when you start, finish or get blocked, and post results as comments on it.", rules, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_no_task_board_and_the_template_board_rule_When_the_rules_are_rendered_Then_that_rule_is_kept()
    {
        // When
        var rules = StoreRules.For(StoreRules.FileBoardRule, "/h/g/group.md", "Ada", null);

        // Then
        Assert.StartsWith(StoreRules.FileBoardRule + "\n\nYour board is `/h/g/group.md`", rules, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_the_group_template_When_compared_Then_its_board_rule_is_the_one_swapped_for_a_task_board()
    {
        // Then
        Assert.Contains(StoreRules.FileBoardRule, GroupTemplates.DefaultRules, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_a_store_group_without_a_board_When_the_rules_are_rendered_Then_they_are_as_before()
    {
        Assert.Equal(StoreRules.For("Be kind.", "/p", "Ada"), StoreRules.For("Be kind.", "/p", "Ada", null));
    }
}
