using Mercury.Core.Groups;

namespace Mercury.Tests;

public class GroupFileSettingsEditTests
{
    private const string Studio = "---\ngroup: Studio\ngoal: Ship it.\nmembers:\n  - name: Scribe (mac)\n    profile: scribe-mac\n    machine: Laptop\n    platforms: [macOS]\n    reach: laptop/scribe-mac\nowner: someone\n---\n\n# Studio rules\n\nBe kind.\n\n## Board\n### Scribe (mac)\n- Now: drafting\n\n## Hand-offs\n<!-- Newest first. -->\n";

    private static GroupFile Read(string text) => GroupFileParser.Parse(text, "studio.md").Group ?? throw new Xunit.Sdk.XunitException("did not parse");

    [Fact]
    public void Given_a_file_When_the_goal_changes_Then_only_that_line_differs()
    {
        Assert.Equal(Studio.Replace("goal: Ship it.", "goal: Ship it everywhere"), GroupFileEditor.SetHeader(Studio, "Studio", "Ship it everywhere", null));
    }

    [Fact]
    public void Given_a_name_with_a_colon_When_set_Then_it_is_quoted_and_reads_back()
    {
        // When
        var text = GroupFileEditor.SetHeader(Studio, "Studio: v2", "Ship it.", null);

        // Then
        Assert.Contains("group: \"Studio: v2\"\n", text);
        Assert.Equal("Studio: v2", Read(text).Name);
    }

    [Fact]
    public void Given_a_goal_When_it_is_blanked_Then_its_line_is_removed()
    {
        Assert.Equal(Studio.Replace("goal: Ship it.\n", ""), GroupFileEditor.SetHeader(Studio, "Studio", "  ", null));
    }

    [Fact]
    public void Given_no_repo_line_When_a_repo_is_set_Then_it_goes_in_above_members()
    {
        // When
        var text = GroupFileEditor.SetHeader(Studio, "Studio", "Ship it.", "acme/studio");

        // Then
        Assert.Contains("goal: Ship it.\nrepo: acme/studio\nmembers:\n", text);
        Assert.Equal("acme/studio", Read(text).Repo);
    }

    [Fact]
    public void Given_a_blank_name_When_set_Then_it_is_refused_and_nothing_changes()
    {
        Assert.Throws<GroupEditException>(() => GroupFileEditor.SetHeader(Studio, "  ", "x", null));
    }

    [Fact]
    public void Given_a_file_with_crlf_and_a_bom_When_the_goal_changes_Then_both_stay()
    {
        // Given
        var crlf = "\uFEFF" + Studio.Replace("\n", "\r\n");

        // When
        var text = GroupFileEditor.SetHeader(crlf, "Studio", "New", null);

        // Then
        Assert.Equal(crlf.Replace("goal: Ship it.", "goal: New"), text);
    }

    [Fact]
    public void Given_options_When_saved_Then_the_keys_sit_above_members_and_unknown_keys_stay()
    {
        // When
        var text = GroupFileEditor.SetOptions(Studio, new GroupOptions("laptop/scribe-mac", true, 6, ["merge", "push"]));

        // Then
        Assert.Contains("leader: laptop/scribe-mac\nhandoff: on\nmax_exchanges: 6\nneeds_approval: [merge, push]\nmembers:\n", text);
        Assert.Contains("owner: someone\n", text);
        var o = Read(text).Options;
        Assert.Equal(("laptop/scribe-mac", true, 6), (o.Leader, o.Handoff, o.MaxExchanges));
        Assert.Equal(["merge", "push"], o.NeedsApproval);
    }

    [Fact]
    public void Given_options_When_saved_Then_the_rules_gain_the_generated_block_and_the_board_is_untouched()
    {
        // When
        var text = GroupFileEditor.SetOptions(Studio, new GroupOptions(null, true, null, []));

        // Then
        var group = Read(text);
        Assert.Contains("<!-- collab-options -->", GroupMembership.Rules(group.Body));
        Assert.EndsWith("## Board\n### Scribe (mac)\n- Now: drafting\n\n## Hand-offs\n<!-- Newest first. -->\n", text);
        Assert.Contains("Be kind.", GroupMembership.Rules(group.Body));
    }

    [Fact]
    public void Given_saved_options_When_they_are_all_cleared_Then_the_file_is_the_original_again()
    {
        // Given
        var withOptions = GroupFileEditor.SetOptions(Studio, new GroupOptions("Scribe (mac)", true, 6, ["merge"]));

        // When
        var text = GroupFileEditor.SetOptions(withOptions, GroupOptions.None);

        // Then
        Assert.Equal(Studio, text);
    }

    [Fact]
    public void Given_options_saved_twice_When_the_second_differs_Then_one_block_remains_with_the_new_text()
    {
        // When
        var once = GroupFileEditor.SetOptions(Studio, new GroupOptions(null, true, null, []));
        var twice = GroupFileEditor.SetOptions(once, new GroupOptions(null, false, 4, []));

        // Then
        Assert.Equal(2, twice.Split("<!-- collab-options -->").Length);
        Assert.Contains("4 messages", twice);
        Assert.DoesNotContain("- Hand-off:", twice);
    }

