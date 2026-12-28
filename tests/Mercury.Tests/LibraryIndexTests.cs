using Mercury.Core.ChatItems;
using Mercury.Core.Library;

namespace Mercury.Tests;

public class LibraryIndexTests
{
    private static readonly DateTimeOffset s_t0 = new(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);

    private static LibraryChat Chat(string machine, string profile, string id, double lastActive = 100, int count = 4, string title = "A chat") =>
        new(new LibraryChatKey(machine, profile, id), title, lastActive, count);

    private static ChatItem File(string id, int minutes, string? label = null) =>
        new(id, ChatItemKind.File, id, label ?? Path.GetFileName(id), s_t0.AddMinutes(minutes));

    private static ChatItem Link(string url, int minutes) => new(url, ChatItemKind.Link, url, url, s_t0.AddMinutes(minutes));

    private static ChatArtifact Artifact(string id, int minutes) =>
        new(id, ChatArtifactKind.Html, "html", "Report " + id, s_t0.AddMinutes(minutes), ["<html></html>"]);

    private static ChatItemsSnapshot Snap(IEnumerable<ChatArtifact>? artifacts = null, IEnumerable<ChatItem>? files = null, IEnumerable<ChatItem>? links = null) =>
        new([.. artifacts ?? []], [.. files ?? []], [.. links ?? []]);

    [Fact]
    public void Given_chats_in_any_order_When_taking_the_window_Then_the_sixty_newest_remain_newest_first()
    {
        // Given
        var listed = Enumerable.Range(0, 75).Select(i => Chat("m", "p", $"s{i}", lastActive: i)).Reverse().ToList();

        // When
        var window = LibraryIndex.Window(listed);

        // Then
        Assert.Equal(LibraryIndex.MaxChats, window.Count);
        Assert.Equal("s74", window[0].Key.SessionId);
        Assert.Equal("s15", window[^1].Key.SessionId);
    }

    [Fact]
    public void Given_the_same_chat_listed_twice_When_taking_the_window_Then_it_counts_once()
    {
        // Given
        var listed = new[] { Chat("m", "p", "s1", 5), Chat("m", "p", "s1", 5), Chat("m", "p", "s2", 9) };

        // When
        var window = LibraryIndex.Window(listed);

        // Then
        Assert.Equal(["s2", "s1"], window.Select(c => c.Key.SessionId));
    }

    [Fact]
    public void Given_the_same_session_id_on_two_machines_When_taking_the_window_Then_both_stay()
    {
        // Given
        var listed = new[] { Chat("studio", "p", "s1", 5), Chat("laptop", "p", "s1", 4) };

        // When
        var window = LibraryIndex.Window(listed);

        // Then
        Assert.Equal(2, window.Count);
    }

    [Fact]
    public void Given_chats_read_before_When_asking_which_need_reading_Then_only_new_or_changed_markers_return()
    {
        // Given
        var index = new LibraryIndex();
        var same = Chat("m", "p", "same", 10, 3);
        var moved = Chat("m", "p", "moved", 10, 3);
        var grew = Chat("m", "p", "grew", 10, 3);
        foreach (var c in new[] { same, moved, grew }) index.Set(c, Snap());

        // When
        var need = index.NeedReading([same, moved with { LastActive = 11 }, grew with { MessageCount = 4 }, Chat("m", "p", "fresh")]);

        // Then
        Assert.Equal(["moved", "grew", "fresh"], need.Select(c => c.Key.SessionId));
    }

    [Fact]
    public void Given_only_the_title_changed_When_asking_which_need_reading_Then_nothing_does()
    {
        // Given
        var index = new LibraryIndex();
        index.Set(Chat("m", "p", "s", 10, 3, "Old title"), Snap());

        // When
        var need = index.NeedReading([Chat("m", "p", "s", 10, 3, "New title")]);

        // Then
        Assert.Empty(need);
    }

