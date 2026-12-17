using Mercury.Core.Tabs;

namespace Mercury.Tests;

public sealed class TabPersistenceTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("mercury-tabs-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string FilePath => Path.Combine(_dir, "tabs.json");

    [Fact]
    public async Task Given_tabs_with_a_draft_When_the_app_restarts_Then_the_tabs_order_active_tab_and_draft_come_back()
    {
        // Given
        var before = new TabStore();
        await using (var persistence = new TabPersistence(before, FilePath, TimeSpan.FromMilliseconds(10)))
        {
            persistence.Attach();
            before.OpenSession(new SessionRef("default", "a"), "a");
            var b = before.OpenSession(new SessionRef("default", "b"), "b");
            before.SetDraft(b.Id, "unsent");
            before.Activate(before.Tabs[0].Id);
        }

        // When
        var after = new TabStore();
        await using var restored = new TabPersistence(after, FilePath);
        restored.Attach();

        // Then
        Assert.Equal(["a", "b"], after.Tabs.Select(t => t.Session!.SessionId));
        Assert.Equal(("unsent", after.Tabs[0].Id), (after.Tabs[1].Draft, after.ActiveId!.Value));
    }

    [Fact]
    public async Task Given_a_burst_of_draft_edits_When_waiting_past_the_delay_Then_the_last_draft_is_on_disk()
    {
        // Given
        var store = new TabStore();
        await using var persistence = new TabPersistence(store, FilePath, TimeSpan.FromMilliseconds(50));
        persistence.Attach();
        var tab = store.NewChat("default");

        // When
        foreach (var text in new[] { "h", "he", "hel", "hello" }) store.SetDraft(tab.Id, text);
        await Task.Delay(400);

        // Then
        Assert.Equal("hello", persistence.Load()!.Tabs.Single().Draft);
    }

    [Fact]
    public async Task Given_a_single_draft_edit_When_waiting_past_the_delay_Then_it_is_on_disk_before_any_quit()
    {
        // Given
        var store = new TabStore();
        await using var persistence = new TabPersistence(store, FilePath, TimeSpan.FromMilliseconds(30));
        persistence.Attach();
        var tab = store.NewChat("default");
        await Task.Delay(200);

        // When
        store.SetDraft(tab.Id, "only edit");
        await Task.Delay(300);

        // Then
        Assert.Equal("only edit", persistence.Load()!.Tabs.Single().Draft);
    }

    [Fact]
    public async Task Given_a_corrupt_tabs_file_When_attaching_Then_the_store_starts_empty()
    {
        // Given
        await File.WriteAllTextAsync(FilePath, "{broken");
        var store = new TabStore();

        // When
        await using var persistence = new TabPersistence(store, FilePath);
        persistence.Attach();

        // Then
        Assert.Empty(store.Tabs);
    }
}
