using Mercury.Core.Library;

namespace Mercury.Tests;

public class ReadGateTests
{
    [Fact]
    public void Given_an_idle_key_When_started_Then_it_runs_and_the_gate_is_busy()
    {
        // Given
        var gate = new ReadGate();

        // When
        var started = gate.TryStart("a");

        // Then
        Assert.True(started);
        Assert.True(gate.Busy);
    }

    [Fact]
    public void Given_a_running_key_When_started_again_Then_it_does_not_run_and_finishing_asks_for_a_re_read()
    {
        // Given
        var gate = new ReadGate();
        gate.TryStart("a");

        // When
        var second = gate.TryStart("a");
        var again = gate.Finish("a");

        // Then
        Assert.False(second);
        Assert.True(again);
        Assert.False(gate.Busy);
    }

    [Fact]
    public void Given_a_running_key_with_no_second_request_When_finished_Then_no_re_read()
    {
        // Given
        var gate = new ReadGate();
        gate.TryStart("a");

        // When
        var again = gate.Finish("a");

        // Then
        Assert.False(again);
    }

    [Fact]
    public void Given_a_re_read_was_asked_for_When_the_next_run_finishes_Then_it_is_not_asked_for_twice()
    {
        // Given
        var gate = new ReadGate();
        gate.TryStart("a");
        gate.TryStart("a");
        gate.Finish("a");
        gate.TryStart("a");

        // When
        var again = gate.Finish("a");

        // Then
        Assert.False(again);
    }

    [Fact]
    public void Given_two_keys_When_one_is_asked_twice_Then_the_other_is_not_affected()
    {
        // Given
        var gate = new ReadGate();
        gate.TryStart("a");
        gate.TryStart("b");
        gate.TryStart("a");

        // When
        var b = gate.Finish("b");

        // Then
        Assert.False(b);
        Assert.True(gate.Busy);
    }
}
