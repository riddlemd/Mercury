using Mercury.Core.Agents;
using Mercury.Core.Agents.Folders;
using Mercury.Core.Groups.Store;

namespace Mercury.Tests;

/// <summary>The chat folders file on a machine: filed by agent id, changed since read, pruned only on a write, and what can't be read.</summary>
public class ChatFolderStoreTests
{
    private const string Home = "/home/pat/.hermes";
    private const string CoderId = "c0de0000-0000-4000-8000-000000000001";

    private static string ProfileHome(string profile) => profile == "default" ? Home : $"{Home}/profiles/{profile}";
    private static string FilePath => ChatFolderStore.PathOn(Home);

    private static MemoryMachineFiles Machine(params string[] profiles)
    {
        var files = new MemoryMachineFiles(Home);
        files.Put(Home + "/config.yaml", "x");
        files.Agents = [.. profiles.Prepend("default").Distinct().Select(p => new MachineAgent(p, ProfileHome(p)))];
        foreach (var p in profiles) files.Put(ProfileHome(p) + "/config.yaml", "x");
        return files;
    }

    private static ChatFolderStore Make(MemoryMachineFiles files, Func<string, string, IReadOnlySet<string>?>? existing = null, AgentFolderCache? cache = null, bool online = true)
    {
        var n = 0;
        var machine = new StoreMachine("laptop", "Laptop", "laptop", true, online, files);
        return new ChatFolderStore(() => [machine], () => $"00000000-0000-4000-8000-{++n:000000000000}", cache, existing: existing);
    }

    [Fact]
    public async Task Given_a_machine_with_no_file_When_read_Then_folders_can_be_made_and_none_show()
    {
        // Given
        var store = Make(Machine("coder"));

        // When
        await store.RefreshAsync();

        // Then
        Assert.True(store.CanEdit("laptop"));
        Assert.Empty(store.Folders("laptop", "coder"));
    }

    [Fact]
    public async Task Given_an_agent_with_an_id_When_a_folder_is_created_Then_the_file_files_it_under_that_id_and_it_shows()
    {
        // Given
        var files = Machine("coder");
        files.Put(AgentIdFile.Path(ProfileHome("coder")), AgentIdFile.Text(CoderId));
        var store = Make(files);
        await store.RefreshAsync();

        // When
        var made = await store.CreateAsync("laptop", "coder", "Research");

        // Then
        Assert.Null(made.Error);
        var folder = Assert.Single(store.Folders("laptop", "coder"));
        Assert.Equal((made.Id, "Research"), (folder.Id, folder.Name));
        Assert.Equal([CoderId], ChatFolderDoc.Parse(files.Read(FilePath))!.AgentKeys);
        Assert.Empty(store.Folders("laptop", "default"));
    }

    [Fact]
    public async Task Given_an_agent_with_no_id_file_When_a_folder_is_created_Then_an_id_is_made_in_its_home_and_used_as_the_key()
    {
        // Given
        var files = Machine("writer");
        var store = Make(files);
        await store.RefreshAsync();

        // When
        await store.CreateAsync("laptop", "writer", "Research");

        // Then
        var agentId = AgentIdFile.Parse(files.Read(AgentIdFile.Path(ProfileHome("writer"))));
        Assert.NotNull(agentId);
        Assert.Equal([agentId], ChatFolderDoc.Parse(files.Read(FilePath))!.AgentKeys);
    }

    [Fact]
    public async Task Given_a_blank_name_When_creating_Then_nothing_is_made_or_written()
    {
        // Given
        var files = Machine("coder");
        var store = Make(files);
        await store.RefreshAsync();

        // When
        var made = await store.CreateAsync("laptop", "coder", "   ");

        // Then
        Assert.Equal(new FolderResult(null, null), made);
        Assert.Null(files.Read(FilePath));
        Assert.Empty(files.Writes);
    }

    [Fact]
    public async Task Given_a_chat_When_a_folder_is_created_with_it_Then_it_is_in_the_new_folder_after_one_write()
    {
        // Given
        var files = Machine("coder");
        files.Put(AgentIdFile.Path(ProfileHome("coder")), AgentIdFile.Text(CoderId));
        var store = Make(files);
        await store.RefreshAsync();

        // When
        var made = await store.CreateAsync("laptop", "coder", "Research", withChat: "s1");

        // Then
        Assert.Equal(["s1"], Assert.Single(store.Folders("laptop", "coder")).Chats);
        Assert.Single(files.Writes, w => w == FilePath);
        Assert.NotNull(made.Id);
    }

