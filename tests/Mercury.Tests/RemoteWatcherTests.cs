using Mercury.Core.Preview;

namespace Mercury.Tests;

public class RemoteWatcherTests
{
    private static readonly Guid Chat = Guid.NewGuid();
    private static readonly PreviewOrigin Blinky = new("blinky", "khost", "s1", null);

    // A remote machine's answers, in order; every look is recorded.
    private sealed class Machine
    {
        public Queue<RemoteStat> Answers { get; } = new();
        public List<(string Gateway, string Path, string? Session)> Looks { get; } = [];

        public Task<RemoteStat> Stat(PreviewOrigin origin, string path, CancellationToken ct)
        {
            Looks.Add((origin.Gateway, path, origin.SessionId));
            return Task.FromResult(Answers.Count > 0 ? Answers.Dequeue() : RemoteStat.Failed);
        }
    }

    private static (PreviewPaneState Pane, PreviewTab Tab, Machine Machine, RemoteWatcher Watcher, Func<DateTimeOffset, DateTimeOffset> Clock) World(PreviewOrigin? origin = null)
    {
        var pane = new PreviewPaneState();
        var tab = pane.Open(new PreviewTarget(PreviewKind.Html, "C:/Temp/page.html", "page.html", "C:/Temp/page.html"), Chat, origin ?? Blinky);
        var machine = new Machine();
        var now = DateTimeOffset.UnixEpoch;
        var watcher = new RemoteWatcher(pane, () => Chat, machine.Stat, now: () => now, start: false);
        return (pane, tab, machine, watcher, t => now = t);
    }

    [Fact]
    public async Task Given_a_remote_page_in_front_When_its_stamp_moves_Then_the_tab_reloads_once()
    {
        // Given
        var (pane, tab, machine, watcher, _) = World();
        machine.Answers.Enqueue(new RemoteStat("a"));
        machine.Answers.Enqueue(new RemoteStat("a"));
        machine.Answers.Enqueue(new RemoteStat("b"));

        // When
        await watcher.TickAsync();
        await watcher.TickAsync();
        var before = pane.Find(tab.Id)!.Revision;
        await watcher.TickAsync();

        // Then
        Assert.Equal(before + 1, pane.Find(tab.Id)!.Revision);
        Assert.Equal(("blinky", "C:/Temp/page.html", "s1"), machine.Looks[0]);
    }

    [Fact]
    public async Task Given_a_remote_file_that_goes_and_comes_back_When_looked_at_Then_it_says_missing_then_loads_again()
    {
        // Given
        var (pane, tab, machine, watcher, _) = World();
        machine.Answers.Enqueue(new RemoteStat("a"));
        machine.Answers.Enqueue(RemoteStat.Gone);
        machine.Answers.Enqueue(new RemoteStat("c"));

        // When / Then
        await watcher.TickAsync();
        await watcher.TickAsync();
        Assert.True(pane.Find(tab.Id)!.Missing);
        await watcher.TickAsync();
        Assert.False(pane.Find(tab.Id)!.Missing);
    }

    [Fact]
    public async Task Given_a_machine_without_the_route_When_looked_at_Then_nothing_changes_and_it_is_not_asked_again()
    {
        // Given
        var (pane, tab, machine, watcher, _) = World();
        machine.Answers.Enqueue(RemoteStat.NoRoute);

        // When
        await watcher.TickAsync();
        await watcher.TickAsync();

        // Then
        Assert.Single(machine.Looks);
        Assert.False(pane.Find(tab.Id)!.Missing);
    }

    [Fact]
    public async Task Given_a_look_that_fails_When_the_next_tick_comes_Then_it_waits_before_asking_again()
    {
        // Given
        var (_, _, machine, watcher, setNow) = World();
        machine.Answers.Enqueue(RemoteStat.Failed);

        // When
        await watcher.TickAsync();
        await watcher.TickAsync();
        setNow(DateTimeOffset.UnixEpoch.AddSeconds(4));
        await watcher.TickAsync();

        // Then
        Assert.Equal(2, machine.Looks.Count);
    }

    [Fact]
    public async Task Given_a_local_page_or_a_folded_pane_When_ticked_Then_nothing_is_asked()
    {
        // Given
        var (_, _, localMachine, localWatcher, _) = World(PreviewOrigin.Local);
        var (pane, _, machine, watcher, _) = World();
        pane.SetCollapsed(true);

        // When
        await localWatcher.TickAsync();
        await watcher.TickAsync();

        // Then
        Assert.Empty(localMachine.Looks);
        Assert.Empty(machine.Looks);
    }

    [Theory]
    [InlineData("File not found", "gone")]
    [InlineData("Path not found", "gone")]
    [InlineData("Not Found", "no-route")]
    [InlineData("Headless backend (hermes serve): web UI disabled — use `hermes dashboard` for the browser UI.", "no-route")]
    [InlineData(null, "no-route")]
    [InlineData("Session not found", "failed")]
    public void Given_a_404_from_stat_When_read_Then_a_missing_route_is_never_a_deleted_file(string? reason, string expected)
    {
        // When
        var stat = Mercury.Core.Sessions.ChatsService.StatMiss(reason);

        // Then
        Assert.Equal(expected, stat.Missing ? "gone" : stat.Unsupported ? "no-route" : "failed");
    }
}
