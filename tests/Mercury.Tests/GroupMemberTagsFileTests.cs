using System.Text;
using Mercury.Core.Groups;

namespace Mercury.Tests;

public class GroupMemberTagsFileTests
{
    private const string Studio = """
        ---
        group: Studio
        goal: Ship it.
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
        owner: someone
        ---

        # Studio rules

        ## Board
        ### Scribe (mac)
        - Now: drafting
        """;

    private static GroupFile Read(string text) =>
        GroupFileParser.Parse(text, "studio.md").Group ?? throw new Xunit.Sdk.XunitException("did not parse");

    private static string Entry(string profile, string extra = "", string tags = "") =>
        $"  - name: {profile}\n    profile: {profile}\n    machine: M\n{tags}{extra}    reach: m/{profile}\n";

    private static string File2(string first, string second) => $"---\ngroup: G\nmembers:\n{first}{second}---\nbody\n";

    // ---- reading ----

    [Fact]
    public void Given_a_file_with_only_platforms_When_parsed_Then_each_member_reads_them_as_tags()
    {
        // When
        var group = Read(Studio);

        // Then
        Assert.Equal(["macos", "linux", "arm64", "docker"], group.Members[0].Tags);
        Assert.Equal(["windows", "linux", "x64"], group.Members[1].Tags);
    }

    [Fact]
    public void Given_a_member_with_tags_and_platforms_When_parsed_Then_tags_win()
    {
        // Given
        var text = File2(Entry("a", tags: "    tags: [linux, gpu]\n", extra: "    platforms: [Windows]\n"), Entry("b"));

        // When
        var group = Read(text);

        // Then
        Assert.Equal(["linux", "gpu"], group.Members[0].Tags);
        Assert.Empty(group.Members[1].Tags);
    }

    [Fact]
    public void Given_an_empty_tags_list_beside_platforms_When_parsed_Then_the_empty_list_wins()
    {
        var group = Read(File2(Entry("a", tags: "    tags: []\n", extra: "    platforms: [Windows]\n"), Entry("b")));

        Assert.Empty(group.Members[0].Tags);
    }

    [Fact]
    public void Given_hand_written_tags_in_a_block_list_or_a_single_word_When_parsed_Then_they_are_normalized()
    {
        // Given
        var text = File2(Entry("a", tags: "    tags:\n      - Linux x64\n      - Nvidia\n"), Entry("b", tags: "    tags: Docker\n"));

        // When
        var group = Read(text);

        // Then
        Assert.Equal(["linux", "x64", "gpu", "cuda"], group.Members[0].Tags);
        Assert.Equal(["docker"], group.Members[1].Tags);
    }

    // ---- writing one member's tags ----

    [Fact]
    public void Given_a_member_with_platforms_When_its_tags_are_set_Then_only_its_platforms_line_becomes_a_tags_line()
    {
        // When
        var result = GroupFileEditor.SetMemberTags(Studio, "scribe-mac", "Laptop", ["macos", "arm64", "metal"]);

        // Then
        Assert.Equal(Studio.Replace("    platforms: [macOS, linux-arm64 (Docker)]\n", "    tags: [macos, arm64, gpu, metal]\n"), result);
        var group = Read(result);
        Assert.Equal(["macos", "arm64", "gpu", "metal"], group.Members[0].Tags);
        Assert.Equal(["windows", "linux", "x64"], group.Members[1].Tags);
        Assert.Contains("    platforms: [Windows, linux-x64]\n", result);
    }

    [Fact]
    public void Given_a_member_that_was_not_touched_When_another_is_edited_Then_its_lines_stay_byte_for_byte()
    {
        // When
        var result = GroupFileEditor.SetMemberTags(Studio, "scribe-bot", "tower", ["windows", "x64", "wsl"]);

        // Then
        Assert.Equal(Studio.Replace("    platforms: [Windows, linux-x64]\n", "    tags: [windows, x64, wsl]\n"), result);
    }

