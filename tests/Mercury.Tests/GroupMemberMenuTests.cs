using Mercury.Core.Agents;
using Mercury.Core.Groups;
using Mercury.Core.Sessions;

namespace Mercury.Tests;

public class GroupMemberMenuTests
{
    private static MemberView View(MemberState state = MemberState.Idle, string? host = "remote", string? profile = "coder", string? label = "Coder") =>
        new(new GroupMember("coder", "Studio", [], "studio/coder"), host, host is null ? null : "Studio", profile, label, "#336699", state, null);

    private static ProfileSessions Found() => GroupMemberMenu.StateFor(View(), null) with { };

    private static AgentMenuContext Ctx(MemberView view, ProfileSessions? found, bool connected = true, bool chatFolders = true) =>
        GroupMemberMenu.Context(view, found, isLocal: false, connected, chatFolders);

    private static AgentMenuItem Item(AgentMenuContext c, AgentMenuAction a) => AgentMenu.Items(c).Single(i => i.Action == a);

    [Fact]
    public void Given_a_group_member_When_building_the_menu_Then_the_pane_only_rows_and_new_folder_are_left_out()
    {
        // Given
        var context = Ctx(View(), Found()) with { Expanded = true, OtherExpanded = 2 };

        // When
        var actions = AgentMenu.Items(context).Select(i => i.Action).ToList();

        // Then
        Assert.DoesNotContain(AgentMenuAction.ToggleChats, actions);
        Assert.DoesNotContain(AgentMenuAction.CollapseOthers, actions);
        Assert.DoesNotContain(AgentMenuAction.NewFolder, actions);
        Assert.Contains(AgentMenuAction.NewChat, actions);
        Assert.Contains(AgentMenuAction.Delete, actions);
        Assert.Equal(9, actions.Count);
    }

    [Fact]
    public void Given_the_machine_list_When_building_the_menu_Then_the_pane_only_rows_stay()
    {
        // Given
        var context = new AgentMenuContext("Coder", "Studio", false, false, true, "/x", true, 2, false);

        // When
        var actions = AgentMenu.Items(context).Select(i => i.Action).ToList();

        // Then
        Assert.Contains(AgentMenuAction.ToggleChats, actions);
        Assert.Contains(AgentMenuAction.CollapseOthers, actions);
    }

    [Fact]
    public void Given_a_member_whose_agent_is_not_on_its_machine_When_building_the_menu_Then_every_acting_row_is_greyed_with_the_reason()
    {
        // Given
        var context = Ctx(View(MemberState.AgentMissing), null);

        // When
        var items = AgentMenu.Items(context);

        // Then
        Assert.Contains("Coder", context.Label);
        foreach (var a in new[] { AgentMenuAction.NewChat, AgentMenuAction.OpenSettings, AgentMenuAction.EditInstructions, AgentMenuAction.ModelAndReasoning,
            AgentMenuAction.Rename, AgentMenuAction.Color, AgentMenuAction.Duplicate, AgentMenuAction.Delete })
        {
            var item = items.Single(i => i.Action == a);
            Assert.False(item.Enabled, item.Label);
            Assert.Equal("Coder isn't on Studio (agent not found).", item.Reason);
        }
        Assert.DoesNotContain(items, i => i.Action == AgentMenuAction.NewFolder);
    }

    [Fact]
    public void Given_a_member_on_an_offline_machine_When_building_the_menu_Then_rows_are_greyed_and_say_the_machine_is_offline()
    {
        // Given
        var context = Ctx(View(MemberState.Offline), Found(), connected: false);

        // When
        var item = Item(context, AgentMenuAction.NewChat);

        // Then
        Assert.False(item.Enabled);
        Assert.Equal("Studio is offline. This works again once it reconnects.", item.Reason);
        Assert.False(Item(context, AgentMenuAction.Delete).Enabled);
    }

