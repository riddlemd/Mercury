using Mercury.Core.Shell;

namespace Mercury.Tests;

public class ManualOrderTests
{
    private static IReadOnlyList<string> Apply(string[] items, params string[] order) => ManualOrder.Apply(items, x => x, order);

    [Fact]
    public void Given_no_saved_order_When_applied_Then_the_natural_order_stands()
    {
        // Given / When / Then
        Assert.Equal(["a", "b", "c"], Apply(["a", "b", "c"]));
    }

    [Fact]
    public void Given_a_saved_order_When_applied_Then_known_items_follow_it()
    {
        // Given / When / Then
        Assert.Equal(["c", "a", "b"], Apply(["a", "b", "c"], "c", "a", "b"));
    }

    [Fact]
    public void Given_a_new_item_ahead_of_every_known_one_When_applied_Then_it_stays_on_top()
    {
        // Given: "n" is newer than anything the order knows (recency puts it first)
        // When / Then
        Assert.Equal(["n", "b", "a"], Apply(["n", "a", "b"], "b", "a"));
    }

    [Fact]
    public void Given_an_older_page_that_just_loaded_When_applied_Then_it_goes_below_the_hand_picked_items()
    {
        // Given: "x" and "y" come after the known ones in recency
        // When / Then
        Assert.Equal(["b", "a", "x", "y"], Apply(["a", "b", "x", "y"], "b", "a"));
    }

    [Fact]
    public void Given_an_unknown_item_between_known_ones_When_applied_Then_it_goes_below_them()
    {
        // Given / When / Then
        Assert.Equal(["c", "a", "m"], Apply(["a", "m", "c"], "c", "a"));
    }

    [Fact]
    public void Given_an_order_naming_items_that_are_gone_When_applied_Then_they_are_ignored()
    {
        // Given / When / Then
        Assert.Equal(["b", "a"], Apply(["a", "b"], "gone", "b", "a"));
    }

    [Fact]
    public void Given_an_order_that_knows_none_of_the_items_When_applied_Then_the_natural_order_stands()
    {
        // Given / When / Then
        Assert.Equal(["a", "b"], Apply(["a", "b"], "x", "y"));
    }

    [Fact]
    public void Given_duplicates_in_the_items_or_the_order_When_applied_Then_each_item_shows_once()
    {
        // Given / When / Then
        Assert.Equal(["b", "a"], Apply(["a", "b", "a"], "b", "b", "a"));
    }

    [Fact]
    public void Given_a_layout_When_an_order_is_saved_Then_only_that_list_has_it_without_duplicates()
    {
        // Given
        var layout = new ShellLayout();

        // When
        var saved = layout.WithOrder(ShellLayout.ProfilesList("studio"), ["b", "a", "b"]);

        // Then
        Assert.Equal(["b", "a"], saved.OrderOf("profiles:studio"));
        Assert.Empty(saved.OrderOf(ShellLayout.ProfilesList("local")));
        Assert.Empty(layout.OrderOf("profiles:studio"));
        Assert.Equal("chats:studio/default", ShellLayout.ChatsList("studio", "default"));
    }

    [Fact]
    public void Given_saved_orders_When_the_app_restarts_Then_they_come_back()
    {
        // Given
        var path = Path.Combine(Path.GetTempPath(), $"mercury-layout-{Guid.NewGuid():N}.json");
        try
        {
            new ShellLayoutStore(path).Update(l => l.WithOrder(ShellLayout.DevicesList, ["studio", "local"]));

            // When
            var reloaded = new ShellLayoutStore(path);

            // Then
            Assert.Equal(["studio", "local"], reloaded.Layout.OrderOf(ShellLayout.DevicesList));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