    [Fact]
    public void Given_a_file_with_a_BOM_and_CRLF_When_a_member_is_edited_Then_the_new_line_uses_CRLF_and_the_rest_is_unchanged()
    {
        // Given
        var text = "\uFEFF" + Studio.Replace("\n", "\r\n");

        // When
        var result = GroupFileEditor.SetMemberTags(text, "scribe-mac", "Laptop", ["docker"]);

        // Then
        Assert.Equal(text.Replace("    platforms: [macOS, linux-arm64 (Docker)]\r\n", "    tags: [docker]\r\n"), result);
        Assert.StartsWith("\uFEFF---", result);
    }

    [Fact]
    public void Given_platforms_written_as_a_block_list_When_the_member_is_edited_Then_the_block_becomes_one_tags_line()
    {
        // Given
        var text = File2(Entry("a", tags: "    platforms:\n      - macOS\n      - web\n"), Entry("b", tags: "    platforms:\n      - linux\n"));

        // When
        var result = GroupFileEditor.SetMemberTags(text, "a", "M", ["macos", "web", "docker"]);

        // Then
        Assert.Equal(File2(Entry("a", tags: "    tags: [macos, docker, web]\n"), Entry("b", tags: "    platforms:\n      - linux\n")), result);
    }

    [Fact]
    public void Given_a_member_with_both_keys_When_edited_Then_one_tags_line_stays_and_platforms_goes()
    {
        // Given
        var text = File2(Entry("a", tags: "    tags: [linux]\n", extra: "    platforms: [Windows]\n"), Entry("b", tags: "    platforms: [mac]\n"));

        // When
        var result = GroupFileEditor.SetMemberTags(text, "a", "M", ["linux", "gpu"]);

        // Then
        Assert.Equal(File2(Entry("a", tags: "    tags: [linux, gpu]\n"), Entry("b", tags: "    platforms: [mac]\n")), result);
    }

    [Fact]
    public void Given_a_member_with_neither_key_When_edited_Then_a_tags_line_is_added_after_its_last_line()
    {
        // Given
        var text = File2(Entry("a", extra: "    note: keep me\n    # a comment\n"), Entry("b"));

        // When
        var result = GroupFileEditor.SetMemberTags(text, "a", "M", ["Linux"]);

        // Then
        Assert.Equal(File2(Entry("a", extra: "    note: keep me\n    # a comment\n") + "    tags: [linux]\n", Entry("b")), result);
        Assert.Equal(["linux"], Read(result).Members[0].Tags);
    }

    [Fact]
    public void Given_the_key_on_the_dash_line_When_edited_Then_the_dash_stays()
    {
        // Given
        var text = "---\ngroup: G\nmembers:\n  - platforms: [x]\n    name: a\n    profile: a\n    machine: M\n---\n";

        // When
        var result = GroupFileEditor.SetMemberTags(text, "a", "M", ["docker"]);

        // Then
        Assert.Equal("---\ngroup: G\nmembers:\n  - tags: [docker]\n    name: a\n    profile: a\n    machine: M\n---\n", result);
    }

    [Fact]
    public void Given_no_tags_When_a_member_is_edited_Then_an_empty_tags_list_is_written()
    {
        var result = GroupFileEditor.SetMemberTags(Studio, "scribe-mac", "Laptop", []);

        Assert.Contains("    tags: []\n", result);
        Assert.Empty(Read(result).Members[0].Tags);
    }

    [Fact]
    public void Given_the_tags_a_member_already_has_When_set_again_Then_the_text_is_returned_as_it_was()
    {
        // Given
        var once = GroupFileEditor.SetMemberTags(Studio, "scribe-mac", "Laptop", ["linux"]);

        // When / Then: already tags, same list
        Assert.Same(once, GroupFileEditor.SetMemberTags(once, "scribe-mac", "Laptop", ["Linux"]));
        // platforms alone that already read as these tags: nothing to edit, the old key is left alone
        Assert.Same(Studio, GroupFileEditor.SetMemberTags(Studio, "scribe-bot", "Tower", ["windows", "linux", "x64"]));
    }

    [Fact]
    public void Given_two_members_with_one_profile_on_different_machines_When_one_is_edited_Then_the_one_on_that_machine_changes()
    {
        // Given
        var text = File2(Entry("a", tags: "    tags: [linux]\n").Replace("machine: M", "machine: One"), Entry("a", tags: "    tags: [linux]\n").Replace("machine: M", "machine: Two"));

        // When
        var result = GroupFileEditor.SetMemberTags(text, "a", "two", ["windows"]);

        // Then
        var group = Read(result);
        Assert.Equal(["linux"], group.Members[0].Tags);
        Assert.Equal(["windows"], group.Members[1].Tags);
    }

