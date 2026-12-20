using Mercury.Core.Sessions;
using Mercury.Core.Tabs;

namespace Mercury.Tests;

public class ChatOwnerTests
{
    private static readonly ProfileInfo[] Roster =
    [
        new("default", "/h", "Hermes", "hsl(10 60% 50%)", true, false),
        new("scout", "/h/scout", "Scout Bot", "teal", false, false),
        new("plain", "/h/plain", "", "", false, false),
    ];

    private static SessionRef Chat(string profile) => new(profile, "s1");

    [Fact]
    public void Given_a_chat_of_a_listed_agent_When_resolved_Then_name_colour_initial_and_machine_are_the_agents()
    {
        var owner = ChatOwner.Resolve(Chat("scout"), Roster, "Studio", true);

        Assert.NotNull(owner);
        Assert.Equal(("scout", "Scout Bot", "teal", "S", "Studio", true), (owner.Profile, owner.Label, owner.Color, owner.Initial, owner.MachineLabel, owner.IsRemote));
    }

    [Fact]
    public void Given_the_default_agent_When_resolved_Then_it_is_Hermes_with_its_own_orb()
    {
        var owner = ChatOwner.Resolve(Chat("default"), Roster, "This device", false);

        Assert.Equal(("Hermes", "H", "hsl(10 60% 50%)", false), (owner!.Label, owner.Initial, owner.Color, owner.IsRemote));
    }

    [Fact]
    public void Given_a_lowercase_label_When_resolved_Then_the_initial_is_uppercase()
    {
        var roster = new[] { new ProfileInfo("x", "/h", "ember", "red", false, false) };

        Assert.Equal("E", ChatOwner.Resolve(Chat("x"), roster, "m", false)!.Initial);
    }

    [Fact]
    public void Given_a_one_letter_label_When_resolved_Then_that_letter_is_the_initial()
    {
        var roster = new[] { new ProfileInfo("x", "/h", "z", "red", false, false) };

        Assert.Equal("Z", ChatOwner.Resolve(Chat("x"), roster, "m", false)!.Initial);
    }

    [Fact]
    public void Given_no_colour_and_no_label_When_resolved_Then_the_colour_falls_back_and_the_initial_is_a_question_mark()
    {
        var owner = ChatOwner.Resolve(Chat("plain"), Roster, "m", false)!;

        Assert.Equal(ProfileInfo.FallbackColor("plain"), owner.Color);
        Assert.Equal("?", owner.Initial);
    }

    [Fact]
    public void Given_an_unknown_profile_When_resolved_Then_there_is_no_owner_and_nothing_throws()
    {
        Assert.Null(ChatOwner.Resolve(Chat("ghost"), Roster, "m", false));
    }

    [Fact]
    public void Given_no_roster_yet_or_no_session_yet_When_resolved_Then_there_is_no_owner()
    {
        Assert.Null(ChatOwner.Resolve(Chat("scout"), null, "m", false));
        Assert.Null(ChatOwner.Resolve(Chat("scout"), [], "m", false));
        Assert.Null(ChatOwner.Resolve(null, Roster, "m", false));
    }

    [Fact]
    public void Given_a_machine_gone_offline_When_resolved_from_its_last_roster_Then_the_owner_is_still_known()
    {
        // The roster is the machine's last reported one; going offline doesn't clear it.
        var owner = ChatOwner.Resolve(new SessionRef("scout", "s1", "remote-1"), Roster, "Studio", true);

        Assert.Equal("Scout Bot", owner!.Label);
    }

    [Fact]
    public void Given_a_remote_chat_When_the_tooltip_is_built_Then_it_names_title_agent_and_machine()
    {
        var owner = ChatOwner.Resolve(Chat("scout"), Roster, "Studio", true);

        Assert.Equal("Fix the build — Scout Bot on Studio", ChatOwner.TabTooltip("Fix the build", owner));
    }

    [Fact]
    public void Given_a_local_chat_When_the_tooltip_is_built_Then_it_names_title_and_agent_only()
    {
        var owner = ChatOwner.Resolve(Chat("scout"), Roster, "This device", false);

        Assert.Equal("Fix the build — Scout Bot", ChatOwner.TabTooltip("Fix the build", owner));
    }

    [Fact]
    public void Given_a_Bot_Chat_When_the_tooltip_is_built_Then_it_keeps_the_agent_dot_Bot_Chat_wording()
    {
        var owner = ChatOwner.Resolve(Chat("scout"), Roster, "Studio", true);

        Assert.Equal("Scout Bot · Bot Chat", ChatOwner.TabTooltip("Bot Chat", owner));
    }

    [Fact]
    public void Given_no_owner_When_the_tooltip_is_built_Then_it_is_the_plain_title()
    {
        Assert.Equal("Fix the build", ChatOwner.TabTooltip("Fix the build", null));
        Assert.Equal("Bot Chat", ChatOwner.TabTooltip("Bot Chat", null));
    }
}
