using Mercury.Core.Agents.Folders;

namespace Mercury.Tests;

/// <summary>When folders are read: coalesced requests, and only the machines that just connected, after a short quiet time.</summary>
public class AgentFolderRefresherTests
{
    private sealed class Runs
    {
        public readonly List<string?> Seen = [];
        public TaskCompletionSource Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Block;

        public async Task Run(IReadOnlySet<string>? only, CancellationToken ct)
        {
            lock (Seen) Seen.Add(only is null ? "*" : string.Join(",", only.Order()));
            Started.TrySetResult();
            if (Block) await Gate.Task;
        }

        public string[] Snapshot() { lock (Seen) return [.. Seen.Select(s => s!)]; }
    }

    private static async Task<bool> Until(Func<bool> done)
    {
        for (var i = 0; i < 300 && !done(); i++) await Task.Delay(10);
        return done();
    }

    [Fact]
    public async Task Given_a_run_in_progress_When_two_requests_arrive_Then_one_follow_up_run_covers_both()
    {
        // Given
        var runs = new Runs { Block = true };
        var refresher = new AgentFolderRefresher(runs.Run, TimeSpan.Zero);
        var first = refresher.Request();
        await runs.Started.Task;

        // When
        _ = refresher.Request(["a"]);
        _ = refresher.Request(["b"]);
        runs.Block = false;
        runs.Gate.SetResult();
        await first;

        // Then
        Assert.Equal(["*", "a,b"], runs.Snapshot());
    }

    [Fact]
    public async Task Given_a_run_in_progress_When_an_all_request_arrives_among_some_Then_the_follow_up_reads_all()
    {
        // Given
        var runs = new Runs { Block = true };
        var refresher = new AgentFolderRefresher(runs.Run, TimeSpan.Zero);
        var first = refresher.Request(["a"]);
        await runs.Started.Task;

        // When
        _ = refresher.Request(["b"]);
        _ = refresher.Request();
        runs.Block = false;
        runs.Gate.SetResult();
        await first;

        // Then
        Assert.Equal(["a", "*"], runs.Snapshot());
    }

    [Fact]
    public async Task Given_no_run_When_requested_twice_in_turn_Then_each_runs()
    {
        // Given
        var runs = new Runs();
        var refresher = new AgentFolderRefresher(runs.Run, TimeSpan.Zero);

        // When
        await refresher.Request();
        await refresher.Request(["a"]);

        // Then
        Assert.Equal(["*", "a"], runs.Snapshot());
    }

    [Fact]
    public async Task Given_a_run_that_throws_When_requested_again_Then_it_still_runs()
    {
        // Given
        var calls = 0;
        var refresher = new AgentFolderRefresher((_, _) => ++calls == 1 ? throw new InvalidOperationException() : Task.CompletedTask, TimeSpan.Zero);

        // When
        await refresher.Request();
        await refresher.Request();

        // Then
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Given_machines_connecting_in_a_burst_When_the_quiet_time_passes_Then_one_run_reads_just_those()
    {
        // Given
        var runs = new Runs();
        var refresher = new AgentFolderRefresher(runs.Run, TimeSpan.FromMilliseconds(80));
        refresher.Connections(["local"]);
        Assert.True(await Until(() => runs.Snapshot().Length == 1));

        // When
        refresher.Connections(["local", "studio"]);
        refresher.Connections(["local", "studio", "laptop"]);
        await Task.Delay(30);
        Assert.Single(runs.Snapshot());
        Assert.True(await Until(() => runs.Snapshot().Length == 2));

        // Then
        Assert.Equal(["local", "laptop,studio"], runs.Snapshot());
    }

    [Fact]
    public async Task Given_a_connected_machine_When_the_state_changes_without_a_new_connection_Then_nothing_runs()
    {
        // Given
        var runs = new Runs();
        var refresher = new AgentFolderRefresher(runs.Run, TimeSpan.FromMilliseconds(10));
        refresher.Connections(["local"]);
        Assert.True(await Until(() => runs.Snapshot().Length == 1));

        // When
        refresher.Connections(["local"]);
        refresher.Connections([]);
        await Task.Delay(100);

        // Then
        Assert.Single(runs.Snapshot());
    }

    [Fact]
    public async Task Given_a_machine_that_dropped_When_it_reconnects_Then_it_is_read_again()
    {
        // Given
        var runs = new Runs();
        var refresher = new AgentFolderRefresher(runs.Run, TimeSpan.FromMilliseconds(10));
        refresher.Connections(["studio"]);
        Assert.True(await Until(() => runs.Snapshot().Length == 1));
        refresher.Connections([]);

        // When
        refresher.Connections(["studio"]);

        // Then
        Assert.True(await Until(() => runs.Snapshot().Length == 2));
        Assert.Equal(["studio", "studio"], runs.Snapshot());
    }

    [Fact]
    public async Task Given_stopped_When_requested_Then_nothing_runs()
    {
        // Given
        var runs = new Runs();
        using var stop = new CancellationTokenSource();
        var refresher = new AgentFolderRefresher(runs.Run, TimeSpan.Zero, stop.Token);
        stop.Cancel();

        // When
        await refresher.Request();

        // Then
        Assert.Empty(runs.Snapshot());
    }

    [Fact]
    public async Task Given_a_machine_connected_When_another_connects_before_the_quiet_time_ends_Then_the_wait_starts_over()
    {
        // Given
        var runs = new Runs();
        var refresher = new AgentFolderRefresher(runs.Run, TimeSpan.FromMilliseconds(400));
        refresher.Connections(["studio"]);
        await Task.Delay(250);

        // When
        refresher.Connections(["studio", "laptop"]);
        await Task.Delay(250);

        // Then
        Assert.Empty(runs.Snapshot());
        Assert.True(await Until(() => runs.Snapshot().Length == 1));
        Assert.Equal(["laptop,studio"], runs.Snapshot());
    }
}