    [Fact]
    public void Given_a_nested_block_with_its_own_tags_key_When_the_member_is_edited_Then_only_the_members_own_key_changes()
    {
        // Given
        var text = File2(Entry("a", tags: "    tags: [linux]\n", extra: "    meta:\n      tags: [nested]\n"), Entry("b"));

        // When
        var result = GroupFileEditor.SetMemberTags(text, "a", "M", ["windows"]);

        // Then
        Assert.Equal(File2(Entry("a", tags: "    tags: [windows]\n", extra: "    meta:\n      tags: [nested]\n"), Entry("b")), result);
    }

    [Fact]
    public void Given_a_list_whose_dashes_line_up_with_the_key_When_the_member_is_edited_Then_the_whole_list_is_replaced()
    {
        // Given
        var text = File2(Entry("a", tags: "    platforms:\n    - macOS\n    - web\n"), Entry("b"));

        // When
        var result = GroupFileEditor.SetMemberTags(text, "a", "M", ["linux"]);

        // Then
        Assert.Equal(File2(Entry("a", tags: "    tags: [linux]\n"), Entry("b")), result);
    }

    [Fact]
    public void Given_a_comment_inside_a_block_list_When_the_member_is_edited_Then_the_whole_list_goes_and_the_next_key_stays()
    {
        // Given
        var text = File2(Entry("a", tags: "    platforms:\n    - macOS\n    # the web one\n    - web\n"), Entry("b"));

        // When
        var result = GroupFileEditor.SetMemberTags(text, "a", "M", ["linux"]);

        // Then
        Assert.Equal(File2(Entry("a", tags: "    tags: [linux]\n"), Entry("b")), result);
    }

    [Fact]
    public void Given_a_CRLF_file_and_a_member_with_no_tags_key_When_edited_Then_the_added_line_ends_in_CRLF()
    {
        // Given
        var text = File2(Entry("a"), Entry("b")).Replace("\n", "\r\n");

        // When
        var result = GroupFileEditor.SetMemberTags(text, "b", "M", ["linux"]);

        // Then
        Assert.Equal(File2(Entry("a"), Entry("b") + "    tags: [linux]\n").Replace("\n", "\r\n"), result);
    }

    [Fact]
    public void Given_entries_written_with_a_wide_gap_after_the_dash_When_a_member_without_the_key_is_edited_Then_the_new_line_lines_up_with_its_keys()
    {
        // Given
        var text = "---\ngroup: G\nmembers:\n  -   name: a\n      profile: a\n      machine: M\n---\n";

        // When
        var result = GroupFileEditor.SetMemberTags(text, "a", "M", ["linux"]);

        // Then
        Assert.Equal("---\ngroup: G\nmembers:\n  -   name: a\n      profile: a\n      machine: M\n      tags: [linux]\n---\n", result);
    }

    [Fact]
    public void Given_a_member_that_is_not_in_the_file_When_its_tags_are_set_Then_it_is_refused()
    {
        var error = Assert.Throws<GroupEditException>(() => GroupFileEditor.SetMemberTags(Studio, "nobody", "Laptop", ["linux"]));

        Assert.Contains("isn't in the group", error.Message);
    }

    [Fact]
    public void Given_a_file_on_disk_When_one_members_tags_are_written_Then_the_file_differs_only_on_that_members_line()
    {
        // Given
        var path = Path.Combine(Path.GetTempPath(), $"tags-{Guid.NewGuid():N}.md");
        File.WriteAllBytes(path, new UTF8Encoding(false).GetBytes(Studio));
        try
        {
            // When
            GroupFileWriter.Edit(path, text => GroupFileEditor.SetMemberTags(text, "scribe-bot", "Tower", ["windows", "x64"]));

            // Then
            Assert.Equal(Studio.Replace("    platforms: [Windows, linux-x64]\n", "    tags: [windows, x64]\n"), File.ReadAllText(path));
        }
        finally { File.Delete(path); }
    }
}
