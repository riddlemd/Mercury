using Mercury.Core.Groups;
using Xunit;

namespace Mercury.Tests;

public class GroupsLoadStateTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 23, 15, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan GiveUp = TimeSpan.FromSeconds(90);

    [Fact]
    public void Given_Mercury_just_started_When_no_read_has_finished_Then_groups_are_loading()
    {
        // Given
        var state = new GroupsLoadState(Start, GiveUp);

        // When
        var loading = state.Loading(Start.AddSeconds(5), anyGroups: false);

        // Then
        Assert.True(loading);
    }

    [Fact]
    public void Given_a_read_finished_with_a_machine_online_When_asked_Then_groups_are_not_loading()
    {
        // Given
        var state = new GroupsLoadState(Start, GiveUp);

        // When
        var flipped = state.ReadFinished(anyMachineOnline: true);

        // Then
        Assert.True(flipped);
        Assert.False(state.Loading(Start.AddSeconds(5), anyGroups: false));
    }

    [Fact]
    public void Given_a_read_finished_with_no_machine_online_When_asked_Then_groups_are_still_loading()
    {
        // Given
        var state = new GroupsLoadState(Start, GiveUp);

        // When
        var flipped = state.ReadFinished(anyMachineOnline: false);

        // Then
        Assert.False(flipped);
        Assert.True(state.Loading(Start.AddSeconds(5), anyGroups: false));
    }

    [Fact]
    public void Given_groups_already_shown_When_no_read_has_finished_Then_groups_are_not_loading()
    {
        // Given
        var state = new GroupsLoadState(Start, GiveUp);

        // When
        var loading = state.Loading(Start.AddSeconds(5), anyGroups: true);

        // Then
        Assert.False(loading);
    }

    [Fact]
    public void Given_no_machine_came_online_When_the_give_up_time_passes_Then_groups_are_not_loading()
    {
        // Given
        var state = new GroupsLoadState(Start, GiveUp);

        // When
        var justBefore = state.Loading(Start + GiveUp - TimeSpan.FromSeconds(1), anyGroups: false);
        var atGiveUp = state.Loading(Start + GiveUp, anyGroups: false);

        // Then
        Assert.True(justBefore);
        Assert.False(atGiveUp);
    }

    [Fact]
    public void Given_a_read_already_counted_When_another_finishes_Then_it_does_not_flip_again()
    {
        // Given
        var state = new GroupsLoadState(Start, GiveUp);
        state.ReadFinished(anyMachineOnline: true);

        // When
        var flipped = state.ReadFinished(anyMachineOnline: true);

        // Then
        Assert.False(flipped);
    }
}
