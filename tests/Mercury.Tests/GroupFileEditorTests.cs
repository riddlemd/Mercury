using Mercury.Core.Groups;

namespace Mercury.Tests;

public class GroupFileEditorTests
{
    private const string Studio = """
        ---
        group: Studio
        goal: Ship it.
        members:
          - name: Scribe (mac)
            profile: scribe-mac
            machine: Laptop
            platforms: [macOS]
            reach: laptop/scribe-mac
          - name: Scribe Bot
            profile: scribe-bot
            machine: Tower
            platforms: [Windows, linux-x64]
            reach: tower/scribe-bot
        owner: someone
        ---

        # Studio rules

        ## Board
        ### Scribe (mac)
        - Now: drafting

        ### Scribe Bot
        - Now: —

        ## Hand-offs
        <!-- Newest first. -->
        """;

    private static GroupMember Desk(string name = "Desk bot", string machine = "Desk", string profile = "studio-desk", params string[] platforms) =>
        new(name, profile, machine, platforms.Length == 0 ? ["macOS"] : platforms, $"{machine.ToLowerInvariant()}/{profile}");

    private static string Fields(GroupMember m) => $"{m.Name}|{m.Profile}|{m.Machine}|{string.Join(',', m.Platforms)}|{m.Reach}";

    private static GroupFile Read(string text)
    {
        var result = GroupFileParser.Parse(text, "studio.md");
        return result.Group ?? throw new Xunit.Sdk.XunitException("did not parse: " + result.Error);
    }

    private const string DeskEntry = "  - name: Desk bot\n    profile: studio-desk\n    machine: Desk\n    platforms: [macOS]\n    reach: desk/studio-desk\n";

    [Fact]
    public void Given_a_group_file_When_a_member_is_added_Then_only_its_entry_and_its_board_heading_are_new()
    {
        // When
        var result = GroupFileEditor.AddMember(Studio, Desk());

        // Then
        var expected = Studio
            .Replace("owner: someone\n", DeskEntry + "owner: someone\n")
            .Replace("- Now: —\n\n## Hand-offs", "- Now: —\n\n### Desk bot\n\n## Hand-offs");
        Assert.Equal(expected, result);
    }

    [Fact]
    public void Given_a_group_file_When_a_member_is_added_Then_the_parser_reads_it_back_as_the_last_member()
    {
        // When
        var group = Read(GroupFileEditor.AddMember(Studio, Desk(platforms: ["macOS", "linux-arm64 (Docker)"])));

        // Then
        Assert.Equal(3, group.Members.Count);
        Assert.Equal(Fields(new GroupMember("Desk bot", "studio-desk", "Desk", ["macOS", "linux-arm64 (Docker)"], "desk/studio-desk")), Fields(group.Members[2]));
        Assert.Equal("Ship it.", group.Goal);
    }

    [Fact]
    public void Given_a_file_with_four_space_indents_When_a_member_is_added_Then_the_entry_uses_the_same_indents()
    {
        // Given
        var text = "---\ngroup: G\nmembers:\n    -   name: A\n        profile: a\n        machine: M\n---\nbody\n";

        // When
        var result = GroupFileEditor.AddMember(text, Desk());

        // Then
        Assert.Contains("\n    -   name: Desk bot\n        profile: studio-desk\n        machine: Desk\n", result);
        Assert.Equal(2, Read(result).Members.Count);
    }

    [Fact]
    public void Given_a_list_written_at_the_keys_own_indent_When_a_member_is_added_Then_the_entry_joins_the_list()
    {
        // Given
        var text = "---\ngroup: G\nmembers:\n- name: A\n  profile: a\n  machine: M\nrepo: x/y\n---\nbody\n";

        // When
        var result = GroupFileEditor.AddMember(text, Desk());

        // Then
        Assert.Contains("  machine: M\n- name: Desk bot\n  profile: studio-desk\n", result);
        Assert.Equal("x/y", Read(result).Repo);
        Assert.Equal(2, Read(result).Members.Count);
    }

