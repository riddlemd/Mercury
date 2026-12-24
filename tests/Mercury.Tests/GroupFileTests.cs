using Mercury.Core.Groups;

namespace Mercury.Tests;

public class GroupFileTests
{
    private const string Studio = """
        ---
        group: Studio
        goal: Ship the app on every platform.
        repo: acme/studio
        owner: someone   # an unknown key is tolerated
        members:
          - name: Scribe (mac)
            profile: scribe-mac
            machine: Laptop
            platforms: [macOS, linux-arm64 (Docker)]
            reach: laptop/scribe-mac
          - name: Scribe Bot
            profile: scribe-bot
            machine: Tower
            platforms: [Windows, linux-x64]
            reach: tower/scribe-bot
        ---

        # Studio rules

        ## Board
        ### Scribe (mac)
        - Now: drafting
        """;

    [Fact]
    public void Given_a_group_file_When_parsed_Then_header_members_and_body_are_read()
    {
        // When
        var result = GroupFileParser.Parse(Studio, "studio.md");

        // Then
        var group = Assert.IsType<GroupFile>(result.Group);
        Assert.Null(result.Error);
        Assert.Equal(("Studio", "Ship the app on every platform.", "acme/studio", "studio"), (group.Name, group.Goal, group.Repo, group.Key));
        Assert.Equal(2, group.Members.Count);
        var first = group.Members[0];
        Assert.Equal(("scribe-mac", "Laptop", "laptop/scribe-mac", "laptop/scribe-mac"), (first.Profile, first.Machine, first.Reach, first.Label));
        Assert.Equal(["macos", "linux", "arm64", "docker"], first.Tags);
        Assert.Equal("tower/scribe-bot", group.Members[1].Label);
        Assert.StartsWith("# Studio rules", group.Body);
        Assert.Contains("### Scribe (mac)", group.Body);
        Assert.DoesNotContain("members:", group.Body);
    }

    [Fact]
    public void Given_quoted_values_block_lists_and_folded_goal_When_parsed_Then_they_read_plainly()
    {
        // Given
        var text = "---\ngroup: \"Quoted: name\"\ngoal: >\n  one line\n  continued\nrepo: 'a/b'\nmembers:\n  - name: A\n    profile: a\n    machine: M\n    platforms:\n      - macOS\n      - Windows\n---\nbody";

        // When
        var group = GroupFileParser.Parse(text, "q.md").Group!;

        // Then
        Assert.Equal("Quoted: name", group.Name);
        Assert.Equal("one line continued", group.Goal);
        Assert.Equal("a/b", group.Repo);
        Assert.Equal(["windows", "macos"], group.Members[0].Tags);
        Assert.Equal("body", group.Body);
    }

    [Fact]
    public void Given_comments_blank_lines_scalars_and_commas_in_parens_When_parsed_Then_they_read_plainly()
    {
        // Given
        var text = "---\n# a comment line\ngroup: Studio\n\ngoal: Track C#   # trailing comment\nrepo: \"keep # this\"\nmembers:\n\n  - name: A\n    profile: a\n    machine: M\n    platforms: macOS\n  - name: B\n    profile: b\n    machine: M\n    platforms: [one (x, y), 'two, three', four]\n---\n";

        // When
        var group = GroupFileParser.Parse(text, "s.md").Group!;

        // Then
        Assert.Equal("Track C#", group.Goal);
        Assert.Equal("it's", GroupFileParser.Parse("---\ngoal: 'it''s'\nmembers:\n  - name: A\n    profile: a\n---\n", "q.md").Group!.Goal);
        Assert.Equal("keep # this", group.Repo);
        Assert.Equal(["macos"], group.Members[0].Tags);
        Assert.Equal(["one-x", "y", "two", "three", "four"], group.Members[1].Tags);
    }

    [Fact]
    public void Given_a_tab_in_the_indent_When_parsed_Then_the_error_names_the_line()
    {
        // When
        var result = GroupFileParser.Parse("---\ngroup: X\nmembers:\n\t- name: A\n---\n", "t.md");

        // Then
        Assert.Contains("Line 4", result.Error);
        Assert.Contains("tabs", result.Error);
    }

    [Fact]
    public void Given_a_list_written_at_the_keys_own_indent_When_parsed_Then_it_reads_as_that_keys_list()
    {
        // Given
        var text = "---\ngroup: X\nmembers:\n- name: A\n  profile: a\n  machine: M\n- name: B\n  profile: b\n  machine: M\n---\n";

        // When
        var group = GroupFileParser.Parse(text, "x.md").Group!;

        // Then
        Assert.Equal(["a", "b"], group.Members.Select(m => m.Profile));
    }

    [Fact]
    public void Given_a_group_with_no_name_key_When_parsed_Then_the_file_name_names_it()
    {
        // Given
        var text = "---\nmembers:\n  - name: A\n    profile: a\n    machine: M\n---\n";

        // When
        var group = GroupFileParser.Parse(text, "side-project.md").Group!;

        // Then
        Assert.Equal("side-project", group.Name);
        Assert.Null(group.Goal);
        Assert.Equal("", group.Members[0].Reach);
    }

