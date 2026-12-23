using Mercury.Core.Preview;

namespace Mercury.Tests;

public class PreviewWatcherDisposeTests
{
    private static (string Path, PreviewPaneState Pane, PreviewTab Tab) Setup()
    {
        var dir = Path.Combine(Path.GetTempPath(), "mercury-watch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "page.html");
        File.WriteAllText(path, "<p>1</p>");
        var pane = new PreviewPaneState();
        return (path, pane, pane.Open(new PreviewTarget(PreviewKind.Html, path, "page.html", path), Guid.NewGuid()));
    }

    [Fact]
    public void Given_a_disposed_watcher_When_a_late_change_fires_Then_the_tab_is_not_reloaded()
    {
        // Given
        var (path, pane, tab) = Setup();
        var watcher = new PreviewWatcher(pane, TimeSpan.FromMilliseconds(50));
        watcher.Dispose();

        // When
        watcher.Fire(tab.Id, path);

        // Then
        Assert.Equal(tab.Revision, pane.Find(tab.Id)!.Revision);
    }

    [Fact]
    public void Given_a_disposed_watcher_When_the_file_is_gone_and_a_late_change_fires_Then_the_tab_is_not_marked_missing()
    {
        // Given
        var (path, pane, tab) = Setup();
        var watcher = new PreviewWatcher(pane, TimeSpan.FromMilliseconds(50));
        watcher.Dispose();
        File.Delete(path);

        // When
        watcher.Fire(tab.Id, path);

        // Then
        Assert.False(pane.Find(tab.Id)!.Missing);
    }

    [Fact]
    public void Given_a_live_watcher_When_a_change_fires_Then_the_tab_reloads()
    {
        // Given
        var (path, pane, tab) = Setup();
        using var watcher = new PreviewWatcher(pane, TimeSpan.FromMilliseconds(50));

        // When
        watcher.Fire(tab.Id, path);

        // Then
        Assert.Equal(tab.Revision + 1, pane.Find(tab.Id)!.Revision);
    }
}
