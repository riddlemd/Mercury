using Mercury.Core.Shell;
using Mercury.Core.Tabs;

namespace Mercury.Tests;

public sealed class WriteSafetyTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mercury-safety-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    // A path whose parent is a regular file: creating its folder fails with an IOException.
    private string BlockedPath()
    {
        var blocker = Path.Combine(_dir, "blocker");
        File.WriteAllText(blocker, "x");
        return Path.Combine(blocker, "sub", "file.json");
    }

    [Fact]
    public async Task Given_two_overlapping_updates_When_the_second_starts_inside_the_first_Then_it_waits_for_it()
    {
        // Given
        var store = new ShellLayoutStore();
        var inFirst = new ManualResetEventSlim();
        var secondRanInsideFirst = false;
        var firstDone = false;
        var first = Task.Run(() => store.Update(l =>
        {
            inFirst.Set();
            Thread.Sleep(300);
            firstDone = true;
            return l.ToggleSourceGroup("a");
        }));
        inFirst.Wait();

        // When
        store.Update(l =>
        {
            secondRanInsideFirst = !firstDone;
            return l.ToggleSourceGroup("b");
        });
        await first;

        // Then
        Assert.False(secondRanInsideFirst);
        Assert.Equal(2, store.Layout.OpenSourceGroups.Count);
    }

    [Fact]
    public void Given_a_layout_file_that_cannot_be_written_When_updated_Then_the_change_stays_and_the_failure_is_logged()
    {
        // Given
        var lines = new List<string>();
        var store = new ShellLayoutStore(BlockedPath(), lines.Add);

        // When
        store.Update(l => l.ToggleSourceGroup("a"));

        // Then
        Assert.True(store.Layout.IsSourceGroupOpen("a"));
        var line = Assert.Single(lines);
        Assert.Contains("layout", line);
        Assert.Contains("write failed: DirectoryNotFoundException", line);
    }

    [Fact]
    public void Given_a_tabs_file_that_cannot_be_written_When_flushed_Then_the_failure_is_logged()
    {
        // Given
        var lines = new List<string>();
        var store = new TabStore();
        var persistence = new TabPersistence(store, BlockedPath(), log: lines.Add);

        // When
        persistence.Flush();

        // Then
        var line = Assert.Single(lines);
        Assert.Contains("tabs", line);
        Assert.Contains("write failed: DirectoryNotFoundException", line);
    }

    [Fact]
    public void Given_writable_files_When_saved_Then_nothing_is_logged()
    {
        // Given
        var lines = new List<string>();
        var layout = new ShellLayoutStore(Path.Combine(_dir, "layout.json"), lines.Add);
        var persistence = new TabPersistence(new TabStore(), Path.Combine(_dir, "tabs.json"), log: lines.Add);

        // When
        layout.Update(l => l.ToggleSourceGroup("a"));
        persistence.Flush();

        // Then
        Assert.Empty(lines);
    }
}
