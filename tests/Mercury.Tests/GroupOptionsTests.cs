using Mercury.Core.Groups;

namespace Mercury.Tests;

public class GroupOptionsTests
{
    private const string Front = "---\ngroup: S\n{0}members:\n  - name: Scribe (mac)\n    profile: a\n    machine: M\n---\n\n# Rules\n";

    private static GroupFile Parse(string extra)
    {
        var result = GroupFileParser.Parse(string.Format(Front, extra), "s.md");
        return result.Group ?? throw new Xunit.Sdk.XunitException(result.Error);
    }

    [Fact]
    public void Given_no_option_keys_When_parsed_Then_every_option_is_unset()
    {
        // When
        var o = Parse("").Options;

        // Then
        Assert.Null(o.Leader);
        Assert.False(o.Handoff);
        Assert.Null(o.MaxExchanges);
        Assert.Empty(o.NeedsApproval);
    }

    [Fact]
    public void Given_a_leader_key_naming_a_member_by_its_old_display_name_When_parsed_Then_the_leader_is_that_members_reach()
    {
        Assert.Equal("m/a", Parse("leader: Scribe (mac)\n").Options.Leader);
    }

    [Theory]
    [InlineData("on", true)]
    [InlineData("true", true)]
    [InlineData("Yes", true)]
    [InlineData("off", false)]
    [InlineData("no", false)]
    [InlineData("nonsense", false)]
    public void Given_a_handoff_value_When_parsed_Then_it_reads_as_on_or_off(string value, bool expected)
    {
        Assert.Equal(expected, Parse($"handoff: {value}\n").Options.Handoff);
    }

    [Theory]
    [InlineData("6", 6)]
    [InlineData("", null)]
    [InlineData("0", null)]
    [InlineData("-3", null)]
    [InlineData("many", null)]
    public void Given_a_max_exchanges_value_When_parsed_Then_only_a_positive_number_counts(string value, int? expected)
    {
        Assert.Equal(expected, Parse($"max_exchanges: {value}\n").Options.MaxExchanges);
    }

    [Fact]
    public void Given_a_flow_list_When_needs_approval_is_parsed_Then_each_item_is_kept_in_order()
    {
        Assert.Equal(["merge", "push", "send invoices"], Parse("needs_approval: [merge, push, send invoices]\n").Options.NeedsApproval);
    }

    [Fact]
    public void Given_a_dash_list_When_needs_approval_is_parsed_Then_it_reads_the_same()
    {
        Assert.Equal(["merge", "release"], Parse("needs_approval:\n  - merge\n  - release\n").Options.NeedsApproval);
    }

    [Fact]
    public void Given_a_comma_text_When_needs_approval_is_parsed_Then_it_splits_at_the_commas()
    {
        Assert.Equal(["merge", "push"], Parse("needs_approval: merge, push\n").Options.NeedsApproval);
    }

    [Fact]
    public void Given_an_unknown_key_When_parsed_Then_the_group_still_reads()
    {
        Assert.Equal("S", Parse("colour: teal\n").Name);
    }

    [Fact]
    public void Given_no_options_When_the_block_is_made_Then_it_is_empty()
    {
        Assert.Equal("", GroupRules.Block(GroupOptions.None));
    }

    [Fact]
    public void Given_every_option_When_the_block_is_made_Then_one_line_each_between_its_markers()
    {
        // When
        var block = GroupRules.Block(new GroupOptions("Scribe (mac)", true, 6, ["merge", "push"]));

        // Then
        var lines = block.Split('\n');
        Assert.Equal("<!-- collab-options -->", lines[0]);
        Assert.Equal("## Group options", lines[1]);
        Assert.Equal("<!-- /collab-options -->", lines[^1]);
        Assert.Contains(lines, l => l.Contains("Leader") && l.Contains("Scribe (mac)"));
        Assert.Contains(lines, l => l.Contains("Hand-off"));
        Assert.Contains(lines, l => l.Contains("6 messages"));
        Assert.Contains(lines, l => l.Contains("merge, push"));
        Assert.Equal(7, lines.Length);
    }

    [Fact]
    public void Given_only_handoff_off_and_nothing_else_When_the_block_is_made_Then_no_hand_off_line_appears()
    {
        Assert.DoesNotContain("Hand-off", GroupRules.Block(new GroupOptions(null, false, 3, [])));
    }

    [Fact]
    public void Given_rules_with_a_block_When_stripped_Then_the_block_and_its_blank_lines_go()
    {
        // Given
        var rules = "# R\n\nBe nice.\n\n" + GroupRules.Block(new GroupOptions(null, true, null, []));

        // When / Then
        Assert.Equal("# R\n\nBe nice.", GroupRules.Strip(rules));
    }

    [Fact]
    public void Given_edited_rules_When_composed_with_options_Then_the_block_follows_after_one_blank_line()
    {
        // When
        var rules = GroupRules.Compose("Be nice.\n", new GroupOptions(null, true, null, []));

        // Then
        Assert.StartsWith("Be nice.\n\n<!-- collab-options -->\n", rules);
        Assert.EndsWith("<!-- /collab-options -->", rules);
    }

    [Fact]
    public void Given_a_body_with_a_block_and_a_board_When_the_editable_rules_are_taken_Then_neither_is_in_them()
    {
        // Given
        var body = "# R\n\nBe nice.\n\n" + GroupRules.Block(new GroupOptions(null, true, null, [])) + "\n\n## Board\n### A\n";

        // When / Then
        Assert.Equal("# R\n\nBe nice.", GroupRules.Editable(body));
    }

    [Theory]
    [InlineData("tower/scribe", " TOWER/Scribe ", true)]
    [InlineData("tower/scribe", "tower/scribe", true)]
    [InlineData("tower/scribe", "tower/scribe-bot", false)]
    [InlineData("tower/scribe", null, false)]
    [InlineData("tower/scribe", "  ", false)]
    public void Given_a_members_reach_and_a_leader_When_compared_Then_case_and_outer_spaces_dont_count(string label, string? leader, bool same)
    {
        Assert.Equal(same, GroupOptions.SameLeader(label, leader));
    }
}
