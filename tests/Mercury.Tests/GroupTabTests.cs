using System.Text.Json;
using Mercury.Core.Shell;
using Mercury.Core.Tabs;

namespace Mercury.Tests;

public class GroupTabTests
{
    [Fact]
    public void Given_a_group_When_opened_twice_Then_one_tab_shows_it_and_comes_forward()
    {
        // Given
        var tabs = new TabStore();
        var chat = tabs.NewChat("default");
        var first = tabs.OpenGroup("studio", "Studio");
        tabs.Activate(chat.Id);

        // When
        var again = tabs.OpenGroup("studio", "Studio");

        // Then
        Assert.Equal(first.Id, again.Id);
        Assert.Equal(first.Id, tabs.ActiveId);
        Assert.Equal(2, tabs.Tabs.Count);
        Assert.Null(first.Session);
        Assert.Equal("studio", first.Group);
    }

    [Fact]
    public void Given_two_groups_When_opened_Then_each_has_its_own_tab_right_of_the_active_one()
    {
        // Given
        var tabs = new TabStore();
        var chat = tabs.NewChat("default");

        // When
        var a = tabs.OpenGroup("a", "A");
        var b = tabs.OpenGroup("b", "B");

        // Then
        Assert.Equal([chat.Id, a.Id, b.Id], tabs.Tabs.Select(t => t.Id));
    }

    [Fact]
    public void Given_a_closed_group_tab_When_reopened_Then_it_returns_and_never_twice()
    {
        // Given
        var tabs = new TabStore();
        var tab = tabs.OpenGroup("studio", "Studio");
        tabs.Close(tab.Id);

        // When
        var reopened = tabs.ReopenClosed();
        var shown = tabs.OpenGroup("studio", "Studio");

        // Then
        Assert.Equal("studio", reopened!.Group);
        Assert.Equal(reopened.Id, shown.Id);
        Assert.Single(tabs.Tabs);
    }

    [Fact]
    public void Given_a_closed_group_tab_and_the_group_opened_again_When_reopening_Then_the_open_one_comes_forward_and_no_copy_appears()
    {
        // Given
        var tabs = new TabStore();
        var first = tabs.OpenGroup("studio", "Studio");
        tabs.Close(first.Id);
        var again = tabs.OpenGroup("studio", "Studio");
        tabs.NewChat("default");

        // When
        var reopened = tabs.ReopenClosed();

        // Then
        Assert.Equal(again.Id, reopened!.Id);
        Assert.Equal(again.Id, tabs.ActiveId);
        Assert.Equal(1, tabs.Tabs.Count(t => t.Group == "studio"));
    }

    [Fact]
    public void Given_a_saved_group_tab_When_restored_Then_it_comes_back_as_a_group_tab_without_duplicates()
    {
        // Given
        var source = new TabStore();
        source.OpenGroup("studio", "Studio");
        source.NewChat("default");
        var json = JsonSerializer.Serialize(source.Snapshot());
        var snapshot = JsonSerializer.Deserialize<TabSnapshot>(json)!;
        var target = new TabStore();

        // When
        target.Restore(snapshot with { Tabs = [.. snapshot.Tabs, snapshot.Tabs[0] with { Id = Guid.NewGuid() }] });

        // Then
        Assert.Equal(2, target.Tabs.Count);
        Assert.Equal("studio", target.Tabs[0].Group);
        Assert.Null(target.Tabs[1].Group);
    }

    [Fact]
    public void Given_an_old_layout_with_a_groups_folder_When_loaded_Then_it_loads_with_the_key_ignored_and_the_next_save_drops_it()
    {
        // Given: a layout.json from before the folder source was removed
        var path = Path.Combine(Path.GetTempPath(), "mercury-layout-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, "{\"GroupsFolder\":\"~/Groups\",\"ChatsCollapsed\":true}");

            // When
            var store = new ShellLayoutStore(path);
            store.Update(l => l with { Section = ShellSection.Settings });
            var json = File.ReadAllText(path);

            // Then
            Assert.True(store.Layout.ChatsCollapsed);
            Assert.Equal(ShellSection.Settings, store.Layout.Section);
            Assert.DoesNotContain("GroupsFolder", json, StringComparison.Ordinal);
        }
        finally { File.Delete(path); }
    }
}