    [Fact]
    public async Task Given_a_folder_When_chats_are_moved_in_and_out_renamed_and_deleted_Then_each_reaches_the_file()
    {
        // Given
        var files = Machine("coder");
        var store = Make(files);
        await store.RefreshAsync();
        var id = (await store.CreateAsync("laptop", "coder", "Research")).Id!;

        // When
        await store.MoveAsync("laptop", "coder", "s1", id);
        await store.MoveAsync("laptop", "coder", "s2", id);
        await store.MoveAsync("laptop", "coder", "s1", null);
        await store.RenameAsync("laptop", "coder", id, "Reading");
        var afterRename = ChatFolderDoc.Parse(files.Read(FilePath))!;
        await store.DeleteAsync("laptop", "coder", id);

        // Then
        var folder = Assert.Single(afterRename.FoldersOf(new AgentRef(AgentIdFile.Parse(files.Read(AgentIdFile.Path(ProfileHome("coder")))), "coder")));
        Assert.Equal(("Reading", "s2"), (folder.Name, string.Join(",", folder.Chats)));
        Assert.Empty(store.Folders("laptop", "coder"));
    }

    [Fact]
    public async Task Given_another_computer_writes_between_read_and_write_When_a_chat_is_moved_Then_both_changes_are_kept()
    {
        // Given
        var files = Machine("coder");
        files.Put(AgentIdFile.Path(ProfileHome("coder")), AgentIdFile.Text(CoderId));
        var store = Make(files);
        await store.RefreshAsync();
        var id = (await store.CreateAsync("laptop", "coder", "Research")).Id!;
        var other = new AgentRef(CoderId, "coder");
        var once = false;
        files.AfterRead += path =>
        {
            if (once || path != FilePath) return;
            once = true;
            files.Put(FilePath, ChatFolderDoc.Parse(files.Read(FilePath))!.Create(other, "99999999-9999-4999-8999-999999999999", "Bugs").ToText());
        };

        // When
        var error = await store.MoveAsync("laptop", "coder", "s1", id);

        // Then
        Assert.Null(error);
        var doc = ChatFolderDoc.Parse(files.Read(FilePath))!;
        Assert.Equal(["Research", "Bugs"], doc.FoldersOf(other).Select(f => f.Name));
        Assert.Equal(["s1"], doc.FoldersOf(other)[0].Chats);
    }

    [Fact]
    public async Task Given_a_chat_that_no_longer_exists_When_the_file_is_read_Then_it_stays_and_the_next_write_prunes_it()
    {
        // Given
        var files = Machine("coder");
        files.Put(AgentIdFile.Path(ProfileHome("coder")), AgentIdFile.Text(CoderId));
        var live = new HashSet<string> { "s1", "gone" };
        var store = Make(files, (machine, profile) => machine == "laptop" && profile == "coder" ? live : null);
        await store.RefreshAsync();
        var id = (await store.CreateAsync("laptop", "coder", "Research")).Id!;
        await store.MoveAsync("laptop", "coder", "s1", id);
        await store.MoveAsync("laptop", "coder", "gone", id);
        live.Remove("gone");

        // When
        await store.RefreshAsync();
        var afterRead = files.Read(FilePath)!;
        await store.RenameAsync("laptop", "coder", id, "Reading");

        // Then
        Assert.Contains("\"gone\"", afterRead);
        Assert.Equal(["s1"], store.Folders("laptop", "coder")[0].Chats);
        Assert.DoesNotContain("\"gone\"", files.Read(FilePath));
    }

    [Fact]
    public async Task Given_a_new_chat_the_list_does_not_show_yet_When_it_is_moved_into_a_folder_Then_the_prune_on_that_write_keeps_it()
    {
        // Given: the chat was just made, so the agent's (complete) list hasn't caught up
        var files = Machine("coder");
        var store = Make(files, (_, _) => new HashSet<string> { "s1" });
        await store.RefreshAsync();
        var id = (await store.CreateAsync("laptop", "coder", "Research", withChat: "fresh")).Id!;
        var afterCreate = store.Folders("laptop", "coder")[0].Chats;

        // When
        await store.MoveAsync("laptop", "coder", "newer", id);

        // Then: each write keeps the chat it is about; one still missing from a complete list by the next write goes
        Assert.Equal(["fresh"], afterCreate);
        Assert.Equal(["newer"], store.Folders("laptop", "coder")[0].Chats);
    }

    [Fact]
    public async Task Given_a_chat_that_is_gone_When_a_change_alters_nothing_Then_nothing_is_pruned_or_written()
    {
        // Given
        var files = Machine("coder");
        var live = new HashSet<string> { "s1", "gone" };
        var store = Make(files, (_, _) => live);
        await store.RefreshAsync();
        var id = (await store.CreateAsync("laptop", "coder", "Research")).Id!;
        await store.MoveAsync("laptop", "coder", "gone", id);
        await store.MoveAsync("laptop", "coder", "s1", id);
        live.Remove("gone");
        var writes = files.Writes.Count;

        // When: s1 is already last in that folder
        var error = await store.MoveAsync("laptop", "coder", "s1", id);

        // Then
        Assert.Null(error);
        Assert.Equal(writes, files.Writes.Count);
        Assert.Equal(["gone", "s1"], store.Folders("laptop", "coder")[0].Chats);
    }

