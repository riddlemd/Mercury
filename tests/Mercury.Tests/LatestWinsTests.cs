using Mercury.Core;

namespace Mercury.Tests;

public class LatestWinsTests
{
    [Fact]
    public async Task Given_a_run_in_progress_When_a_newer_value_is_requested_Then_it_runs_after_the_first_ends_with_the_newer_value()
    {
        // Given
        var seen = new List<int>();
        var gate = new TaskCompletionSource();
        var running = 0;
        var overlap = false;
        var loop = new LatestWins<int>(async (v, _) =>
        {
            if (Interlocked.Increment(ref running) > 1) overlap = true;
            seen.Add(v);
            if (v == 1) await gate.Task;
            Interlocked.Decrement(ref running);
        });
        var first = loop.RequestAsync(1);
        // When
        var second = loop.RequestAsync(2);
        gate.SetResult();
        await Task.WhenAll(first, second);
        // Then
        Assert.Equal([1, 2], seen);
        Assert.False(overlap);
    }

    [Fact]
    public async Task Given_a_run_in_progress_When_several_values_are_requested_Then_only_the_last_one_runs_next()
    {
        // Given
        var seen = new List<int>();
        var gate = new TaskCompletionSource();
        var loop = new LatestWins<int>(async (v, _) => { seen.Add(v); if (v == 1) await gate.Task; });
        var first = loop.RequestAsync(1);
        // When
        var rest = new[] { loop.RequestAsync(2), loop.RequestAsync(3), loop.RequestAsync(4) };
        gate.SetResult();
        await Task.WhenAll(rest.Append(first));
        // Then
        Assert.Equal([1, 4], seen);
    }

    [Fact]
    public async Task Given_an_idle_loop_When_a_value_is_requested_twice_in_turn_Then_it_runs_twice()
    {
        // Given
        var seen = new List<int>();
        var loop = new LatestWins<int>((v, _) => { seen.Add(v); return Task.CompletedTask; });
        // When
        await loop.RequestAsync(1);
        await loop.RequestAsync(2);
        // Then
        Assert.Equal([1, 2], seen);
    }

    [Fact]
    public async Task Given_a_run_that_throws_When_a_value_is_requested_again_Then_it_runs_instead_of_waiting_forever()
    {
        // Given
        var seen = new List<int>();
        var loop = new LatestWins<int>((v, _) => { seen.Add(v); return v == 1 ? throw new InvalidOperationException("boom") : Task.CompletedTask; });
        await Assert.ThrowsAsync<InvalidOperationException>(() => loop.RequestAsync(1));
        // When
        await loop.RequestAsync(2);
        // Then
        Assert.Equal([1, 2], seen);
    }

    [Fact]
    public async Task Given_a_run_that_throws_while_a_newer_value_waits_When_it_ends_Then_the_newer_value_still_runs()
    {
        // Given
        var seen = new List<int>();
        var gate = new TaskCompletionSource();
        var loop = new LatestWins<int>(async (v, _) => { seen.Add(v); if (v == 1) { await gate.Task; throw new InvalidOperationException("boom"); } });
        var first = loop.RequestAsync(1);
        var second = loop.RequestAsync(2);
        // When
        gate.SetResult();
        await Assert.ThrowsAsync<InvalidOperationException>(() => first);
        await second;
        // Then
        Assert.Equal([1, 2], seen);
    }

    [Fact]
    public async Task Given_a_run_in_progress_When_another_caller_joins_Then_it_waits_until_the_run_settles()
    {
        // Given
        var gate = new TaskCompletionSource();
        var loop = new LatestWins<int>(async (v, _) => { if (v == 1) await gate.Task; });
        var first = loop.RequestAsync(1);
        // When
        var second = loop.RequestAsync(2);
        await Task.Delay(30);
        var waitedWhileRunning = !second.IsCompleted;
        gate.SetResult();
        await Task.WhenAll(first, second);
        // Then
        Assert.True(waitedWhileRunning);
    }

    [Fact]
    public async Task Given_a_run_that_was_cancelled_When_a_value_is_requested_again_Then_it_runs()
    {
        // Given
        var seen = new List<int>();
        var loop = new LatestWins<int>((v, _) => { seen.Add(v); return v == 1 ? throw new OperationCanceledException() : Task.CompletedTask; });
        await Assert.ThrowsAsync<OperationCanceledException>(() => loop.RequestAsync(1));
        // When
        await loop.RequestAsync(2).WaitAsync(TimeSpan.FromSeconds(5));
        // Then
        Assert.Equal([1, 2], seen);
    }
}
