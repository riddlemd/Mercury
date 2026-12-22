using Mercury.Core;

namespace Mercury.Tests;

public class BackgroundLoopTests
{
    private static async Task<int> RunUntil(BackgroundLoop loop, Func<int> ticks, int target, CancellationTokenSource stop)
    {
        var run = loop.RunAsync(stop.Token);
        for (var i = 0; i < 200 && ticks() < target; i++) await Task.Delay(10);
        await stop.CancelAsync();
        await run;
        return ticks();
    }

    [Fact]
    public async Task Given_a_tick_that_times_out_like_a_dropped_request_When_the_loop_runs_Then_it_keeps_ticking()
    {
        // Given
        var ticks = 0;
        var errors = new List<Exception>();
        var loop = new BackgroundLoop(_ => { ticks++; throw new TaskCanceledException("request timed out"); }, _ => Task.CompletedTask);
        loop.Failed += errors.Add;

        // When
        var ran = await RunUntil(loop, () => ticks, 3, new CancellationTokenSource());

        // Then
        Assert.True(ran >= 3);
        Assert.True(errors.Count >= 2);
        Assert.All(errors, e => Assert.IsType<TaskCanceledException>(e));
    }

    [Fact]
    public async Task Given_a_wait_that_throws_When_the_loop_runs_Then_it_keeps_ticking()
    {
        // Given
        var ticks = 0;
        var loop = new BackgroundLoop(_ => { ticks++; return Task.CompletedTask; }, _ => throw new InvalidOperationException("semaphore gone"), failurePause: TimeSpan.FromMilliseconds(5));

        // When
        var ran = await RunUntil(loop, () => ticks, 3, new CancellationTokenSource());

        // Then
        Assert.True(ran >= 3);
    }

    [Fact]
    public async Task Given_the_loop_is_stopped_When_its_wait_is_cancelled_Then_it_ends_without_another_tick_or_error()
    {
        // Given
        var ticks = 0;
        var errors = 0;
        using var stop = new CancellationTokenSource();
        var loop = new BackgroundLoop(_ => { ticks++; return Task.CompletedTask; }, ct => Task.Delay(Timeout.Infinite, ct));
        loop.Failed += _ => errors++;
        var run = loop.RunAsync(stop.Token);
        for (var i = 0; i < 100 && ticks == 0; i++) await Task.Delay(10);

        // When
        await stop.CancelAsync();
        await run;

        // Then
        Assert.Equal((1, 0), (ticks, errors));
    }

    [Theory]
    [InlineData(false, false, false, WatchAction.None)]
    [InlineData(true, false, false, WatchAction.Restart)]
    [InlineData(true, true, false, WatchAction.Tell)]
    [InlineData(true, true, true, WatchAction.None)]
    [InlineData(false, true, true, WatchAction.None)]
    public void Given_a_loop_state_When_the_watchdog_looks_Then_it_restarts_once_then_tells_once(bool stalled, bool restarted, bool told, WatchAction expected)
    {
        // Given / When
        var action = BackgroundLoop.Decide(stalled, restarted, told);

        // Then
        Assert.Equal(expected, action);
    }

    [Fact]
    public void Given_a_heartbeat_When_checked_against_a_limit_Then_it_is_stalled_only_past_the_limit()
    {
        // Given
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var loop = new BackgroundLoop(_ => Task.CompletedTask, _ => Task.CompletedTask, () => start);
        loop.Beat();
        var limit = TimeSpan.FromMinutes(5);

        // When
        var inside = loop.Stalled(start + limit, limit);
        var past = loop.Stalled(start + limit + TimeSpan.FromSeconds(1), limit);

        // Then
        Assert.Equal((false, true), (inside, past));
    }

    [Fact]
    public async Task Given_a_running_loop_When_it_ticks_Then_its_heartbeat_moves()
    {
        // Given
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var ticks = 0;
        var loop = new BackgroundLoop(_ => { ticks++; now += TimeSpan.FromMinutes(1); return Task.CompletedTask; }, _ => Task.CompletedTask, () => now);

        // When
        await RunUntil(loop, () => ticks, 2, new CancellationTokenSource());

        // Then
        Assert.True(loop.LastBeat > new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    }
}
