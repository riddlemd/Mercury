using Mercury.Core.Groups;
using Mercury.Core.Shell;

namespace Mercury.Tests;

public class GroupRowTests
{
    private static MemberView View(string profile, string machine, MemberState state, string? agent = "Scribe", string? host = "Laptop", string reach = "")
        => new(new GroupMember(profile, machine, [], reach), host is null ? null : "h1", host, profile, agent, "red", state, null);

    // ---- the member row ----

    [Fact]
    public void Given_a_resolved_member_When_shown_Then_the_name_is_the_agent_and_the_machine_is_the_host()
    {
        // Given
        var row = new GroupMemberRow(View("scribe", "laptop.local", MemberState.Idle));

        // When / Then
        Assert.Equal("Scribe", row.Name);
        Assert.Equal("Laptop", row.Machine);
    }

    [Fact]
    public void Given_an_unresolved_member_When_shown_Then_the_name_is_the_profile_and_the_machine_is_the_file_s()
    {
        // Given
        var row = new GroupMemberRow(View("coder", "studio", MemberState.NotConnected, agent: null, host: null));

        // When / Then
        Assert.Equal("coder", row.Name);
        Assert.Equal("studio", row.Machine);
    }

    [Fact]
    public void Given_a_member_with_no_profile_and_no_agent_When_shown_Then_the_name_falls_back_to_its_reach()
    {
        // Given
        var row = new GroupMemberRow(View("", "studio", MemberState.NotConnected, agent: " ", host: null, reach: "studio/coder"));

        // When / Then
        Assert.Equal("studio/coder", row.Name);
    }

    [Fact]
    public void Given_no_machine_anywhere_When_shown_Then_the_second_line_says_it_is_unknown()
    {
        // Given
        var row = new GroupMemberRow(View("coder", " ", MemberState.NotConnected, agent: null, host: null));

        // When / Then
        Assert.Equal("Unknown machine", row.Machine);
    }

    [Theory]
    [InlineData(MemberState.Idle, "", false, "online")]
    [InlineData(MemberState.Working, "Working", false, "working")]
    [InlineData(MemberState.Offline, "Offline", true, "offline")]
    [InlineData(MemberState.NotConnected, "Offline", true, "offline")]
    [InlineData(MemberState.AgentMissing, "Offline", true, "offline")]
    [InlineData(MemberState.PluginMissing, "Offline", true, "offline")]
    public void Given_a_member_state_When_shown_Then_the_word_dimming_and_dot_follow_it(MemberState state, string word, bool dimmed, string dot)
    {
        // Given
        var row = new GroupMemberRow(View("scribe", "laptop", state));

        // When / Then
        Assert.Equal(word, row.StateWord);
        Assert.Equal(dimmed, row.Dimmed);
        Assert.Equal(dot, row.Dot);
    }

    [Fact]
    public void Given_a_member_When_described_Then_tooltip_and_label_read_agent_on_machine_and_state()
    {
        // Given
        var row = new GroupMemberRow(View("scribe", "laptop", MemberState.Offline));

        // When / Then
        Assert.Equal("Scribe on Laptop · Laptop is offline", row.Tooltip);
        Assert.Equal(row.Tooltip, row.Label);
    }

    [Theory]
    [InlineData(MemberState.Idle, true)]
    [InlineData(MemberState.Working, true)]
    [InlineData(MemberState.Offline, false)]
    [InlineData(MemberState.NotConnected, false)]
    [InlineData(MemberState.AgentMissing, false)]
    [InlineData(MemberState.PluginMissing, false)]
    public void Given_a_member_When_clicked_Then_only_a_connected_agent_can_open_its_chat(MemberState state, bool opens)
    {
        // Given
        var row = new GroupMemberRow(View("scribe", "laptop", state));

        // When / Then
        Assert.Equal(opens, row.CanOpen);
    }

    [Fact]
    public void Given_an_online_view_missing_its_machine_or_profile_When_clicked_Then_nothing_opens()
    {
        // Given
        var online = View("scribe", "laptop", MemberState.Idle);

        // When / Then
        Assert.False(new GroupMemberRow(online with { HostId = null }).CanOpen);
        Assert.False(new GroupMemberRow(online with { ProfileName = null }).CanOpen);
    }

    [Fact]
    public void Given_a_member_that_cannot_open_When_clicked_Then_the_note_names_it_in_one_line()
    {
        // Given
        var row = new GroupMemberRow(View("coder", "studio", MemberState.NotConnected, agent: null, host: null));

        // When / Then
        Assert.Equal("coder isn't connected, so its chat can't open.", row.CannotOpenNote);
    }

    // ---- open and closed ----

