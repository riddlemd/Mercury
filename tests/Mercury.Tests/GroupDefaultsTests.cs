using Mercury.Core.Groups;
using Mercury.Core.Peers;
using Mercury.Core.Shell;

namespace Mercury.Tests;

public class GroupDefaultsTests
{
    [Fact]
    public void Given_a_template_with_placeholders_When_rendered_Then_each_is_replaced()
    {
        // When
        var text = GroupTemplates.Render("{group}|{goal}|{repo}|{members}", "Studio", "Ship it", "acme/studio", ["A", "B"]);

        // Then
        Assert.Equal("Studio|Ship it|acme/studio|A, B", text);
    }

    [Fact]
    public void Given_blank_goal_repo_and_members_When_rendered_Then_plain_stand_ins_are_used()
    {
        Assert.Equal("(no goal yet)|the group's repository|(none yet)", GroupTemplates.Render("{goal}|{repo}|{members}", "S", "", " ", []));
    }

    [Fact]
    public void Given_the_built_in_template_Then_it_names_no_machine_person_or_path()
    {
        // When / Then
        var t = GroupTemplates.DefaultRules;
        Assert.Contains("{group}", t);
        Assert.DoesNotContain("/Users/", t);
        Assert.DoesNotContain("Michael", t);
        Assert.Contains("message_agent", t);
    }

    [Fact]
    public void Given_a_blank_custom_template_When_the_defaults_resolve_it_Then_the_built_in_one_is_used()
    {
        Assert.Equal(GroupTemplates.DefaultRules, new CollabDefaults { RulesTemplate = "  \n" }.Template);
        Assert.Equal("mine", new CollabDefaults { RulesTemplate = "mine" }.Template);
    }

    [Fact]
    public void Given_the_defaults_When_the_new_group_options_are_made_Then_they_carry_handoff_and_the_approval_list()
    {
        // When
        var o = new CollabDefaults { Handoff = true, MaxExchanges = "5", NeedsApproval = "merge, push ,, release" }.NewOptions();

        // Then
        Assert.True(o.Handoff);
        Assert.Equal(5, o.MaxExchanges);
        Assert.Equal(["merge", "push", "release"], o.NeedsApproval);
        Assert.Null(o.Leader);
    }

    [Fact]
    public void Given_a_bad_max_exchanges_default_When_the_options_are_made_Then_it_is_blank()
    {
        Assert.Null(new CollabDefaults { MaxExchanges = "lots" }.NewOptions().MaxExchanges);
    }

    [Fact]
    public void Given_the_default_pattern_When_a_name_is_made_Then_it_is_group_dash_machine()
    {
        Assert.Equal("studio-laptop", new CollabDefaults().AgentName("Studio", "Laptop"));
    }

    [Fact]
    public void Given_a_custom_pattern_When_a_name_is_made_Then_the_placeholders_are_slugged_into_it()
    {
        Assert.Equal("bot-laptop-studio", new CollabDefaults { AgentNamePattern = "bot-{machine}-{group}" }.AgentName("Studio", "Laptop"));
    }

    [Fact]
    public void Given_a_blank_pattern_When_a_name_is_made_Then_the_default_pattern_applies()
    {
        Assert.Equal("studio-laptop", new CollabDefaults { AgentNamePattern = " " }.AgentName("Studio", "Laptop"));
    }

    [Fact]
    public void Given_the_default_identity_When_filled_Then_it_names_the_group_and_machine()
    {
        Assert.Equal("You are a member of the “Studio” collaboration group, working on Laptop.", new CollabDefaults().IdentityLine("Studio", "Laptop"));
    }

    [Fact]
    public void Given_a_custom_identity_When_a_new_agents_instructions_are_made_Then_it_leads_the_block()
    {
        // When
        var soul = GroupMembership.Soul("Studio", "studio", "Laptop", "rules", "Hi from {group} on {machine}.");

        // Then
        Assert.Equal("Hi from Studio on Laptop.\n\n<!-- collab-group:studio -->\nrules\n<!-- /collab-group:studio -->\n", soul);
    }

    [Theory]
    [InlineData(CloneDefault.SameMachineMember, "mem")]
    [InlineData(CloneDefault.DefaultAgent, "default")]
    [InlineData(CloneDefault.Blank, "")]
    public void Given_a_member_on_the_machine_When_the_clone_source_is_chosen_Then_the_policy_decides(CloneDefault policy, string expected)
    {
        // When
        var source = GroupMembership.CloneSource([("h", "mem")], "h", ["default", "mem"], policy);

        // Then
        Assert.Equal(expected, source);
    }

