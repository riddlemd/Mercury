using Mercury.Core.Groups;

namespace Mercury.Tests;

public class GroupMembersRulesTests
{
    private static GroupMember M(string machine, string profile, params string[] tags) => new(profile, machine, tags, $"{machine}/{profile}");

    private static readonly GroupMember Mac = M("laptop", "studio", "macos", "arm64");
    private static readonly GroupMember Tower = M("tower", "studio-win", "windows", "linux", "x64", "gpu", "docker", "wsl");

    [Fact]
    public void Given_two_members_When_the_block_is_made_for_one_Then_it_names_its_own_reach_and_lists_only_the_other_with_tags()
    {
        // When
        var block = GroupRules.MembersBlock("laptop/studio", [Mac, Tower]);

        // Then
        Assert.StartsWith("## Members\nYou are `laptop/studio`.", block, StringComparison.Ordinal);
        Assert.Contains("- `tower/studio-win`: windows, linux, x64, gpu, docker, wsl", block, StringComparison.Ordinal);
        Assert.DoesNotContain("- `laptop/studio`", block, StringComparison.Ordinal);
        Assert.DoesNotContain("macos", block, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_a_block_When_read_Then_it_says_to_message_by_reach_and_never_by_a_bare_name_or_the_signing_handle()
    {
        var block = GroupRules.MembersBlock("laptop/studio", [Mac, Tower]);

        Assert.Contains("call `agent_message` (or `message_agent` in your Bot Chat) with target set to their reach exactly as listed above (machine/profile)", block, StringComparison.Ordinal);
        Assert.Contains("Never use a bare name or the @handle a message was signed with: a bare name can resolve to a stale or wrong agent.", block, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_a_member_without_tags_When_the_block_is_made_Then_its_line_is_just_the_reach()
    {
        var block = GroupRules.MembersBlock("laptop/studio", [Mac, M("lab", "bot")]);

        Assert.Contains("\n- `lab/bot`\n", block, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_the_group_has_no_other_member_When_the_block_is_made_Then_nothing_is_added()
    {
        Assert.Equal("", GroupRules.MembersBlock("laptop/studio", [Mac]));
        Assert.Equal("", GroupRules.MembersBlock("laptop/studio", []));
        Assert.Equal("Rules.\n", GroupRules.WithMembers("Rules.\n", "laptop/studio", [Mac]));
    }

    [Fact]
    public void Given_rules_with_options_When_the_members_are_added_Then_the_section_follows_group_options()
    {
        // Given
        var withOptions = GroupRules.WithOptions("Be nice.", new GroupOptions(null, true, null, []));

        // When
        var rules = GroupRules.WithMembers(withOptions, "laptop/studio", [Mac, Tower]);

        // Then
        Assert.True(rules.IndexOf("## Group options", StringComparison.Ordinal) < rules.IndexOf("## Members", StringComparison.Ordinal));
        Assert.Contains("\n\n## Members\n", rules, StringComparison.Ordinal);
        Assert.StartsWith("Be nice.\n\n## Group options", rules, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_a_members_section_When_the_pushed_rules_are_made_Then_it_comes_before_the_board_lines()
    {
        var rules = GroupRules.WithMembers("Be nice.", "laptop/studio", [Mac, Tower]);

        var pushed = Mercury.Core.Groups.Store.StoreRules.For(rules, "/h/g/group.md", "laptop/studio");

        Assert.True(pushed.IndexOf("## Members", StringComparison.Ordinal) < pushed.IndexOf("Your board is", StringComparison.Ordinal));
    }

    [Fact]
    public void Given_the_default_template_When_rendered_Then_it_sends_the_bot_to_the_members_list_not_to_front_matter()
    {
        var text = GroupTemplates.Render(GroupTemplates.DefaultRules, "G", "goal", "o/r", []);

        Assert.DoesNotContain("front matter", text, StringComparison.Ordinal);
        Assert.Contains("target = their reach (listed under Members below)", text, StringComparison.Ordinal);
        Assert.Contains("tags (listed under Members below)", text, StringComparison.Ordinal);
    }
}
