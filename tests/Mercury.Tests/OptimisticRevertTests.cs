using Mercury.Core.Agents;

namespace Mercury.Tests;

/// <summary>A refused change puts back only what it touched: other edits made while it was in flight stay.</summary>
public class OptimisticRevertTests
{
    private sealed record Item(string Name, bool Enabled);

    private sealed record Settings(string Mode, bool Memory, int Days);

    [Fact]
    public void Given_two_items_changed_When_the_first_is_refused_Then_only_the_first_goes_back()
    {
        // Given
        IReadOnlyList<Item> before = [new("a", false), new("b", false)];
        IReadOnlyList<Item> current = [new("a", true), new("b", true)];

        // When
        var result = OptimisticRevert.Item(current, before, i => i.Name == "a");

        // Then
        Assert.Equal([new Item("a", false), new Item("b", true)], result);
    }

    [Fact]
    public void Given_the_item_left_the_list_When_it_is_refused_Then_the_list_is_unchanged()
    {
        // Given
        IReadOnlyList<Item> before = [new("a", false), new("b", false)];
        IReadOnlyList<Item> current = [new("b", true)];

        // When
        var result = OptimisticRevert.Item(current, before, i => i.Name == "a");

        // Then
        Assert.Equal([new Item("b", true)], result);
    }

    [Fact]
    public void Given_the_list_was_cleared_When_an_item_is_refused_Then_the_earlier_list_comes_back()
    {
        // Given
        IReadOnlyList<Item> before = [new("a", false)];

        // When
        var result = OptimisticRevert.Item(null, before, i => i.Name == "a");

        // Then
        Assert.Equal(before, result);
    }

    [Fact]
    public void Given_two_fields_changed_When_the_first_is_refused_Then_only_the_first_goes_back()
    {
        // Given
        var before = new Settings("manual", false, 7);
        var applied = before with { Mode = "off" };
        var current = applied with { Memory = true };

        // When
        var result = OptimisticRevert.Fields(current, before, applied);

        // Then
        Assert.Equal(new Settings("manual", true, 7), result);
    }

    [Fact]
    public void Given_a_change_touching_two_fields_When_it_is_refused_Then_both_go_back()
    {
        // Given
        var before = new Settings("manual", false, 7);
        var applied = before with { Memory = true, Days = 30 };
        var current = applied with { Mode = "smart" };

        // When
        var result = OptimisticRevert.Fields(current, before, applied);

        // Then
        Assert.Equal(new Settings("smart", false, 7), result);
    }

    [Fact]
    public void Given_an_item_added_since_When_another_is_refused_Then_the_new_item_stays_and_the_other_goes_back()
    {
        // Given
        IReadOnlyList<Item> before = [new("a", false)];
        IReadOnlyList<Item> current = [new("a", true), new("c", true)];

        // When
        var result = OptimisticRevert.Item(current, before, i => i.Name == "a");

        // Then
        Assert.Equal([new Item("a", false), new Item("c", true)], result);
    }

    [Fact]
    public void Given_the_item_was_not_in_the_earlier_list_When_it_is_refused_Then_the_list_is_unchanged()
    {
        // Given
        IReadOnlyList<Item> before = [new("b", false)];
        IReadOnlyList<Item> current = [new("a", true), new("b", false)];

        // When
        var result = OptimisticRevert.Item(current, before, i => i.Name == "a");

        // Then
        Assert.Equal(current, result);
    }

    [Fact]
    public void Given_the_agents_real_settings_When_one_change_is_refused_Then_the_other_fields_keep_their_current_values()
    {
        // Given
        var before = new AgentSettings("m", null, null, "manual", false, false, null, [], []);
        var applied = before with { ApprovalMode = "off" };
        var current = applied with { MemoryEnabled = true, Workspace = "/w" };

        // When
        var result = OptimisticRevert.Fields(current, before, applied);

        // Then
        Assert.Equal(before with { MemoryEnabled = true, Workspace = "/w" }, result);
    }

    [Fact]
    public void Given_a_refused_change_When_its_fields_are_put_back_Then_the_current_record_itself_is_not_modified()
    {
        // Given
        var before = new Settings("manual", false, 7);
        var applied = before with { Mode = "off" };
        var current = applied with { Memory = true };

        // When
        OptimisticRevert.Fields(current, before, applied);

        // Then
        Assert.Equal(new Settings("off", true, 7), current);
    }
}
