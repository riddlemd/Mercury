using Mercury.Core.Groups;
using Mercury.Core.Shell;

namespace Mercury.Tests;

public class GroupOrderMenuTests
{
    private static readonly string[] Natural = ["alpha", "beta", "gamma"];

    private static IReadOnlyList<string> Apply(params string[] saved) => GroupOrder.Apply(Natural, k => k, saved);

    [Fact]
    public void Given_no_saved_order_When_applied_Then_the_natural_order_stays()
    {
        Assert.Equal(Natural, Apply());
    }

    [Fact]
    public void Given_a_saved_order_When_applied_Then_groups_follow_it()
    {
        Assert.Equal(["gamma", "alpha", "beta"], Apply("gamma", "alpha", "beta"));
    }

    [Fact]
    public void Given_a_group_not_in_the_saved_order_When_applied_Then_it_goes_to_the_end()
    {
        Assert.Equal(["gamma", "alpha", "beta"], Apply("gamma", "alpha"));
        Assert.Equal(["beta", "alpha", "gamma"], Apply("beta"));
    }

    [Fact]
    public void Given_a_saved_key_with_no_group_When_applied_Then_it_is_ignored()
    {
        Assert.Equal(["beta", "alpha", "gamma"], Apply("deleted", "beta"));
    }

    [Fact]
    public void Given_a_drag_result_When_saved_Then_the_layout_holds_exactly_those_keys_so_missing_ones_are_dropped()
    {
        // Given
        var layout = new ShellLayout().WithGroupOrder(["gone", "beta"]);

        // When
        var saved = layout.WithGroupOrder(["gamma", "alpha", "beta"]);

        // Then
        Assert.Equal(["gamma", "alpha", "beta"], saved.GroupOrder);
    }

    [Fact]
    public void Given_duplicate_keys_When_saved_Then_each_is_kept_once()
    {
        Assert.Equal(["a", "b"], new ShellLayout().WithGroupOrder(["a", "b", "a"]).GroupOrder);
    }

    [Fact]
    public void Given_a_saved_order_When_the_layout_is_stored_Then_it_survives_a_restart()
    {
        // Given
        var path = Path.Combine(Directory.CreateTempSubdirectory().FullName, "layout.json");

        // When
        new ShellLayoutStore(path).Update(l => l.WithGroupOrder(["b", "a"]));

        // Then
        Assert.Equal(["b", "a"], new ShellLayoutStore(path).Layout.GroupOrder);
    }

    [Fact]
    public void Given_a_list_When_a_group_moves_up_Then_it_trades_places_with_the_one_above()
    {
        Assert.Equal(["beta", "alpha", "gamma"], GroupOrder.Move(Natural, "beta", -1));
    }

    [Fact]
    public void Given_a_list_When_a_group_moves_down_Then_it_trades_places_with_the_one_below()
    {
        Assert.Equal(["alpha", "gamma", "beta"], GroupOrder.Move(Natural, "beta", 1));
    }

    [Fact]
    public void Given_the_first_group_When_moved_up_or_the_last_down_Then_the_list_is_unchanged()
    {
        Assert.Equal(Natural, GroupOrder.Move(Natural, "alpha", -1));
        Assert.Equal(Natural, GroupOrder.Move(Natural, "gamma", 1));
    }

    private static GroupMenuContext Ctx(bool readable = true, bool unlinked = false, bool up = true, bool down = true) => new(readable, unlinked, up, down);

    private static string[] Actions(GroupMenuContext c) => [.. GroupActions.Items(c).Select(i => i.Action.ToString())];

    [Fact]
    public void Given_a_readable_group_When_the_menu_is_made_Then_it_lists_open_settings_the_jumps_add_file_move_and_new_group_in_order()
    {
        Assert.Equal(
            ["Open", "Settings", "Members", "Connections", "Rules", "Options", "AddMember", "OpenFile", "Reveal", "MoveUp", "MoveDown", "NewGroup"],
            Actions(Ctx()));
    }

    [Fact]
    public void Given_connections_report_something_unlinked_When_the_menu_is_made_Then_link_machines_follows_add_member()
    {
        var actions = Actions(Ctx(unlinked: true));
        Assert.Equal("LinkMachines", actions[Array.IndexOf(actions, "AddMember") + 1]);
    }

    [Fact]
    public void Given_everything_linked_When_the_menu_is_made_Then_there_is_no_link_machines_item()
    {
        Assert.DoesNotContain("LinkMachines", Actions(Ctx(unlinked: false)));
    }

    [Fact]
    public void Given_a_file_that_cannot_be_read_When_the_menu_is_made_Then_only_open_the_file_move_and_new_group_remain()
    {
        Assert.Equal(["Open", "OpenFile", "Reveal", "MoveUp", "MoveDown", "NewGroup"], Actions(Ctx(readable: false, unlinked: true)));
    }

    [Fact]
    public void Given_the_first_row_When_the_menu_is_made_Then_move_up_is_shown_unavailable_with_a_reason()
    {
        // When
        var up = GroupActions.Items(Ctx(up: false)).Single(i => i.Action == GroupAction.MoveUp);
        var down = GroupActions.Items(Ctx(up: false)).Single(i => i.Action == GroupAction.MoveDown);

        // Then
        Assert.False(up.Enabled);
        Assert.NotNull(up.Reason);
        Assert.True(down.Enabled);
    }

    [Fact]
    public void Given_any_group_When_the_menu_is_made_Then_it_holds_nothing_destructive()
    {
        Assert.DoesNotContain(GroupActions.Items(Ctx(unlinked: true)), i => i.Label.Contains("Delete") || i.Label.Contains("Remove") || i.Label.Contains("Unlink"));
    }

    [Fact]
    public void Given_the_menu_When_listed_Then_separators_group_the_jumps_the_actions_the_file_and_the_order()
    {
        // When
        var groups = GroupActions.Items(Ctx(unlinked: true)).Select(i => i.Group).Distinct().ToList();

        // Then
        Assert.Equal(5, groups.Count);
        Assert.Equal(groups.Order(), groups);
    }
}