    [Fact]
    public void Given_crlf_line_endings_When_a_member_is_added_Then_every_new_line_is_crlf_and_the_rest_is_untouched()
    {
        // Given
        var crlf = Studio.Replace("\n", "\r\n");

        // When
        var result = GroupFileEditor.AddMember(crlf, Desk());

        // Then
        Assert.Equal(GroupFileEditor.AddMember(Studio, Desk()).Replace("\n", "\r\n"), result);
    }

    [Fact]
    public void Given_a_byte_order_mark_When_a_member_is_added_Then_the_mark_stays_first()
    {
        // When
        var result = GroupFileEditor.AddMember("\uFEFF" + Studio, Desk());

        // Then
        Assert.StartsWith("\uFEFF---\n", result);
        Assert.Equal(3, Read(result).Members.Count);
    }

    [Fact]
    public void Given_a_comment_after_the_last_member_When_a_member_is_added_Then_the_entry_goes_before_the_comment()
    {
        // Given
        var text = "---\ngroup: G\nmembers:\n  - name: A\n    profile: a\n    machine: M\n  # more members below\n---\nbody\n";

        // When
        var result = GroupFileEditor.AddMember(text, Desk());

        // Then
        Assert.Contains("    machine: M\n  - name: Desk bot", result);
        Assert.EndsWith("    reach: desk/studio-desk\n  # more members below\n---\nbody\n", result);
    }

    [Fact]
    public void Given_no_board_When_a_member_is_added_Then_the_body_is_untouched()
    {
        // Given
        var text = "---\ngroup: G\nmembers:\n  - name: A\n    profile: a\n    machine: M\n---\n# Rules\n\nBe kind.\n";

        // When
        var result = GroupFileEditor.AddMember(text, Desk());

        // Then
        Assert.EndsWith("---\n# Rules\n\nBe kind.\n", result);
        Assert.DoesNotContain("### Desk bot", result);
    }