    [Fact]
    public void Given_a_chat_that_left_the_window_When_retaining_Then_its_items_go_but_other_machines_stay()
    {
        // Given
        var index = new LibraryIndex();
        var kept = Chat("studio", "p", "kept");
        var gone = Chat("studio", "p", "gone");
        var other = Chat("laptop", "p", "other");
        index.Set(kept, Snap(files: [File("/a/kept.txt", 1)]));
        index.Set(gone, Snap(files: [File("/a/gone.txt", 2)]));
        index.Set(other, Snap(files: [File("/a/other.txt", 3)]));

        // When
        index.Retain("studio", [kept], new HashSet<string>());

        // Then
        Assert.Equal(["/a/other.txt", "/a/kept.txt"], index.Items().Select(i => i.Id));
        Assert.Equal(2, index.ChatCount);
    }

    [Fact]
    public void Given_a_profile_that_failed_to_list_When_retaining_Then_its_chats_stay()
    {
        // Given
        var index = new LibraryIndex();
        index.Set(Chat("studio", "broken", "old"), Snap(files: [File("/a/old.txt", 1)]));
        index.Set(Chat("studio", "fine", "stale"), Snap(files: [File("/a/stale.txt", 2)]));

        // When
        index.Retain("studio", [], new HashSet<string> { "broken" });

        // Then
        Assert.Equal(["/a/old.txt"], index.Items().Select(i => i.Id));
    }

    [Fact]
    public void Given_a_chat_read_again_When_setting_it_Then_its_old_items_are_replaced()
    {
        // Given
        var index = new LibraryIndex();
        var chat = Chat("m", "p", "s");
        index.Set(chat, Snap(files: [File("/a/old.txt", 1)]));

        // When
        index.Set(chat with { MessageCount = 9 }, Snap(files: [File("/a/new.txt", 2)]));

        // Then
        Assert.Equal(["/a/new.txt"], index.Items().Select(i => i.Id));
        Assert.Empty(index.NeedReading([chat with { MessageCount = 9 }]));
    }

    [Fact]
    public void Given_items_in_several_chats_When_merging_Then_one_list_runs_newest_first_with_each_items_chat()
    {
        // Given
        var index = new LibraryIndex();
        index.Set(Chat("m", "p", "one", title: "First"), Snap(files: [File("/a/old.txt", 1), File("/a/mid.txt", 5)]));
        index.Set(Chat("m", "q", "two", title: "Second"), Snap(links: [Link("https://example.com/new", 9)], artifacts: [Artifact("art", 3)]));

        // When
        var items = index.Items();

        // Then
        Assert.Equal(["https://example.com/new", "/a/mid.txt", "art", "/a/old.txt"], items.Select(i => i.Id));
        Assert.Equal(["Second", "First", "Second", "First"], items.Select(i => i.ChatTitle));
        Assert.Equal([LibraryKind.Link, LibraryKind.File, LibraryKind.Artifact, LibraryKind.File], items.Select(i => i.Kind));
        Assert.Equal("q", items[0].Chat.Profile);
    }

    [Fact]
    public void Given_the_same_file_in_two_chats_When_merging_Then_each_chat_keeps_its_own_row()
    {
        // Given
        var index = new LibraryIndex();
        index.Set(Chat("m", "p", "one"), Snap(files: [File("/a/shared.txt", 1)]));
        index.Set(Chat("m", "p", "two"), Snap(files: [File("/a/shared.txt", 2)]));

        // When
        var items = index.Items();

        // Then
        Assert.Equal(["two", "one"], items.Select(i => i.Chat.SessionId));
    }

    [Fact]
    public void Given_one_identity_twice_in_a_chat_When_listing_Then_the_newest_row_is_kept_once()
    {
        // Given
        var chat = Chat("m", "p", "s");
        var snapshot = Snap(files: [File("/a/dup.txt", 1), File("/a/dup.txt", 7)]);

        // When
        var items = LibraryItems.From(chat, snapshot);

        // Then
        var only = Assert.Single(items);
        Assert.Equal(s_t0.AddMinutes(7), only.Time);
    }

