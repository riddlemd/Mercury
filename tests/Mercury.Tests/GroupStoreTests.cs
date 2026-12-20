using System.Text.Json.Nodes;
using Mercury.Core.Groups;

namespace Mercury.Tests;

public class GroupStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mercury-groups-" + Guid.NewGuid().ToString("N"));

    public GroupStoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static string File(string name, string members = "  - name: A\n    profile: a\n    machine: M\n") => $"---\ngroup: {name}\nmembers:\n{members}---\nbody\n";

    private string Write(string file, string text) { var path = Path.Combine(_dir, file); System.IO.File.WriteAllText(path, text); return path; }

    private static async Task<bool> UntilAsync(Func<bool> done)
    {
        for (var i = 0; i < 100 && !done(); i++) await Task.Delay(50);
        return done();
    }

    [Fact]
    public void Given_no_folder_When_listed_Then_the_feature_is_off_and_nothing_is_read()
    {
        // Given
        using var store = new GroupStore();

        // Then
        Assert.False(store.Enabled);
        Assert.Empty(store.Entries);
        Assert.Null(store.Problem);
    }

    [Fact]
    public void Given_a_folder_of_md_files_When_set_Then_each_md_file_is_listed_by_name_and_bad_ones_carry_their_error()
    {
        // Given
        Write("b.md", File("Beta"));
        Write("a.md", File("apple"));
        Write("broken.md", "no front matter here");
        Write("notes.txt", "ignored");
        using var store = new GroupStore();

        // When
        store.SetFolder(_dir);

        // Then
        Assert.True(store.Enabled);
        Assert.Equal(["apple", "Beta", "broken"], store.Entries.Select(e => e.Name));
        Assert.Null(store.Entries[0].Error);
        Assert.NotNull(store.Entries[2].Error);
        Assert.Null(store.Entries[2].Group);
        Assert.Equal("a", store.Find("a")!.Key);
    }

    [Fact]
    public void Given_a_missing_folder_When_set_Then_nothing_is_listed_and_the_problem_says_so()
    {
        // Given
        using var store = new GroupStore();

        // When
        store.SetFolder(Path.Combine(_dir, "nope"));

        // Then
        Assert.Empty(store.Entries);
        Assert.Contains("not found", store.Problem);
    }

    [Fact]
    public void Given_a_tilde_path_When_set_Then_it_expands_to_the_home_folder()
    {
        Assert.Equal(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Groups"), GroupStore.Expand("~/Groups"));
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), GroupStore.Expand("~"));
        Assert.Equal("/abs/path", GroupStore.Expand("  /abs/path  "));
        Assert.Null(GroupStore.Expand("   "));
        Assert.Null(GroupStore.Expand(null));
    }

    [Fact]
    public async Task Given_a_watched_folder_When_a_file_is_edited_added_and_removed_Then_the_list_follows_after_a_debounce()
    {
        // Given
        var path = Write("a.md", File("Alpha"));
        using var store = new GroupStore(TimeSpan.FromMilliseconds(60));
        store.SetFolder(_dir);
        var changes = 0;
        store.Changed += () => Interlocked.Increment(ref changes);

        // When the file is edited
        System.IO.File.WriteAllText(path, File("Alpha two"));
        // Then
        Assert.True(await UntilAsync(() => store.Entries.Any(e => e.Name == "Alpha two")), "edit not seen");

        // When a file is added
        Write("c.md", File("Gamma"));
        Assert.True(await UntilAsync(() => store.Entries.Any(e => e.Name == "Gamma")), "add not seen");

        // When one is removed
        System.IO.File.Delete(path);
        Assert.True(await UntilAsync(() => store.Entries.All(e => e.Name != "Alpha two")), "delete not seen");
        Assert.True(changes >= 3);
    }

    [Fact]
    public async Task Given_the_folder_was_changed_When_a_file_in_the_old_folder_is_written_Then_nothing_is_read_again()
    {
        // Given
        var other = Path.Combine(_dir, "other");
        Directory.CreateDirectory(other);
        var oldFolder = Path.Combine(_dir, "old");
        Directory.CreateDirectory(oldFolder);
        using var store = new GroupStore(TimeSpan.FromMilliseconds(60));
        store.SetFolder(oldFolder);
        store.SetFolder(other);
        var reads = 0;
        store.Changed += () => Interlocked.Increment(ref reads);

        // When
        System.IO.File.WriteAllText(Path.Combine(oldFolder, "a.md"), File("Alpha"));
        await Task.Delay(600);

        // Then
        Assert.Equal(0, reads);
    }

    [Fact]
    public async Task Given_a_burst_of_writes_When_they_land_together_Then_the_list_is_read_once()
    {
        // Given
        Write("a.md", File("Alpha"));
        using var store = new GroupStore(TimeSpan.FromMilliseconds(300));
        store.SetFolder(_dir);
        var reads = 0;
        store.Changed += () => Interlocked.Increment(ref reads);

        // When
        for (var i = 0; i < 6; i++) { Write("a.md", File("Alpha " + i)); await Task.Delay(20); }
        Assert.True(await UntilAsync(() => store.Entries[0].Name == "Alpha 5"));
        await Task.Delay(600);

        // Then
        Assert.InRange(reads, 1, 2);
    }

    [Fact]
    public void Given_the_folder_is_cleared_When_set_empty_Then_the_list_empties_and_the_feature_hides()
    {
        // Given
        Write("a.md", File("Alpha"));
        using var store = new GroupStore();
        store.SetFolder(_dir);
        var changed = false;
        store.Changed += () => changed = true;

        // When
        store.SetFolder("");

        // Then
        Assert.False(store.Enabled);
        Assert.Empty(store.Entries);
        Assert.True(changed);
    }
}

