using Mercury.Core.Attention;

namespace Mercury.Tests;

public class DockAttentionTests
{
    private sealed class FakeDock
    {
        public List<string> Calls { get; } = [];
        public int NextId { get; set; } = 7;
        public int Bounce() { Calls.Add("bounce"); return NextId; }
        public void Cancel(int id) => Calls.Add($"cancel {id}");
    }

    [Fact]
    public void Given_no_bounce_When_flashed_on_Then_it_asks_for_a_bounce_that_lasts()
    {
        // Given
        var dock = new FakeDock();
        var attention = new DockAttention(dock.Bounce, dock.Cancel);

        // When
        attention.Flash(true);

        // Then
        Assert.Equal(["bounce"], dock.Calls);
    }

    [Fact]
    public void Given_a_bounce_When_flashed_on_again_Then_no_second_bounce_is_stacked()
    {
        // Given
        var dock = new FakeDock();
        var attention = new DockAttention(dock.Bounce, dock.Cancel);
        attention.Flash(true);

        // When
        attention.Flash(true);

        // Then
        Assert.Equal(["bounce"], dock.Calls);
    }

    [Fact]
    public void Given_a_bounce_When_flashed_off_Then_that_bounce_is_cancelled()
    {
        // Given
        var dock = new FakeDock();
        var attention = new DockAttention(dock.Bounce, dock.Cancel);
        attention.Flash(true);

        // When
        attention.Flash(false);

        // Then
        Assert.Equal(["bounce", "cancel 7"], dock.Calls);
    }

    [Fact]
    public void Given_a_cancelled_bounce_When_flashed_on_again_Then_it_bounces_again()
    {
        // Given
        var dock = new FakeDock();
        var attention = new DockAttention(dock.Bounce, dock.Cancel);
        attention.Flash(true);
        attention.Flash(false);

        // When
        attention.Flash(true);

        // Then
        Assert.Equal(["bounce", "cancel 7", "bounce"], dock.Calls);
    }

    [Fact]
    public void Given_the_app_was_already_active_When_flashed_off_Then_nothing_is_cancelled()
    {
        // Given
        var dock = new FakeDock { NextId = 0 };
        var attention = new DockAttention(dock.Bounce, dock.Cancel);
        attention.Flash(true);

        // When
        attention.Flash(false);

        // Then
        Assert.Equal(["bounce"], dock.Calls);
    }

    [Fact]
    public void Given_the_app_was_already_active_When_flashed_on_again_Then_it_tries_to_bounce_again()
    {
        // Given
        var dock = new FakeDock { NextId = 0 };
        var attention = new DockAttention(dock.Bounce, dock.Cancel);
        attention.Flash(true);

        // When
        attention.Flash(true);

        // Then
        Assert.Equal(["bounce", "bounce"], dock.Calls);
    }

    [Fact]
    public void Given_no_bounce_When_flashed_off_Then_nothing_is_cancelled()
    {
        // Given
        var dock = new FakeDock();
        var attention = new DockAttention(dock.Bounce, dock.Cancel);

        // When
        attention.Flash(false);

        // Then
        Assert.Empty(dock.Calls);
    }
}
