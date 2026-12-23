using Mercury.Core.Groups.Board;

namespace Mercury.Tests;

public class BoardTokenStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "board-tokens-" + Guid.NewGuid().ToString("N"));

    private string File_ => Path.Combine(_dir, "board-tokens.json");

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    [Fact]
    public void Given_a_saved_token_When_read_by_a_new_store_Then_it_comes_back()
    {
        // Given
        new BoardTokenStore(File_).Set("crew-a1", "tok-mine");

        // When
        var back = new BoardTokenStore(File_).Get("crew-a1");

        // Then
        Assert.Equal("tok-mine", back);
    }

    [Fact]
    public void Given_two_groups_When_each_saves_a_token_Then_each_keeps_its_own()
    {
        // Given
        var store = new BoardTokenStore(File_);
        store.Set("crew-a1", "tok-a");
        store.Set("crew-b2", "tok-b");

        // When / Then
        Assert.Equal("tok-a", store.Get("crew-a1"));
        Assert.Equal("tok-b", store.Get("crew-b2"));
        Assert.Null(store.Get("crew-c3"));
    }

    [Fact]
    public void Given_a_saved_token_When_set_blank_Then_it_is_removed_from_memory_and_disk()
    {
        // Given
        var store = new BoardTokenStore(File_);
        store.Set("crew-a1", "tok-a");
        store.Set("crew-b2", "tok-b");

        // When
        store.Set("crew-a1", "  ");

        // Then
        Assert.Null(store.Get("crew-a1"));
        Assert.DoesNotContain("tok-a", System.IO.File.ReadAllText(File_));
        Assert.Equal("tok-b", new BoardTokenStore(File_).Get("crew-b2"));
    }

    [Fact]
    public void Given_a_token_with_blanks_around_it_When_saved_Then_it_is_stored_trimmed()
    {
        // Given
        var store = new BoardTokenStore(File_);

        // When
        store.Set("crew-a1", "  tok-a\n");

        // Then
        Assert.Equal("tok-a", store.Get("crew-a1"));
    }

    [Fact]
    public void Given_a_saved_token_When_the_file_is_listed_Then_only_its_owner_can_read_it()
    {
        // Given
        if (OperatingSystem.IsWindows()) return;

        // When
        new BoardTokenStore(File_).Set("crew-a1", "tok-a");

        // Then
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, System.IO.File.GetUnixFileMode(File_));
        Assert.False(System.IO.File.Exists(File_ + ".tmp"));
    }

    [Fact]
    public void Given_a_damaged_file_When_read_Then_there_is_no_token_and_a_new_save_replaces_it()
    {
        // Given
        Directory.CreateDirectory(_dir);
        System.IO.File.WriteAllText(File_, "{ not json");
        var store = new BoardTokenStore(File_);

        // When
        var before = store.Get("crew-a1");
        store.Set("crew-a1", "tok-a");

        // Then
        Assert.Null(before);
        Assert.Equal("tok-a", new BoardTokenStore(File_).Get("crew-a1"));
    }

    [Fact]
    public void Given_no_path_When_a_token_is_set_Then_it_lives_for_the_session_only()
    {
        // Given
        var store = new BoardTokenStore(null);

        // When
        store.Set("crew-a1", "tok-a");

        // Then
        Assert.Equal("tok-a", store.Get("crew-a1"));
        Assert.False(Directory.Exists(_dir));
    }

    [Fact]
    public void Given_group_keys_in_different_case_When_read_Then_they_are_the_same_group()
    {
        // Given
        var store = new BoardTokenStore(File_);
        store.Set("Crew-A1", "tok-a");

        // When / Then
        Assert.Equal("tok-a", store.Get("crew-a1"));
        Assert.Equal("tok-a", new BoardTokenStore(File_).Get("CREW-a1"));
    }

    [Fact]
    public void Given_a_key_with_blanks_around_it_When_saved_Then_it_is_found_without_them()
    {
        // Given
        var store = new BoardTokenStore(File_);
        store.Set("  crew-a1 ", "tok-a");

        // When / Then
        Assert.Equal("tok-a", store.Get("crew-a1"));
        Assert.Equal("tok-a", new BoardTokenStore(File_).Get("crew-a1"));
    }

    [Fact]
    public void Given_a_token_changed_When_the_store_announces_Then_listeners_hear_it()
    {
        // Given
        var store = new BoardTokenStore(File_);
        var heard = new List<string>();
        store.Changed += heard.Add;

        // When
        store.Set("crew-a1", "tok-a");

        // Then
        Assert.Equal(["crew-a1"], heard);
    }
}
