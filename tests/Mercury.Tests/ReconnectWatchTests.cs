using Mercury.Core.Agents;
using Xunit;

namespace Mercury.Tests;

public sealed class ReconnectWatchTests
{
    [Fact]
    public void Given_a_machine_online_for_the_first_time_When_updating_Then_it_is_reported()
    {
        // Given
        var watch = new ReconnectWatch();
        // When
        var came = watch.Update([("a", true), ("b", false)]);
        // Then
        Assert.Equal(["a"], came);
    }

    [Fact]
    public void Given_a_machine_that_stays_online_When_updating_again_Then_it_is_not_reported()
    {
        // Given
        var watch = new ReconnectWatch();
        watch.Update([("a", true)]);
        // When
        var came = watch.Update([("a", true)]);
        // Then
        Assert.Empty(came);
    }

    [Fact]
    public void Given_a_machine_that_dropped_When_it_is_back_Then_it_is_reported_again()
    {
        // Given
        var watch = new ReconnectWatch();
        watch.Update([("a", true)]);
        watch.Update([("a", false)]);
        // When
        var came = watch.Update([("a", true)]);
        // Then
        Assert.Equal(["a"], came);
    }

    [Fact]
    public void Given_a_machine_gone_from_the_list_When_it_returns_Then_it_is_reported()
    {
        // Given
        var watch = new ReconnectWatch();
        watch.Update([("a", true)]);
        watch.Update([]);
        // When
        var came = watch.Update([("a", true)]);
        // Then
        Assert.Equal(["a"], came);
    }

    [Fact]
    public void Given_a_machine_that_is_offline_When_updating_Then_it_is_not_reported()
    {
        // Given
        var watch = new ReconnectWatch();
        // When
        var came = watch.Update([("a", false)]);
        // Then
        Assert.Empty(came);
    }
}