    [Fact]
    public void Given_no_member_on_the_machine_When_same_machine_policy_Then_default_is_used()
    {
        Assert.Equal("default", GroupMembership.CloneSource([], "h", ["default"], CloneDefault.SameMachineMember));
    }

    [Fact]
    public void Given_a_name_goal_repo_When_a_new_group_file_is_made_Then_it_parses_with_no_members_and_the_defaults()
    {
        // When
        var text = GroupTemplates.NewFile("Studio", "Ship it", "acme/studio", "Rules for {group}.", new GroupOptions(null, true, null, ["merge"]));

        // Then
        var group = GroupFileParser.Parse(text, "studio.md").Group!;
        Assert.Equal(("Studio", "Ship it", "acme/studio"), (group.Name, group.Goal, group.Repo));
        Assert.Empty(group.Members);
        Assert.True(group.Options.Handoff);
        Assert.Contains("Rules for Studio.", GroupMembership.Rules(group.Body));
        Assert.Contains("<!-- collab-options -->", GroupMembership.Rules(group.Body));
        Assert.Contains("## Board", group.Body);
    }

    [Fact]
    public void Given_a_folder_When_a_group_is_created_Then_slug_dot_md_is_written_and_reads_back()
    {
        // Given
        var dir = Directory.CreateTempSubdirectory().FullName;

        // When
        var made = GroupTemplates.Create(dir, "My Studio!", "g", "", new CollabDefaults());

        // Then
        Assert.Null(made.Error);
        Assert.Equal("my-studio", made.Key);
        Assert.True(File.Exists(Path.Combine(dir, "my-studio.md")));
        Assert.Equal("My Studio!", GroupFileParser.Parse(File.ReadAllText(made.Path!), "my-studio.md").Group!.Name);
    }

    [Fact]
    public void Given_a_file_of_that_name_When_a_group_is_created_Then_it_is_refused_and_the_file_is_untouched()
    {
        // Given
        var dir = Directory.CreateTempSubdirectory().FullName;
        File.WriteAllText(Path.Combine(dir, "studio.md"), "mine");

        // When
        var made = GroupTemplates.Create(dir, "Studio", "", "", new CollabDefaults());

        // Then
        Assert.Contains("already exists", made.Error);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(dir, "studio.md")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("!!!")]
    public void Given_a_name_with_no_usable_letters_When_a_group_is_created_Then_it_is_refused(string name)
    {
        Assert.NotNull(GroupTemplates.Create(Directory.CreateTempSubdirectory().FullName, name, "", "", new CollabDefaults()).Error);
    }

    [Fact]
    public void Given_no_folder_or_a_missing_one_When_a_group_is_created_Then_it_says_so()
    {
        Assert.NotNull(GroupTemplates.Create(null, "S", "", "", new CollabDefaults()).Error);
        Assert.NotNull(GroupTemplates.Create("/nonexistent-collab-folder", "S", "", "", new CollabDefaults()).Error);
    }

    [Fact]
    public void Given_the_leader_policy_first_member_Then_only_that_policy_asks_for_a_leader()
    {
        Assert.True(new CollabDefaults { Leader = LeaderPolicy.FirstMember }.LeaderIfFirst);
        Assert.False(new CollabDefaults().LeaderIfFirst);
    }

    [Fact]
    public void Given_the_defaults_When_saved_in_the_layout_Then_they_come_back_and_start_as_documented()
    {
        // Given
        var path = Path.Combine(Directory.CreateTempSubdirectory().FullName, "layout.json");
        var store = new ShellLayoutStore(path);
        Assert.Equal(PeerBindMode.Tailscale, store.Layout.Collab.PeerBind);
        Assert.False(store.Layout.Collab.RestartAuto);
        Assert.True(store.Layout.Collab.AddRulesToExisting);
        Assert.Equal("{group}-{machine}", store.Layout.Collab.AgentNamePattern);

        // When
        store.Update(l => l with { Collab = l.Collab with { PeerBind = PeerBindMode.AllNetworks, RulesTemplate = "T {group}", Leader = LeaderPolicy.FirstMember } });
        var again = new ShellLayoutStore(path).Layout.Collab;

        // Then
        Assert.Equal(PeerBindMode.AllNetworks, again.PeerBind);
        Assert.Equal("T {group}", again.RulesTemplate);
        Assert.Equal(LeaderPolicy.FirstMember, again.Leader);
    }
}