    [Fact]
    public void Given_a_fresh_layout_When_asking_if_a_group_is_open_Then_it_is_closed()
    {
        Assert.False(new ShellLayout().IsGroupOpen("g1"));
    }

    [Fact]
    public void Given_a_group_When_opened_and_closed_Then_the_choice_is_kept_for_that_group_only()
    {
        // Given
        var layout = new ShellLayout().WithGroupOpen("g1", true);

        // When / Then
        Assert.True(layout.IsGroupOpen("g1"));
        Assert.False(layout.IsGroupOpen("g2"));
        Assert.False(layout.WithGroupOpen("g1", false).IsGroupOpen("g1"));
    }

    [Fact]
    public void Given_a_group_opened_When_a_folder_with_the_same_text_is_asked_Then_folders_are_unaffected()
    {
        // Given
        var layout = new ShellLayout().WithGroupOpen("f1", true);

        // When / Then
        Assert.True(layout.IsFolderOpen("local", "f1"));
        Assert.False(new ShellLayout().WithFolderOpen("local", "f1", false).IsFolderOpen("local", "f1"));
        Assert.False(new ShellLayout().WithFolderOpen("group", "f1", true).IsGroupOpen("f1"));
        Assert.False(new ShellLayout().WithFolderOpen("local", "f1", true).IsGroupOpen("f1"));
    }

    // ---- search ----

    [Fact]
    public void Given_no_filter_When_searched_Then_the_group_shows_with_every_member_and_is_not_forced_open()
    {
        // Given
        MemberView[] members = [View("scribe", "laptop", MemberState.Idle), View("coder", "studio", MemberState.Idle, agent: "Coder")];

        // When
        var result = GroupSearch.Of("Docs", members, "");

        // Then
        Assert.True(result.Shown);
        Assert.False(result.ForceOpen);
        Assert.Equal(2, result.Members.Count);
    }

    [Fact]
    public void Given_a_filter_matching_a_member_When_searched_Then_the_group_is_open_with_only_matching_members()
    {
        // Given
        MemberView[] members = [View("scribe", "laptop", MemberState.Idle), View("coder", "studio", MemberState.Idle, agent: "Coder", host: "Studio")];

        // When
        var result = GroupSearch.Of("Docs", members, "cod");

        // Then
        Assert.True(result.Shown);
        Assert.True(result.ForceOpen);
        Assert.Equal("Coder", Assert.Single(result.Members).AgentLabel);
    }

    [Fact]
    public void Given_a_filter_matching_the_group_name_When_searched_Then_it_shows_all_members_and_keeps_its_own_open_state()
    {
        // Given
        MemberView[] members = [View("scribe", "laptop", MemberState.Idle), View("coder", "studio", MemberState.Idle, agent: "Coder")];

        // When
        var result = GroupSearch.Of("Docs", members, "doc");

        // Then
        Assert.True(result.Shown);
        Assert.False(result.ForceOpen);
        Assert.Equal(2, result.Members.Count);
    }

    [Fact]
    public void Given_text_found_in_only_one_of_name_machine_or_reach_When_searched_Then_that_member_is_listed()
    {
        // Given
        MemberView[] members =
        [
            View("p1", "m1", MemberState.Idle, agent: "Alpha", host: "Hangar", reach: "x/y"),
            View("p2", "m2", MemberState.Idle, agent: "Beta", host: "Dock", reach: "q/needle"),
            View("p3", "m3", MemberState.Idle, agent: "Gamma", host: "Pier", reach: "r/s"),
        ];

        // When / Then
        Assert.Equal("Alpha", Assert.Single(GroupSearch.Of("Docs", members, "alph").Members).AgentLabel);
        Assert.Equal("Alpha", Assert.Single(GroupSearch.Of("Docs", members, "hangar").Members).AgentLabel);
        Assert.Equal("Beta", Assert.Single(GroupSearch.Of("Docs", members, "needle").Members).AgentLabel);
    }

    [Fact]
    public void Given_a_filter_matching_a_member_s_machine_When_searched_Then_that_member_is_listed()
    {
        // Given
        MemberView[] members = [View("scribe", "laptop", MemberState.Idle), View("coder", "studio", MemberState.Idle, agent: "Coder", host: "Studio")];

        // When
        var result = GroupSearch.Of("Docs", members, "STUD");

        // Then
        Assert.Equal("Coder", Assert.Single(result.Members).AgentLabel);
    }

    [Fact]
    public void Given_a_filter_matching_nothing_When_searched_Then_the_group_is_hidden()
    {
        // Given
        MemberView[] members = [View("scribe", "laptop", MemberState.Idle)];

        // When
        var result = GroupSearch.Of("Docs", members, "zzz");

        // Then
        Assert.False(result.Shown);
        Assert.Empty(result.Members);
    }
}