    [Fact]
    public void Given_a_file_and_a_link_with_one_id_When_listing_Then_both_stay()
    {
        // Given
        var chat = Chat("m", "p", "s");
        var snapshot = Snap(files: [new ChatItem("same", ChatItemKind.File, "same", "same", s_t0)], links: [new ChatItem("same", ChatItemKind.Link, "https://same.test/x", "same", s_t0)]);

        // When
        var items = LibraryItems.From(chat, snapshot);

        // Then
        Assert.Equal(2, items.Count);
    }

    [Fact]
    public void Given_more_than_four_hundred_items_in_a_chat_When_listing_Then_the_newest_four_hundred_remain()
    {
        // Given
        var chat = Chat("m", "p", "s");
        var snapshot = Snap(files: Enumerable.Range(0, 450).Select(i => File($"/a/f{i}.txt", i)));

        // When
        var items = LibraryItems.From(chat, snapshot);

        // Then
        Assert.Equal(LibraryItems.MaxPerChat, items.Count);
        Assert.Equal("/a/f449.txt", items[0].Id);
        Assert.Equal("/a/f50.txt", items[^1].Id);
    }

    [Fact]
    public void Given_each_kind_When_listing_Then_titles_come_from_the_artifact_the_file_label_and_the_link_slug()
    {
        // Given
        var chat = Chat("m", "p", "s");
        var snapshot = Snap(artifacts: [Artifact("a1", 1)], files: [File("/a/notes.md", 2, "My notes")], links: [Link("https://example.com/docs/getting-started", 3)]);

        // When
        var items = LibraryItems.From(chat, snapshot).OrderBy(i => i.Kind).ToList();

        // Then
        Assert.Equal(["Report a1", "My notes", "Getting Started"], items.Select(i => i.Title));
        Assert.NotNull(items[0].Artifact);
        Assert.NotNull(items[1].File);
        Assert.Equal("https://example.com/docs/getting-started", items[2].Value);
    }

    [Fact]
    public void Given_a_change_When_reading_the_version_Then_it_moves_only_when_the_index_changes()
    {
        // Given
        var index = new LibraryIndex();
        var before = index.Version;

        // When
        index.Set(Chat("m", "p", "s"), Snap());
        var afterSet = index.Version;
        index.Retain("m", [Chat("m", "p", "s")], new HashSet<string>());

        // Then
        Assert.NotEqual(before, afterSet);
        Assert.Equal(afterSet, index.Version);
    }

    [Fact]
    public void Given_the_same_time_When_merging_Then_the_more_recently_active_chat_comes_first()
    {
        // Given
        var index = new LibraryIndex();
        index.Set(Chat("m", "p", "quiet", lastActive: 1), Snap(files: [File("/a/quiet.txt", 5)]));
        index.Set(Chat("m", "p", "busy", lastActive: 9), Snap(files: [File("/a/busy.txt", 5)]));

        // When
        var items = index.Items();

        // Then
        Assert.Equal(["/a/busy.txt", "/a/quiet.txt"], items.Select(i => i.Id));
    }

    [Fact]
    public void Given_items_already_listed_When_a_chat_arrives_or_leaves_Then_the_next_listing_shows_it()
    {
        // Given
        var index = new LibraryIndex();
        var first = Chat("m", "p", "one");
        index.Set(first, Snap(files: [File("/a/one.txt", 1)]));
        _ = index.Items();

        // When
        index.Set(Chat("m", "p", "two"), Snap(files: [File("/a/two.txt", 2)]));
        var withTwo = index.Items().Select(i => i.Id).ToList();
        index.Retain("m", [], new HashSet<string>());

        // Then
        Assert.Equal(["/a/two.txt", "/a/one.txt"], withTwo);
        Assert.Empty(index.Items());
    }

    [Fact]
    public void Given_a_window_When_retaining_Then_it_says_whether_anything_was_forgotten()
    {
        // Given
        var index = new LibraryIndex();
        var kept = Chat("m", "p", "kept");
        index.Set(kept, Snap());
        index.Set(Chat("m", "p", "gone"), Snap());

        // When
        var forgot = index.Retain("m", [kept], new HashSet<string>());
        var again = index.Retain("m", [kept], new HashSet<string>());

        // Then
        Assert.True(forgot);
        Assert.False(again);
    }
}
