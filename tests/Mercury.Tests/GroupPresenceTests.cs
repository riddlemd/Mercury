using Mercury.Core.Groups;
using Mercury.Core.Sessions;

namespace Mercury.Tests;

public class GroupPresenceTests
{
    private static MemberView View(string profile, MemberState state)
    {
        BotChatInfo? none = null;
        return new MemberView(new GroupMember(profile, "Tower", [], $"tower/{profile}"), "g1", "Tower", profile, profile, "red", state, none);
    }

    [Fact]
    public void Given_idle_working_and_unreachable_members_When_counted_Then_idle_and_working_count_as_online_out_of_all()
    {
        // Given
        MemberView[] members =
        [
            View("scribe", MemberState.Idle),
            View("coder", MemberState.Working),
            View("writer", MemberState.Offline),
            View("tester", MemberState.NotConnected),
            View("lost", MemberState.AgentMissing),
        ];

        // When
        var presence = GroupPresence.Of(members);

        // Then
        Assert.Equal(2, presence.Online);
        Assert.Equal(1, presence.Working);
        Assert.Equal(5, presence.Total);
        Assert.Equal("2/5", presence.Label);
        Assert.Equal("2 of 5 members online, 1 working", presence.Description);
    }

    [Fact]
    public void Given_a_one_member_group_When_described_Then_the_phrase_is_singular()
    {
        // When
        var presence = GroupPresence.Of([View("scribe", MemberState.Idle)]);

        // Then
        Assert.Equal("1/1", presence.Label);
        Assert.Equal("1 of 1 member online", presence.Description);
        Assert.Equal(0, presence.Working);
    }

    [Fact]
    public void Given_nobody_is_working_When_described_Then_the_phrase_leaves_working_out()
    {
        // When
        var presence = GroupPresence.Of([View("scribe", MemberState.Idle), View("coder", MemberState.Offline)]);

        // Then
        Assert.Equal(0, presence.Working);
        Assert.Equal("1 of 2 members online", presence.Description);
    }

    [Fact]
    public void Given_no_member_is_online_When_counted_Then_none_is_flagged_and_any_is_not()
    {
        // When
        var none = GroupPresence.Of([View("scribe", MemberState.Offline), View("coder", MemberState.PluginMissing)]);
        var some = GroupPresence.Of([View("scribe", MemberState.Offline), View("coder", MemberState.Idle)]);

        // Then
        Assert.Equal("0/2", none.Label);
        Assert.False(none.AnyOnline);
        Assert.True(some.AnyOnline);
    }
}