    [Theory]
    [InlineData("# just markdown\n", "front matter")]
    [InlineData("---\ngroup: X\nmembers:\n  - name: A\n", "never closed")]
    [InlineData("---\ngroup: X\nmembers:\n  - machine: M\n---\n", "Member 1 has no profile")]
    [InlineData("---\ngroup: X\nmembers:\n  - name: A\n---\n", "Member 'A' has no profile")]
    [InlineData("---\ngroup: X\n---\n", "no members")]
    [InlineData("---\ngroup: X\nmembers: nope\n---\n", "must be a list")]
    [InlineData("---\ngroup X\nmembers: []\n---\n", "Line 2")]
    [InlineData("---\n  group: X\nmembers: []\n---\n", "Line 3")]
    [InlineData("---\ngroup: X\nmembers:\n  - name: A\n   profile: a\n---\n", "Line 5")]
    public void Given_a_malformed_file_When_parsed_Then_the_error_says_what_and_where(string text, string expected)
    {
        // When
        var result = GroupFileParser.Parse(text, "bad.md");

        // Then
        Assert.Null(result.Group);
        Assert.Contains(expected, result.Error);
    }

    [Fact]
    public void Given_a_member_When_asked_for_its_handles_Then_name_profile_and_reach_all_answer_to_it()
    {
        // Given
        var member = GroupFileParser.Parse(Studio, "studio.md").Group!.Members[1];

        // Then
        Assert.True(member.Answers("tower/scribe-bot"));
        Assert.True(member.Answers("@Scribe-Bot"));
        Assert.False(member.Answers("Scribe Bot"));
        Assert.True(member.Answers("SCRIBE-BOT@tower"));
        Assert.False(member.Answers("scribe-mac"));
        var odd = new GroupMember("the-profile", "Tower", [], "tower/the-alias");
        Assert.True(odd.Answers("the-alias"));
        Assert.True(odd.Answers("the-profile"));
        Assert.False(odd.Answers("display name"));
        Assert.False(member.Answers(""));
    }

    [Fact]
    public void Given_windows_line_endings_and_a_byte_order_mark_When_parsed_Then_it_still_reads()
    {
        // Given
        var text = "\uFEFF" + Studio.Replace("\n", "\r\n");

        // When
        var group = GroupFileParser.Parse(text, "studio.md").Group!;

        // Then
        Assert.Equal("Studio", group.Name);
        Assert.Equal("Tower", group.Members[1].Machine);
    }

    [Fact]
    public void Given_an_older_file_whose_members_have_names_When_parsed_Then_the_name_is_ignored_and_each_member_is_shown_by_its_reach()
    {
        // When
        var group = GroupFileParser.Parse(Studio, "studio.md").Group!;

        // Then
        Assert.Equal(["laptop/scribe-mac", "tower/scribe-bot"], group.Members.Select(m => m.Label));
        Assert.Equal("Scribe (mac)", group.Members[0].LegacyName);
    }

    [Fact]
    public void Given_a_file_whose_members_have_no_name_When_parsed_Then_it_reads_and_a_member_without_a_reach_is_shown_by_machine_and_profile()
    {
        // Given
        var text = "---\ngroup: G\nmembers:\n  - profile: desk\n    machine: Back Office\n  - profile: ops\n    machine: Tower\n    reach: tower/ops\n---\nbody\n";

        // When
        var result = GroupFileParser.Parse(text, "g.md");

        // Then
        Assert.Null(result.Error);
        Assert.Equal(["back office/desk", "tower/ops"], result.Group!.Members.Select(m => m.Label));
        Assert.All(result.Group.Members, m => Assert.Null(m.LegacyName));
    }

    [Fact]
    public void Given_a_member_without_a_profile_When_parsed_Then_the_error_names_the_profile_as_missing()
    {
        // When
        var result = GroupFileParser.Parse("---\ngroup: G\nmembers:\n  - machine: Tower\n---\n", "g.md");

        // Then
        Assert.Null(result.Group);
        Assert.Equal("Member 1 has no profile.", result.Error);
    }

    [Fact]
    public void Given_an_older_file_whose_leader_is_a_members_name_When_parsed_Then_the_leader_is_that_members_reach()
    {
        // Given
        var text = Studio.Replace("members:\n", "leader: Scribe Bot\nmembers:\n");

        // When
        var group = GroupFileParser.Parse(text, "studio.md").Group!;

        // Then
        Assert.Equal("tower/scribe-bot", group.Options.Leader);
    }

    [Theory]
    [InlineData("SCRIBE-BOT", "tower/scribe-bot")]
    [InlineData("Tower/Scribe-Bot", "tower/scribe-bot")]
    [InlineData("tower/scribe-bot", "tower/scribe-bot")]
    [InlineData("Somebody Else", "Somebody Else")]
    public void Given_a_leader_written_as_a_profile_a_reach_or_an_unknown_name_When_parsed_Then_a_member_is_read_as_its_reach_and_anything_else_is_kept(string written, string read)
    {
        // Given
        var text = Studio.Replace("members:\n", $"leader: {written}\nmembers:\n");

        // When
        var group = GroupFileParser.Parse(text, "studio.md").Group!;

        // Then
        Assert.Equal(read, group.Options.Leader);
    }

    [Fact]
    public void Given_a_member_whose_reach_is_not_machine_slash_profile_When_shown_Then_its_label_is_the_reach_as_written()
    {
        // Given
        var member = new GroupMember("the-profile", "Tower", [], "tower/the-alias");

        // Then
        Assert.Equal("tower/the-alias", member.Label);
    }
}