    [Fact]
    public void Given_new_rules_When_saved_Then_the_old_rules_are_replaced_and_the_options_block_is_kept()
    {
        // Given
        var withOptions = GroupFileEditor.SetOptions(Studio, new GroupOptions(null, true, null, []));

        // When
        var text = GroupFileEditor.SetRules(withOptions, "# Studio rules\n\nBe bold.");

        // Then
        var rules = GroupMembership.Rules(Read(text).Body);
        Assert.Contains("Be bold.", rules);
        Assert.DoesNotContain("Be kind.", rules);
        Assert.Contains("Hand-off", rules);
        Assert.StartsWith("---\ngroup: Studio", text);
    }

    [Fact]
    public void Given_the_same_rules_When_saved_Then_the_text_is_returned_unchanged()
    {
        Assert.Equal(Studio, GroupFileEditor.SetRules(Studio, "# Studio rules\n\nBe kind."));
    }

    [Fact]
    public void Given_a_file_without_a_board_When_rules_are_saved_Then_the_whole_body_is_the_rules()
    {
        // Given
        var text = "---\ngroup: G\nmembers:\n  - name: A\n    profile: a\n    machine: M\n---\n\nold\n";

        // When
        var next = GroupFileEditor.SetRules(text, "new");

        // Then
        Assert.Equal("---\ngroup: G\nmembers:\n  - name: A\n    profile: a\n    machine: M\n---\n\nnew\n", next);
    }

    [Fact]
    public void Given_a_group_with_no_members_When_parsed_Then_an_empty_list_is_allowed()
    {
        // When
        var result = GroupFileParser.Parse("---\ngroup: G\nmembers: []\n---\n\nrules\n", "g.md");

        // Then
        Assert.Empty(result.Group!.Members);
    }

    [Fact]
    public void Given_an_empty_members_list_When_a_member_is_added_Then_the_entry_replaces_the_brackets()
    {
        // When
        var text = GroupFileEditor.AddMember("---\ngroup: G\nmembers: []\n---\n\nrules\n", new GroupMember("desk", "Laptop", ["macOS"], "laptop/desk"), addBoardSection: false);

        // Then
        Assert.Equal("---\ngroup: G\nmembers:\n  - profile: desk\n    machine: Laptop\n    tags: [macos]\n    reach: laptop/desk\n---\n\nrules\n", text);
    }

    [Fact]
    public void Given_a_group_whose_options_name_a_leader_When_the_first_member_joins_with_the_leader_policy_Then_that_member_leads()
    {
        // Given
        var empty = "---\ngroup: G\nmembers: []\n---\n\nrules\n";

        // When
        var text = GroupFileEditor.AddMember(empty, new GroupMember("desk", "Laptop", [], "laptop/desk"), addBoardSection: false, leaderIfFirst: true);

        // Then
        Assert.Equal("laptop/desk", Read(text).Options.Leader);
        Assert.Contains("leader: laptop/desk\n", text);
        Assert.Contains("- Leader: laptop/desk.", GroupMembership.Rules(Read(text).Body));
    }

    [Fact]
    public void Given_members_already_there_When_a_member_joins_with_the_leader_policy_Then_no_leader_is_set()
    {
        // When
        var text = GroupFileEditor.AddMember(Studio, new GroupMember("desk", "Laptop", [], "laptop/desk"), leaderIfFirst: true);

        // Then
        Assert.Null(Read(text).Options.Leader);
    }

    [Fact]
    public void Given_an_older_file_whose_leader_and_options_block_name_a_member_When_its_options_are_saved_Then_the_leader_is_written_as_the_reach_in_both()
    {
        // Given
        var old = "---\ngroup: G\nleader: Desk bot\nmembers:\n  - name: Desk bot\n    profile: desk\n    machine: Laptop\n    reach: laptop/desk\n---\n\nrules\n\n"
            + "<!-- collab-options -->\n## Group options\n- Leader: Desk bot. Ask them first about priorities, and tell them when you finish something the others depend on.\n<!-- /collab-options -->\n";

        // When
        var text = GroupFileEditor.SetOptions(old, Read(old).Options);

        // Then
        Assert.Contains("leader: laptop/desk\n", text);
        Assert.Contains("- Leader: laptop/desk.", text);
        Assert.DoesNotContain("Desk bot.", text);
    }

    [Fact]
    public void Given_rules_whose_options_block_names_an_old_leader_When_refreshed_with_the_read_options_Then_the_block_names_the_reach_in_place_and_the_rest_stays()
    {
        // Given
        var rules = "Be kind.\n\n<!-- collab-options -->\n## Group options\n- Leader: Desk bot. Ask them first.\n<!-- /collab-options -->\n\nAfter.";
        var options = GroupOptions.None with { Leader = "laptop/desk" };

        // When
        var fresh = GroupRules.Refresh(rules, options);

        // Then
        Assert.StartsWith("Be kind.\n\n<!-- collab-options -->\n## Group options\n- Leader: laptop/desk.", fresh);
        Assert.EndsWith("<!-- /collab-options -->\n\nAfter.", fresh);
        Assert.Equal("No block here.", GroupRules.Refresh("No block here.", options));
        Assert.Equal("Be kind.\n\nAfter.", GroupRules.Refresh(rules, GroupOptions.None));
    }
}
