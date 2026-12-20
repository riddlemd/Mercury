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
        Assert.Equal(("Scribe (mac)", "scribe-mac", "Laptop", "laptop/scribe-mac"), (first.Name, first.Profile, first.Machine, first.Reach));
        Assert.Equal(["macOS", "linux-arm64 (Docker)"], first.Platforms);
        Assert.Equal("Scribe Bot", group.Members[1].Name);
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
        Assert.Equal(["macOS", "Windows"], group.Members[0].Platforms);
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
        Assert.Equal(["macOS"], group.Members[0].Platforms);
        Assert.Equal(["one (x, y)", "two, three", "four"], group.Members[1].Platforms);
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
        Assert.Equal(["A", "B"], group.Members.Select(m => m.Name));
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
    [InlineData("---\ngroup: X\nmembers:\n  - profile: a\n    machine: M\n---\n", "Member 1 has no name")]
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
        Assert.True(member.Answers("scribe bot"));
        Assert.True(member.Answers("SCRIBE-BOT@tower"));
        Assert.False(member.Answers("scribe-mac"));
        var odd = new GroupMember("Display Name", "the-profile", "Tower", [], "tower/the-alias");
        Assert.True(odd.Answers("the-alias"));
        Assert.True(odd.Answers("the-profile"));
        Assert.True(odd.Answers("display name"));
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
}