    [Fact]
    public async Task Given_an_agent_whose_chat_list_is_not_complete_When_written_Then_nothing_is_pruned()
    {
        // Given
        var files = Machine("coder");
        var store = Make(files, (_, _) => null);
        await store.RefreshAsync();
        var id = (await store.CreateAsync("laptop", "coder", "Research")).Id!;
        await store.MoveAsync("laptop", "coder", "old", id);

        // When
        await store.MoveAsync("laptop", "coder", "s1", id);

        // Then
        Assert.Equal(["old", "s1"], store.Folders("laptop", "coder")[0].Chats);
    }

    [Fact]
    public async Task Given_two_agents_When_one_agents_chats_are_pruned_on_a_write_Then_the_other_agent_is_pruned_too_from_its_own_list()
    {
        // Given
        var files = Machine("coder", "writer");
        files.Put(AgentIdFile.Path(ProfileHome("coder")), AgentIdFile.Text(CoderId));
        var lists = new Dictionary<string, HashSet<string>> { ["coder"] = ["s1"], ["writer"] = ["w1", "w2"] };
        var store = Make(files, (_, profile) => lists.GetValueOrDefault(profile));
        await store.RefreshAsync();
        var mine = (await store.CreateAsync("laptop", "coder", "Research")).Id!;
        var theirs = (await store.CreateAsync("laptop", "writer", "Bugs")).Id!;
        await store.MoveAsync("laptop", "writer", "w1", theirs);
        await store.MoveAsync("laptop", "writer", "w2", theirs);
        lists["writer"].Remove("w2");

        // When
        await store.MoveAsync("laptop", "coder", "s1", mine);

        // Then
        Assert.Equal(["w1"], store.Folders("laptop", "writer")[0].Chats);
    }

    [Fact]
    public async Task Given_an_agent_filed_by_id_When_its_profile_is_renamed_on_the_machine_Then_its_folders_follow_it()
    {
        // Given
        var files = Machine("coder");
        files.Put(AgentIdFile.Path(ProfileHome("coder")), AgentIdFile.Text(CoderId));
        var store = Make(files);
        await store.RefreshAsync();
        await store.CreateAsync("laptop", "coder", "Research");

        // When: Hermes moves the home folder, so the agent shows under its new name with the same id file
        files.Put(AgentIdFile.Path(ProfileHome("builder")), AgentIdFile.Text(CoderId));
        files.Agents = [new MachineAgent("default", Home), new MachineAgent("builder", ProfileHome("builder"))];
        await store.RefreshAsync();

        // Then
        Assert.Equal(["Research"], store.Folders("laptop", "builder").Select(f => f.Name));
    }

    [Fact]
    public async Task Given_an_agent_filed_by_name_When_Mercury_renames_or_deletes_it_Then_its_entry_follows_or_goes()
    {
        // Given
        var files = Machine("writer");
        var store = Make(files);
        await store.RefreshAsync();
        files.Put(FilePath, ChatFolderDoc.Empty.Create(new AgentRef(null, "writer"), "11111111-1111-4111-8111-111111111111", "Research").ToText());
        await store.RefreshAsync();

        // When
        await store.AgentRenamedAsync("laptop", "writer", "author");
        var renamed = ChatFolderDoc.Parse(files.Read(FilePath))!.AgentKeys;
        await store.AgentDeletedAsync("laptop", "author");

        // Then
        Assert.Equal(["author"], renamed);
        Assert.Empty(ChatFolderDoc.Parse(files.Read(FilePath))!.AgentKeys);
    }

    [Fact]
    public async Task Given_a_file_from_a_newer_Mercury_When_read_Then_no_folders_show_and_nothing_is_written()
    {
        // Given
        var files = Machine("coder");
        files.Put(FilePath, "{\"version\": 9, \"agents\": {}}");
        var store = Make(files);
        await store.RefreshAsync();

        // When
        var made = await store.CreateAsync("laptop", "coder", "Research");

        // Then
        Assert.False(store.CanEdit("laptop"));
        Assert.NotNull(made.Error);
        Assert.Equal("{\"version\": 9, \"agents\": {}}", files.Read(FilePath));
    }

    [Fact]
    public async Task Given_a_cached_read_When_a_new_store_starts_Then_the_folders_show_before_any_machine_answers()
    {
        // Given
        var dir = Path.Combine(Path.GetTempPath(), "mercury-chat-folders-" + Guid.NewGuid().ToString("N"));
        var cache = new AgentFolderCache(Path.Combine(dir, "chat-folders-cache.json"));
        try
        {
            var files = Machine("coder");
            files.Put(AgentIdFile.Path(ProfileHome("coder")), AgentIdFile.Text(CoderId));
            var first = Make(files, cache: cache);
            await first.RefreshAsync();
            await first.CreateAsync("laptop", "coder", "Research");

            // When
            var second = Make(Machine("coder"), cache: new AgentFolderCache(Path.Combine(dir, "chat-folders-cache.json")), online: false);

            // Then
            Assert.True(second.IsFromCache("laptop"));
            Assert.Equal(["Research"], second.Folders("laptop", "coder").Select(f => f.Name));
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }
}
