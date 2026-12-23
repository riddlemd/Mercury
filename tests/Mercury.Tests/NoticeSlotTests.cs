using Mercury.Core;
using Xunit;

namespace Mercury.Tests;

public sealed class NoticeSlotTests
{
    [Fact]
    public void Given_a_shown_notice_When_its_own_timer_expires_Then_it_clears()
    {
        // Given
        var slot = new NoticeSlot<(string Text, bool Failed)>();
        var ticket = slot.Show(("Saved", false));
        // When
        var cleared = slot.Expire(ticket);
        // Then
        Assert.True(cleared);
        Assert.Null(slot.Current);
    }

    [Fact]
    public void Given_a_newer_notice_When_the_older_timer_expires_Then_the_newer_one_stays()
    {
        // Given
        var slot = new NoticeSlot<(string Text, bool Failed)>();
        var older = slot.Show(("First", false));
        slot.Show(("Second", true));
        // When
        var cleared = slot.Expire(older);
        // Then
        Assert.False(cleared);
        Assert.Equal(("Second", true), slot.Current);
    }

    [Fact]
    public void Given_two_notices_When_the_newer_timer_expires_Then_it_clears()
    {
        // Given
        var slot = new NoticeSlot<(string Text, bool Failed)>();
        slot.Show(("First", false));
        var newer = slot.Show(("Second", true));
        // When
        var cleared = slot.Expire(newer);
        // Then
        Assert.True(cleared);
        Assert.Null(slot.Current);
    }

    [Fact]
    public void Given_the_same_text_shown_twice_When_the_first_timer_expires_Then_the_second_stays()
    {
        // Given
        var slot = new NoticeSlot<(string Text, bool Failed)>();
        var first = slot.Show(("Copied", false));
        slot.Show(("Copied", false));
        // When
        slot.Expire(first);
        // Then
        Assert.Equal(("Copied", false), slot.Current);
    }
}
