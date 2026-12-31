using System.Collections.Immutable;
using Mercury.Core.Agents.Folders;
using Mercury.Core.Sessions;

namespace Mercury.Tests;

/// <summary>What an open agent draws from its chat folders: the visible chats grouped, each folder's count and marks, and which chats
/// exist for pruning.</summary>
public class ChatFolderViewTests
{
    private const string A = "11111111-1111-4111-8111-111111111111";
    private const string B = "22222222-2222-4222-8222-222222222222";

    private static SessionRow Row(string id, bool unread = false) =>
        new("coder", id, $"Chat {id}", null, null, DateTimeOffset.UnixEpoch, 1, false, unread);

    private static ChatFolder Folder(string id, string name, params string[] chats) => new(id, name, chats);

    [Fact]
    public void Given_folders_and_visible_chats_When_grouped_Then_each_folder_holds_its_chats_in_list_order_and_the_rest_are_loose()
    {
        // Given
        var folders = new[] { Folder(A, "Research", "s3", "s1"), Folder(B, "Bugs", "s4") };
        var rows = new[] { Row("s1"), Row("s2"), Row("s3"), Row("s4"), Row("s5") };

        // When
        var layout = ChatFolderView.Group(folders, rows, searching: false);

        // Then
        Assert.Equal([A, B], layout.Folders.Select(f => f.Folder.Id));
        Assert.Equal(["s1", "s3"], layout.Folders[0].Rows.Select(r => r.Id));
        Assert.Equal(["s4"], layout.Folders[1].Rows.Select(r => r.Id));
        Assert.Equal(["s2", "s5"], layout.Loose.Select(r => r.Id));
    }

    [Fact]
    public void Given_a_folder_naming_a_chat_that_is_not_shown_When_grouped_Then_the_folder_lists_and_counts_only_shown_chats()
    {
        // Given: s9 was deleted or archived, so the list no longer has it
        var folders = new[] { Folder(A, "Research", "s9", "s1") };

        // When
        var layout = ChatFolderView.Group(folders, [Row("s1")], searching: false);

        // Then
        Assert.Equal(["s1"], layout.Folders[0].Rows.Select(r => r.Id));
        Assert.Equal(1, ChatFolderView.Badge(layout.Folders[0].Rows, _ => SessionStatus.Idle).Count);
    }

    [Fact]
    public void Given_a_chat_listed_in_two_folders_When_grouped_Then_it_shows_in_the_first_only()
    {
        // Given
        var folders = new[] { Folder(A, "Research", "s1"), Folder(B, "Bugs", "s1") };

        // When
        var layout = ChatFolderView.Group(folders, [Row("s1")], searching: false);

        // Then
        Assert.Equal(["s1"], layout.Folders[0].Rows.Select(r => r.Id));
        Assert.Empty(layout.Folders[1].Rows);
        Assert.Empty(layout.Loose);
    }

    [Fact]
    public void Given_an_empty_folder_When_not_searching_Then_it_still_shows()
    {
        // Given
        var folders = new[] { Folder(A, "Research") };

        // When
        var layout = ChatFolderView.Group(folders, [Row("s1")], searching: false);

        // Then
        Assert.Single(layout.Folders);
        Assert.Equal(["s1"], layout.Loose.Select(r => r.Id));
    }

    [Fact]
    public void Given_a_search_When_grouped_Then_only_folders_holding_a_match_show_with_their_matches()
    {
        // Given: the rows are already the search's matches
        var folders = new[] { Folder(A, "Research", "s1", "s2"), Folder(B, "Bugs", "s3") };

        // When
        var layout = ChatFolderView.Group(folders, [Row("s2"), Row("s4")], searching: true);

        // Then
        var only = Assert.Single(layout.Folders);
        Assert.Equal((A, "s2"), (only.Folder.Id, string.Join(",", only.Rows.Select(r => r.Id))));
        Assert.Equal(["s4"], layout.Loose.Select(r => r.Id));
    }

    [Fact]
    public void Given_chats_in_a_folder_When_badged_Then_working_counts_working_and_starting_and_attention_is_waiting_or_unread()
    {
        // Given
        var rows = new[] { Row("w"), Row("s"), Row("n"), Row("u", unread: true), Row("i") };
        var status = new Dictionary<string, SessionStatus> { ["w"] = SessionStatus.Working, ["s"] = SessionStatus.Starting, ["n"] = SessionStatus.Waiting };

        // When
        var badge = ChatFolderView.Badge(rows, r => status.GetValueOrDefault(r.Id));

        // Then
        Assert.Equal(new FolderBadge(5, 2, true), badge);
    }

    [Theory]
    [InlineData(SessionStatus.Waiting, false, true)]
    [InlineData(SessionStatus.Idle, true, true)]
    [InlineData(SessionStatus.Idle, false, false)]
    [InlineData(SessionStatus.Working, false, false)]
    public void Given_one_chat_When_badged_Then_attention_is_only_for_waiting_or_unread(SessionStatus status, bool unread, bool attention)
    {
        // Given
        var rows = new[] { Row("s1", unread) };

        // When
        var badge = ChatFolderView.Badge(rows, _ => status);

        // Then
        Assert.Equal(attention, badge.Attention);
    }

    [Fact]
    public void Given_folders_When_asking_which_holds_a_chat_Then_the_first_holder_or_none_is_named()
    {
        // Given
        var folders = new[] { Folder(A, "Research", "s1"), Folder(B, "Bugs", "s1", "s2") };

        // When / Then
        Assert.Equal(A, ChatFolderView.FolderOf(folders, "s1")?.Id);
        Assert.Equal(B, ChatFolderView.FolderOf(folders, "s2")?.Id);
        Assert.Null(ChatFolderView.FolderOf(folders, "s3"));
    }

    private static ProfileSessions State(bool loaded = true, bool truncated = false, string? error = null) =>
        new(new ProfileInfo("coder", "/h/coder", "Coder", "red", false, false), [Row("s1"), Row("s2")], ImmutableDictionary<string, SessionStatus>.Empty, 50, truncated, 2, loaded, error)
        { Sourced = [Row("m1") with { Source = "matrix" }] };

    [Fact]
    public void Given_a_complete_chat_list_When_asking_what_exists_Then_it_is_every_listed_chat_including_messaging_ones()
    {
        // Given
        var state = State();

        // When
        var existing = ChatFolderView.Existing(state);

        // Then
        Assert.Equal(["m1", "s1", "s2"], existing!.Order());
    }

    [Theory]
    [InlineData(false, false, null)]
    [InlineData(true, true, null)]
    [InlineData(true, false, "boom")]
    public void Given_a_list_that_is_not_loaded_paged_or_failed_When_asking_what_exists_Then_it_is_unknown(bool loaded, bool truncated, string? error)
    {
        // Given
        var state = State(loaded, truncated, error);

        // When
        var existing = ChatFolderView.Existing(state);

        // Then
        Assert.Null(existing);
    }
}
