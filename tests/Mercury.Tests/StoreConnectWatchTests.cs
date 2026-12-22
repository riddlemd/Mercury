using Mercury.Core.Groups.Store;

namespace Mercury.Tests;

public class StoreConnectWatchTests
{
    [Fact]
    public void Given_no_machine_connected_yet_When_this_device_connects_Then_the_store_is_read()
    {
        // Given
        var watch = new StoreConnectWatch();
        watch.Update([]);

        // When
        var read = watch.Update(["local"]);

        // Then
        Assert.True(read);
    }

    [Fact]
    public void Given_a_connected_machine_When_other_changes_arrive_Then_the_store_is_not_read_again()
    {
        // Given
        var watch = new StoreConnectWatch();
        watch.Update(["local"]);

        // When
        var again = watch.Update(["local"]);

        // Then
        Assert.False(again);
    }

    [Fact]
    public void Given_a_machine_that_dropped_When_it_reconnects_Then_the_store_is_read()
    {
        // Given
        var watch = new StoreConnectWatch();
        watch.Update(["local", "remote-1"]);
        watch.Update(["local"]);

        // When
        var back = watch.Update(["local", "remote-1"]);

        // Then
        Assert.True(back);
    }

    [Fact]
    public void Given_two_machines_When_only_one_drops_Then_the_store_is_not_read()
    {
        // Given
        var watch = new StoreConnectWatch();
        watch.Update(["local", "remote-1"]);

        // When
        var dropped = watch.Update(["local"]);

        // Then
        Assert.False(dropped);
    }
}