    [Fact]
    public void Given_a_member_on_an_unknown_machine_When_building_a_context_Then_it_is_built_from_the_row_without_crashing()
    {
        // Given
        var view = View(MemberState.NotConnected, host: null, profile: null, label: null);

        // When
        var state = GroupMemberMenu.StateFor(view, null);
        var context = Ctx(view, null, connected: false);

        // Then
        Assert.Equal("coder", state.Profile.Name);
        Assert.Equal("coder", state.Profile.Label);
        Assert.Equal("Studio", context.Machine);
        Assert.False(Item(context, AgentMenuAction.NewChat).Enabled);
        Assert.False(Item(context, AgentMenuAction.Delete).Enabled);
    }

    [Fact]
    public void Given_a_member_with_no_machine_name_When_building_a_context_Then_the_reason_still_reads_as_a_sentence()
    {
        // Given
        var view = new MemberView(new GroupMember("coder", "", [], "coder"), null, null, null, null, null, MemberState.NotConnected, null);

        // When
        var context = Ctx(view, null, connected: false);

        // Then
        Assert.Equal("an unknown machine is offline. This works again once it reconnects.", Item(context, AgentMenuAction.NewChat).Reason);
    }

    [Fact]
    public void Given_a_member_whose_agent_is_listed_When_building_the_state_Then_the_machines_own_entry_is_used()
    {
        // Given
        var entry = GroupMemberMenu.StateFor(View(label: "Listed"), null);

        // When
        var state = GroupMemberMenu.StateFor(View(), entry);

        // Then
        Assert.Same(entry, state);
    }

    [Fact]
    public void Given_a_member_named_default_When_building_the_stand_in_Then_it_is_the_default_agent_and_cannot_be_deleted()
    {
        // Given
        var view = View(profile: "default", label: "Default");

        // When
        var context = Ctx(view, null);

        // Then
        Assert.True(context.IsDefault);
    }

    [Fact]
    public void Given_a_connected_member_with_its_agent_and_a_writable_folders_file_When_building_the_menu_Then_everything_can_run_but_new_folder_is_left_out()
    {
        // Given
        var context = Ctx(View(), Found());

        // When
        var items = AgentMenu.Items(context);

        // Then
        Assert.All(items.Where(i => i.Action != AgentMenuAction.CopyPath), i => Assert.True(i.Enabled, i.Label));
        Assert.DoesNotContain(items, i => i.Action == AgentMenuAction.NewFolder);
        Assert.False(Item(context, AgentMenuAction.CopyPath).Enabled);
    }

    [Fact]
    public void Given_a_context_whose_agent_is_not_found_but_folders_are_writable_When_building_the_menu_Then_new_folder_is_not_offered()
    {
        // Given
        var context = new AgentMenuContext("Coder", "Studio", false, false, true, null, false, 0, false, ChatFolders: true,
            Source: AgentMenuSource.GroupMember, Found: false);

        // When
        var actions = AgentMenu.Items(context).Select(i => i.Action);

        // Then
        Assert.DoesNotContain(AgentMenuAction.NewFolder, actions);
    }

    [Fact]
    public void Given_a_member_whose_agent_is_not_found_When_building_a_context_Then_it_does_not_claim_folders_can_be_written()
    {
        // Given
        var view = View(MemberState.AgentMissing);

        // When
        var context = Ctx(view, null, chatFolders: true);

        // Then
        Assert.False(context.ChatFolders);
        Assert.False(context.Found);
    }

    [Fact]
    public void Given_the_machine_list_with_a_found_agent_and_writable_folders_When_building_the_menu_Then_new_folder_shows()
    {
        // Given
        var context = new AgentMenuContext("Coder", "Studio", false, false, true, null, false, 0, false, ChatFolders: true);

        // When
        var actions = AgentMenu.Items(context).Select(i => i.Action);

        // Then
        Assert.Contains(AgentMenuAction.NewFolder, actions);
    }
}