    [Fact]
    public void Given_the_member_already_has_a_board_heading_When_added_Then_no_second_heading_is_made()
    {
        // Given
        var text = Studio.Replace("### Scribe Bot", "### desk BOT\n- Now: —\n\n### Scribe Bot");

        // When
        var result = GroupFileEditor.AddMember(text, Desk());

        // Then
        Assert.Single(result.Split('\n'), l => l.Equals("### Desk bot", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Given_a_board_at_the_end_of_a_file_with_no_final_newline_When_a_member_is_added_Then_it_still_has_no_final_newline()
    {
        // Given
        var text = "---\ngroup: G\nmembers:\n  - name: A\n    profile: a\n    machine: M\n---\n## Board\n### A\n- Now: x";

        // When
        var result = GroupFileEditor.AddMember(text, Desk());

        // Then
        Assert.EndsWith("### A\n- Now: x\n\n### Desk bot", result);
    }

    [Fact]
    public void Given_a_board_heading_inside_a_code_fence_When_a_member_is_added_Then_the_real_board_gets_the_heading()
    {
        // Given
        var text = "---\ngroup: G\nmembers:\n  - name: A\n    profile: a\n    machine: M\n---\n```\n## Board\n```\n\n## Board\n### A\n- Now: x\n";

        // When
        var result = GroupFileEditor.AddMember(text, Desk());

        // Then
        Assert.EndsWith("## Board\n### A\n- Now: x\n\n### Desk bot\n", result);
        Assert.StartsWith("---\ngroup: G", result);
        Assert.Contains("```\n## Board\n```\n\n## Board", result);
    }

    [Fact]
    public void Given_a_board_without_its_own_content_When_a_member_is_added_Then_the_heading_follows_the_board_heading()
    {
        // Given
        var text = "---\ngroup: G\nmembers:\n  - name: A\n    profile: a\n    machine: M\n---\n## Board\n\n## Hand-offs\n";

        // When
        var result = GroupFileEditor.AddMember(text, Desk());

        // Then
        Assert.EndsWith("## Board\n\n### Desk bot\n\n## Hand-offs\n", result);
    }

    [Fact]
    public void Given_board_sections_When_a_member_is_added_without_a_board_section_Then_no_heading_is_made()
    {
        // When
        var result = GroupFileEditor.AddMember(Studio, Desk(), addBoardSection: false);

        // Then
        Assert.DoesNotContain("### Desk bot", result);
        Assert.Contains("Desk bot", result);
    }

    [Fact]
    public void Given_a_member_already_in_the_file_When_added_again_Then_it_is_refused()
    {
        // When
        var error = Assert.Throws<GroupEditException>(() => GroupFileEditor.AddMember(Studio, Desk("Scribe again", "LAPTOP", "Scribe-Mac")));

        // Then
        Assert.Contains("already in the group", error.Message);
    }

    [Fact]
    public void Given_the_same_profile_on_another_machine_When_added_Then_it_is_a_new_member()
    {
        // When
        var group = Read(GroupFileEditor.AddMember(Studio, Desk("Scribe on Desk", "Desk", "scribe-mac")));

        // Then
        Assert.Equal(3, group.Members.Count);
    }

    [Fact]
    public void Given_values_YAML_would_misread_When_a_member_is_added_Then_they_are_quoted_and_read_back_whole()
    {
        // Given
        var member = new GroupMember("Ops: night #2 \"crew\"", "ops-night", "Back Office", ["Linux, ARM", "[beta]", "macOS"], "back office/ops-night");

        // When
        var group = Read(GroupFileEditor.AddMember(Studio, member));

        // Then
        Assert.Equal(Fields(member), Fields(group.Members[2]));
    }

    [Theory]
    [InlineData("a: b")]
    [InlineData("ends with:")]
    [InlineData("a #b")]
    [InlineData("say \"hi\"")]
    [InlineData("it's")]
    [InlineData("-dash")]
    [InlineData("#hash")]
    [InlineData("[bracket]")]
    [InlineData("back\\slash: x")]
    [InlineData("two\nlines")]
    public void Given_a_name_YAML_would_misread_When_a_member_is_added_Then_it_reads_back_the_same_words(string name)
    {
        // When
        var group = Read(GroupFileEditor.AddMember(Studio, new GroupMember(name, "studio-desk", "Desk", ["macOS"], "desk/studio-desk")));

        // Then
        Assert.Equal(name.Replace("\n", " "), group.Members[2].Name);
    }

    [Theory]
    [InlineData("a,b")]
    [InlineData("a[b")]
    [InlineData("a]b")]
    [InlineData("x: y")]
    public void Given_a_platform_YAML_would_misread_When_a_member_is_added_Then_the_list_reads_back_whole(string platform)
    {
        // When
        var group = Read(GroupFileEditor.AddMember(Studio, new GroupMember("Desk bot", "studio-desk", "Desk", [platform, "macOS"], "desk/studio-desk")));

        // Then
        Assert.Equal([platform, "macOS"], group.Members[2].Platforms);
    }

    [Theory]
    [InlineData("a: b", "\"a: b\"")]
    [InlineData("ends with:", "\"ends with:\"")]
    [InlineData("say \"hi\"", "\"say \\\"hi\\\"\"")]
    [InlineData("it's", "\"it's\"")]
    [InlineData("back\\slash", "back\\slash")]
    [InlineData("back\\slash: x", "\"back\\\\slash: x\"")]
    [InlineData("plain (Docker)", "plain (Docker)")]
    public void Given_a_name_When_a_member_is_added_Then_it_is_written_quoted_only_where_other_YAML_readers_need_it(string name, string written)
    {
        // When
        var result = GroupFileEditor.AddMember(Studio, new GroupMember(name, "studio-desk", "Desk", ["macOS"], "desk/studio-desk"));

        // Then
        Assert.Contains($"  - name: {written}\n", result);
    }

    [Theory]
    [InlineData("a,b", "\"a,b\"")]
    [InlineData("a[b", "\"a[b\"")]
    [InlineData("a]b", "\"a]b\"")]
    [InlineData("linux (Docker)", "linux (Docker)")]
    public void Given_a_platform_When_a_member_is_added_Then_it_is_quoted_inside_the_list_only_where_needed(string platform, string written)
    {
        // When
        var result = GroupFileEditor.AddMember(Studio, new GroupMember("Desk bot", "studio-desk", "Desk", [platform, "macOS"], "desk/studio-desk"));

        // Then
        Assert.Contains($"    platforms: [{written}, macOS]\n", result);
    }

    [Fact]
    public void Given_members_with_platforms_as_a_block_list_When_one_is_removed_Then_its_nested_lines_go_with_it()
    {
        // Given
        var text = "---\ngroup: G\nmembers:\n  - name: A\n    profile: a\n    machine: M\n    platforms:\n      - macOS\n      - web\n  - name: B\n    profile: b\n    machine: M\n    platforms:\n      - linux\n---\nbody\n";

        // When
        var result = GroupFileEditor.RemoveMember(text, "a", "M");

        // Then
        Assert.Equal("---\ngroup: G\nmembers:\n  - name: B\n    profile: b\n    machine: M\n    platforms:\n      - linux\n---\nbody\n", result);
    }

    [Fact]
    public void Given_an_empty_reach_When_a_member_is_added_Then_it_is_written_as_empty_quotes_and_reads_back_empty()
    {
        // When
        var result = GroupFileEditor.AddMember(Studio, new GroupMember("Desk bot", "studio-desk", "Desk", [], ""));

        // Then
        Assert.Contains("    reach: \"\"\n", result);
        Assert.Equal("", Read(result).Members[2].Reach);
    }

    [Fact]
    public void Given_an_entry_whose_dash_stands_alone_When_a_member_is_added_Then_the_new_entry_is_written_in_the_usual_two_space_style()
    {
        // Given
        var text = "---\ngroup: G\nmembers:\n  -\n    name: A\n    profile: a\n    machine: M\n---\nbody\n";

        // When
        var result = GroupFileEditor.AddMember(text, Desk());

        // Then
        Assert.Contains("    machine: M\n  - name: Desk bot\n    profile: studio-desk\n", result);
        Assert.Equal(2, Read(result).Members.Count);
    }

    [Fact]
    public void Given_a_board_followed_by_a_top_level_heading_When_a_member_is_added_Then_the_heading_goes_before_it()
    {
        // Given
        var text = Studio.Replace("## Hand-offs", "# Appendix");

        // When
        var result = GroupFileEditor.AddMember(text, Desk());

        // Then
        Assert.Contains("- Now: —\n\n### Desk bot\n\n# Appendix", result);
    }

    [Fact]
    public void Given_a_board_heading_in_other_letters_When_a_member_is_added_Then_it_still_counts_as_the_board()
    {
        // When
        var result = GroupFileEditor.AddMember(Studio.Replace("## Board", "## BOARD"), Desk());

        // Then
        Assert.Contains("### Desk bot", result);
    }

    [Fact]
    public void Given_a_board_heading_inside_a_tilde_fence_When_a_member_is_added_Then_it_is_ignored()
    {
        // Given
        var text = "---\ngroup: G\nmembers:\n  - name: A\n    profile: a\n    machine: M\n---\n~~~\n## Board\n~~~\n";

        // When
        var result = GroupFileEditor.AddMember(text, Desk());

        // Then
        Assert.DoesNotContain("### Desk bot", result);
    }

    [Fact]
    public void Given_no_platforms_When_a_member_is_added_Then_an_empty_list_is_written_and_read_back()
    {
        // When
        var result = GroupFileEditor.AddMember(Studio, new GroupMember("Desk bot", "studio-desk", "Desk", [], "desk/studio-desk"));

        // Then
        Assert.Contains("    platforms: []\n", result);
        Assert.Empty(Read(result).Members[2].Platforms);
    }

    [Fact]
    public void Given_text_that_is_not_a_group_file_When_a_member_is_added_Then_it_is_refused_untouched()
    {
        // When
        var error = Assert.Throws<GroupEditException>(() => GroupFileEditor.AddMember("# no front matter\n", Desk()));

        // Then
        Assert.Contains("front matter", error.Message);
    }

    [Fact]
    public void Given_three_members_When_the_middle_one_is_removed_Then_only_its_lines_are_gone()
    {
        // Given
        var three = GroupFileEditor.AddMember(Studio, Desk(), addBoardSection: false);

        // When
        var result = GroupFileEditor.RemoveMember(three, "scribe-bot", "tower");

        // Then
        Assert.Equal(three.Replace("  - name: Scribe Bot\n    profile: scribe-bot\n    machine: Tower\n    platforms: [Windows, linux-x64]\n    reach: tower/scribe-bot\n", ""), result);
        Assert.Equal(["scribe-mac", "studio-desk"], Read(result).Members.Select(m => m.Profile));
    }

    [Fact]
    public void Given_the_first_member_When_removed_Then_the_second_is_the_first()
    {
        // When
        var group = Read(GroupFileEditor.RemoveMember(Studio, "scribe-mac", "Laptop"));

        // Then
        Assert.Equal(["scribe-bot"], group.Members.Select(m => m.Profile));
    }

    [Fact]
    public void Given_the_last_member_When_removed_Then_the_line_after_the_list_is_kept()
    {
        // When
        var result = GroupFileEditor.RemoveMember(Studio, "scribe-bot", "Tower");

        // Then
        Assert.Contains("    reach: laptop/scribe-mac\nowner: someone\n---", result);
    }

    [Fact]
    public void Given_a_comment_above_the_next_member_When_a_member_is_removed_Then_the_comment_stays()
    {
        // Given
        var text = Studio.Replace("  - name: Scribe Bot", "  # the Windows one\n  - name: Scribe Bot");

        // When
        var result = GroupFileEditor.RemoveMember(text, "scribe-mac", "Laptop");

        // Then
        Assert.Contains("members:\n  # the Windows one\n  - name: Scribe Bot", result);
    }

    [Fact]
    public void Given_the_same_profile_on_two_machines_When_one_is_removed_Then_the_other_stays()
    {
        // Given
        var text = GroupFileEditor.AddMember(Studio, Desk("Scribe on Desk", "Desk", "scribe-mac"), addBoardSection: false);

        // When
        var group = Read(GroupFileEditor.RemoveMember(text, "scribe-mac", "desk"));

        // Then
        Assert.Equal([("scribe-mac", "Laptop"), ("scribe-bot", "Tower")], group.Members.Select(m => (m.Profile, m.Machine)));
    }

    [Fact]
    public void Given_the_only_member_When_removed_Then_it_is_refused_because_a_group_needs_one()
    {
        // Given
        var text = "---\ngroup: G\nmembers:\n  - name: A\n    profile: a\n    machine: M\n---\nbody\n";

        // When
        var error = Assert.Throws<GroupEditException>(() => GroupFileEditor.RemoveMember(text, "a", "M"));

        // Then
        Assert.Contains("at least one member", error.Message);
    }

    [Fact]
    public void Given_a_member_not_in_the_file_When_removed_Then_it_is_refused()
    {
        // When
        var error = Assert.Throws<GroupEditException>(() => GroupFileEditor.RemoveMember(Studio, "nobody", "Laptop"));

        // Then
        Assert.Contains("isn't in the group", error.Message);
    }

    [Fact]
    public void Given_crlf_line_endings_When_a_member_is_removed_Then_the_rest_stays_crlf()
    {
        // When
        var result = GroupFileEditor.RemoveMember(Studio.Replace("\n", "\r\n"), "scribe-mac", "Laptop");

        // Then
        Assert.Equal(GroupFileEditor.RemoveMember(Studio, "scribe-mac", "Laptop").Replace("\n", "\r\n"), result);
    }
}

public class GroupFileWriterTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mercury-groupwrite-" + Guid.NewGuid().ToString("N"));

    public GroupFileWriterTests() => Directory.CreateDirectory(_dir);

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    [Fact]
    public void Given_a_file_When_edited_Then_the_new_text_is_there_and_nothing_else_is_left_in_the_folder()
    {
        // Given
        var path = Path.Combine(_dir, "g.md");
        File.WriteAllText(path, "one");

        // When
        GroupFileWriter.Edit(path, t => t + " two");

        // Then
        Assert.Equal("one two", File.ReadAllText(path));
        Assert.Equal([path], Directory.GetFileSystemEntries(_dir));
    }

    [Fact]
    public void Given_a_file_with_a_byte_order_mark_and_crlf_When_edited_Then_those_bytes_survive()
    {
        // Given
        var path = Path.Combine(_dir, "g.md");
        File.WriteAllBytes(path, [0xEF, 0xBB, 0xBF, (byte)'a', (byte)'\r', (byte)'\n']);

        // When
        GroupFileWriter.Edit(path, t => t + "b\r\n");

        // Then
        Assert.Equal([0xEF, 0xBB, 0xBF, (byte)'a', (byte)'\r', (byte)'\n', (byte)'b', (byte)'\r', (byte)'\n'], File.ReadAllBytes(path));
    }

    [Fact]
    public void Given_an_edit_that_fails_When_it_runs_Then_the_file_is_untouched_and_no_temp_file_stays()
    {
        // Given
        var path = Path.Combine(_dir, "g.md");
        File.WriteAllText(path, "keep");

        // When
        Assert.Throws<GroupEditException>(() => GroupFileWriter.Edit(path, _ => throw new GroupEditException("no")));

        // Then
        Assert.Equal("keep", File.ReadAllText(path));
        Assert.Equal([path], Directory.GetFileSystemEntries(_dir));
    }

    [Fact]
    public void Given_the_file_gets_longer_while_the_edit_runs_When_it_would_be_written_Then_the_other_change_wins_and_it_says_so()
    {
        // Given
        var path = Path.Combine(_dir, "g.md");
        File.WriteAllText(path, "original");
        var stamp = File.GetLastWriteTimeUtc(path);

        // When
        var error = Assert.Throws<GroupEditException>(() => GroupFileWriter.Edit(path, t =>
        {
            File.WriteAllText(path, "someone else's longer edit");
            File.SetLastWriteTimeUtc(path, stamp);
            return t + "!";
        }));

        // Then
        Assert.Contains("changed while", error.Message);
        Assert.Equal("someone else's longer edit", File.ReadAllText(path));
        Assert.Equal([path], Directory.GetFileSystemEntries(_dir));
    }

    [Fact]
    public void Given_the_file_is_rewritten_at_the_same_length_while_the_edit_runs_When_it_would_be_written_Then_the_other_change_wins()
    {
        // Given
        var path = Path.Combine(_dir, "g.md");
        File.WriteAllText(path, "original");
        File.SetLastWriteTimeUtc(path, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        // When
        var error = Assert.Throws<GroupEditException>(() => GroupFileWriter.Edit(path, t =>
        {
            File.WriteAllText(path, "OVERRIDE");
            return t + "!";
        }));

        // Then
        Assert.Contains("changed while", error.Message);
        Assert.Equal("OVERRIDE", File.ReadAllText(path));
    }

    [Fact]
    public void Given_a_missing_file_When_edited_Then_it_is_refused_and_not_created()
    {
        // When
        var error = Assert.Throws<GroupEditException>(() => GroupFileWriter.Edit(Path.Combine(_dir, "gone.md"), t => t));

        // Then
        Assert.Contains("Couldn't read", error.Message);
        Assert.Empty(Directory.GetFileSystemEntries(_dir));
    }
}
