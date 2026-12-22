using Mercury.Core;

namespace Mercury.Tests;

public class SupervisedLoopTests
{
    private static readonly DateTimeOffset Later = DateTimeOffset.Now.AddHours(1);

    /// <summary>Loops made in order; the first one's tick parks on a gate that ignores cancellation (a hung network call).</summary>
    private sealed class Rig
    {
        public readonly TaskCompletionSource Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly int[] Ticks = new int[8];
        private int _made;

        public BackgroundLoop Make()
        {
            var id = _made++;
            return new BackgroundLoop(async _ =>
            {
                Interlocked.Increment(ref Ticks[id]);
                if (id == 0) await Gate.Task;
            }, ct => Task.Delay(10, ct));
        }
    }

    private static async Task Until(Func<bool> done) { for (var i = 0; i < 300 && !done(); i++) await Task.Delay(10); }

    [Fact]
    public async Task Given_a_stuck_loop_When_the_watchdog_restarts_it_and_the_old_one_wakes_Then_only_the_new_loop_ticks()
    {
        // Given
        var rig = new Rig();
        using var stop = new CancellationTokenSource();
        var loop = new SupervisedLoop(rig.Make, stop.Token);
        loop.Start();
        await Until(() => rig.Ticks[0] == 1);
        // When
        var (action, _) = loop.Watch(Later, TimeSpan.Zero, false);
        await Until(() => rig.Ticks[1] >= 2);
        rig.Gate.SetResult();
        var old = rig.Ticks[0];
        await Task.Delay(100);
        // Then
        Assert.Equal(WatchAction.Restart, action);
        Assert.Equal(old, rig.Ticks[0]);
        Assert.True(rig.Ticks[1] >= 2);
        await stop.CancelAsync();
    }

    [Fact]
    public async Task Given_a_restarted_loop_that_stalls_again_When_watched_Then_the_person_is_told_once()
    {
        // Given
        var rig = new Rig();
        using var stop = new CancellationTokenSource();
        var loop = new SupervisedLoop(rig.Make, stop.Token);
        loop.Start();
        loop.Watch(Later, TimeSpan.Zero, false);
        // When
        var second = loop.Watch(Later.AddHours(1), TimeSpan.Zero, false).Action;
        var third = loop.Watch(Later.AddHours(1), TimeSpan.Zero, true).Action;
        // Then
        Assert.Equal(WatchAction.Tell, second);
        Assert.Equal(WatchAction.None, third);
        rig.Gate.SetResult();
        await stop.CancelAsync();
    }

    [Fact]
    public async Task Given_a_recovery_When_the_restart_flag_is_cleared_Then_the_next_stall_restarts_again()
    {
        // Given
        var rig = new Rig();
        using var stop = new CancellationTokenSource();
        var loop = new SupervisedLoop(rig.Make, stop.Token);
        loop.Start();
        loop.Watch(Later, TimeSpan.Zero, false);
        // When
        loop.ClearRestarted();
        var next = loop.Watch(Later.AddHours(1), TimeSpan.Zero, false).Action;
        // Then
        Assert.Equal(WatchAction.Restart, next);
        rig.Gate.SetResult();
        await stop.CancelAsync();
    }

    [Fact]
    public async Task Given_two_watchdog_ticks_at_once_When_the_loop_is_stuck_Then_only_one_restart_happens()
    {
        // Given: many fresh loops, each watched from eight threads at once
        using var stop = new CancellationTokenSource();
        var restarts = new List<int>();
        for (var round = 0; round < 150; round++)
        {
            var loop = new SupervisedLoop(() => new BackgroundLoop(_ => Task.CompletedTask, ct => Task.Delay(5, ct)), stop.Token);
            loop.Start();
            // When
            var actions = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => loop.Watch(Later, TimeSpan.Zero, false).Action)));
            restarts.Add(actions.Count(a => a == WatchAction.Restart));
        }
        // Then
        Assert.All(restarts, r => Assert.Equal(1, r));
        await stop.CancelAsync();
    }

    [Fact]
    public async Task Given_a_stopped_app_When_the_watchdog_fires_Then_no_new_loop_starts()
    {
        // Given
        var rig = new Rig();
        using var stop = new CancellationTokenSource();
        var loop = new SupervisedLoop(rig.Make, stop.Token);
        loop.Start();
        await stop.CancelAsync();
        // When
        var action = loop.Watch(Later, TimeSpan.Zero, false).Action;
        // Then
        Assert.Equal(WatchAction.None, action);
        rig.Gate.SetResult();
    }
}