public class BotChatTranscriptTests
{
    private static JsonObject Page(string? next, params (long Row, string Text)[] rows) => new()
    {
        ["rows"] = new JsonArray([.. rows.Select(r => (JsonNode)new JsonObject { ["role"] = "user", ["row_id"] = r.Row, ["timestamp"] = 100 + r.Row, ["text"] = r.Text })]),
        ["next_cursor"] = next,
    };

    [Fact]
    public async Task Given_a_long_chat_When_read_Then_pages_come_newest_first_but_messages_come_oldest_first()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["session.transcript"] = p => p["cursor"] is null ? Page("c2", (3, "three"), (4, "four")) : Page(null, (1, "one"), (2, "two"));

        // When
        var messages = await BotChatTranscript.ReadAsync(rpc, "scribe", "tip", pages: 3);

        // Then
        Assert.Equal(["one", "two", "three", "four"], messages.Select(m => m.PlainText));
        var first = rpc.Calls.First(c => c.Method == "session.transcript").Params;
        Assert.Equal(("tip", "scribe", "latest"), (first["session_id"]!.GetValue<string>(), first["profile"]!.GetValue<string>(), first["order"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Given_the_page_cap_When_the_chat_is_longer_Then_older_pages_are_not_fetched()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["session.transcript"] = _ => Page("more", (5, "five"));

        // When
        await BotChatTranscript.ReadAsync(rpc, "default", "tip", pages: 2);

        // Then
        Assert.Equal(2, rpc.Calls.Count(c => c.Method == "session.transcript"));
        Assert.False(rpc.Calls.First().Params.ContainsKey("profile"));
    }

    [Fact]
    public async Task Given_no_stored_chat_When_read_Then_nothing_is_asked()
    {
        // Given
        var rpc = new FakeRpc();

        // When
        var messages = await BotChatTranscript.ReadAsync(rpc, "scribe", null);

        // Then
        Assert.Empty(messages);
        Assert.Empty(rpc.Calls);
    }
}
