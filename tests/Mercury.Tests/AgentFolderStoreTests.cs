using Mercury.Core.Agents;
using Mercury.Core.Agents.Folders;
using Mercury.Core.Groups.Store;
using Mercury.Core.Shell;

namespace Mercury.Tests;

/// <summary>The folders file on a machine: read, changed since read, re-applied, and what a machine that can't be read shows.</summary>
public class AgentFolderStoreTests
{
    private const string Home = "/home/pat/.hermes";
    private const string CoderId = "c0de0000-0000-4000-8000-000000000001";

    private static string ProfileHome(string profile) => profile == "default" ? Home : $"{Home}/profiles/{profile}";
    private static string FilePath => AgentFolderStore.PathOn(Home);

    private static MemoryMachineFiles Machine(params string[] profiles)
    {
        var files = new MemoryMachineFiles(Home);
        files.Put(Home + "/config.yaml", "x");
        files.Agents = [.. profiles.Prepend("default").Distinct().Select(p => new MachineAgent(p, ProfileHome(p)))];
        foreach (var p in profiles) files.Put(ProfileHome(p) + "/config.yaml", "x");
        return files;
    }

    private static (AgentFolderStore Store, Func<string> Ids) Make(MemoryMachineFiles files, bool online = true)
    {
        var n = 0;
        Func<string> ids = () => $"00000000-0000-4000-8000-{++n:000000000000}";
        var machine = new StoreMachine("laptop", "Laptop", "laptop", true, online, files);
        return (new AgentFolderStore(() => [machine], ids), ids);
    }

    [Fact]
    public async Task Given_a_machine_with_no_file_When_read_Then_folders_can_be_made_and_none_show()
    {
        // Given
        var (store, _) = Make(Machine());

        // When
        await store.RefreshAsync();

        // Then
        Assert.True(store.CanEdit("laptop"));
        Assert.Empty(store.Folders("laptop"));
    }

    [Fact]
    public async Task Given_a_machine_When_a_folder_is_created_Then_the_file_holds_it_under_a_new_id_and_it_shows()
    {
        // Given
        var files = Machine();
        var (store, _) = Make(files);
        await store.RefreshAsync();

        // When
        var made = await store.CreateAsync("laptop", "New folder");

        // Then
        Assert.Null(made.Error);
        var folder = Assert.Single(store.Folders("laptop"));
        Assert.Equal((made.Id, "New folder"), (folder.Id, folder.Name));
        Assert.Contains(made.Id!, files.Read(FilePath));
    }

    [Fact]
    public async Task Given_two_folders_named_alike_When_one_is_renamed_and_deleted_Then_the_other_is_untouched()
    {
        // Given
        var (store, _) = Make(Machine());
        await store.RefreshAsync();
        var first = (await store.CreateAsync("laptop", "New folder")).Id!;
        var second = (await store.CreateAsync("laptop", "New folder")).Id!;

        // When
        await store.RenameAsync("laptop", first, "Work");
        await store.DeleteAsync("laptop", first);

        // Then
        var left = Assert.Single(store.Folders("laptop"));
        Assert.Equal((second, "New folder"), (left.Id, left.Name));
        Assert.NotEqual(first, second);
    }

    [Fact]
    public async Task Given_an_agent_moved_into_a_folder_When_the_folder_is_renamed_Then_the_agent_is_still_in_it_and_the_open_state_is_kept()
    {
        // Given
        var (store, _) = Make(Machine("coder"));
        await store.RefreshAsync();
        var id = (await store.CreateAsync("laptop", "New folder")).Id!;
        await store.MoveAsync("laptop", "coder", id);
        var layout = new ShellLayout().WithFolderOpen("laptop", id, false);

        // When
        await store.RenameAsync("laptop", id, "Projects");

        // Then
        var shown = store.Layout("laptop", ["default", "coder"]);
        Assert.Equal((id, "Projects"), (shown.Folders[0].Folder.Id, shown.Folders[0].Folder.Name));
        Assert.Equal(["coder"], shown.Folders[0].Profiles);
        Assert.Equal(["default"], shown.Loose);
        Assert.False(layout.IsFolderOpen("laptop", id));
    }

    [Fact]
    public async Task Given_an_agent_filed_by_id_When_its_profile_is_renamed_Then_it_stays_in_the_folder()
    {
        // Given
        var files = Machine("coder");
        files.Put(AgentIdFile.Path(ProfileHome("coder")), AgentIdFile.Text(CoderId));
        var (store, _) = Make(files);
        await store.RefreshAsync();
        var id = (await store.CreateAsync("laptop", "Projects")).Id!;
        await store.MoveAsync("laptop", "coder", id);

        // When: Hermes moves the home folder, so the agent shows under its new name with the same id file
        files.Put(AgentIdFile.Path(ProfileHome("builder")), AgentIdFile.Text(CoderId));
        files.Agents = [new MachineAgent("default", Home), new MachineAgent("builder", ProfileHome("builder"))];
        await store.RefreshAsync();

        // Then
        Assert.Equal(["builder"], store.Layout("laptop", ["default", "builder"]).Folders[0].Profiles);
        Assert.Contains(CoderId, files.Read(FilePath));
    }

    [Fact]
    public async Task Given_an_agent_with_no_id_file_When_filed_Then_an_id_is_made_in_its_home_and_stored()
    {
        // Given
        var files = Machine("writer");
        var (store, _) = Make(files);
        await store.RefreshAsync();
        var id = (await store.CreateAsync("laptop", "Projects")).Id!;

        // When
        await store.MoveAsync("laptop", "writer", id);

        // Then
        var agentId = AgentIdFile.Parse(files.Read(AgentIdFile.Path(ProfileHome("writer"))));
        Assert.NotNull(agentId);
        Assert.Equal([agentId], store.Folders("laptop")[0].Members);
    }

    [Fact]
    public async Task Given_another_mercury_wrote_between_my_read_and_write_When_I_change_Then_its_change_and_mine_are_both_in_the_file()
    {
        // Given
        var files = Machine();
        var (store, _) = Make(files);
        await store.RefreshAsync();
        var theirs = FolderDoc.Empty.Create("99999999-9999-4999-8999-999999999999", "Theirs").ToText();
        var slipped = false;
        files.AfterRead += path =>
        {
            if (slipped || path != FilePath) return;
            slipped = true;
            files.Put(FilePath, theirs);
        };
        // The first read finds no file; the other Mercury's write lands before ours.
        files.Put(FilePath, FolderDoc.Empty.ToText());

        // When
        var made = await store.CreateAsync("laptop", "Mine");

        // Then
        Assert.Null(made.Error);
        var names = FolderDoc.Parse(files.Read(FilePath))!.Folders.Select(f => f.Name).ToList();
        Assert.Equal(["Theirs", "Mine"], names);
    }

    [Fact]
    public async Task Given_the_file_keeps_changing_under_me_When_I_change_Then_it_gives_up_with_a_reason_and_writes_nothing_stale()
    {
        // Given
        var files = Machine();
        files.Put(FilePath, FolderDoc.Empty.ToText());
        var (store, _) = Make(files);
        await store.RefreshAsync();
        var n = 0;
        files.AfterRead += path => { if (path == FilePath) files.Put(FilePath, FolderDoc.Empty.Create($"ffffffff-0000-4000-8000-{++n:000000000000}", "Other").ToText()); };

        // When
        var made = await store.CreateAsync("laptop", "Mine");

        // Then
        Assert.NotNull(made.Error);
        Assert.DoesNotContain("Mine", files.Read(FilePath));
    }

    [Fact]
    public async Task Given_a_file_with_fields_Mercury_does_not_know_When_a_folder_is_renamed_Then_they_are_still_there()
    {
        // Given
        var files = Machine();
        files.Put(FilePath, "{\"version\":1,\"extra\":{\"k\":1},\"folders\":[{\"id\":\"aaaa\",\"name\":\"Projects\",\"icon\":\"star\",\"members\":[]}]}");
        var (store, _) = Make(files);
        await store.RefreshAsync();

        // When
        await store.RenameAsync("laptop", "aaaa", "Work");

        // Then
        var text = files.Read(FilePath)!;
        Assert.Contains("\"extra\"", text);
        Assert.Contains("\"icon\": \"star\"", text);
        Assert.Contains("Work", text);
    }

    [Fact]
    public async Task Given_a_folder_renamed_meanwhile_When_an_agent_is_put_in_it_by_id_Then_it_lands_there()
    {
        // Given
        var (store, _) = Make(Machine("coder"));
        await store.RefreshAsync();
        var id = (await store.CreateAsync("laptop", "Projects")).Id!;
        await store.RenameAsync("laptop", id, "Work");

        // When
        var error = await store.MoveAsync("laptop", "coder", id);

        // Then
        Assert.Null(error);
        Assert.Single(store.Folders("laptop")[0].Members);
    }

    [Fact]
    public async Task Given_a_folder_deleted_meanwhile_When_an_agent_is_put_in_it_Then_no_error_and_the_agent_is_loose()
    {
        // Given
        var (store, _) = Make(Machine("coder"));
        await store.RefreshAsync();
        var id = (await store.CreateAsync("laptop", "Projects")).Id!;
        await store.DeleteAsync("laptop", id);

        // When
        var error = await store.MoveAsync("laptop", "coder", id);

        // Then
        Assert.Null(error);
        Assert.Equal(["default", "coder"], store.Layout("laptop", ["default", "coder"]).Loose);
    }

    [Fact]
    public async Task Given_an_agent_filed_by_name_When_it_is_renamed_through_Mercury_Then_the_folder_follows()
    {
        // Given
        var files = Machine("writer");
        var (store, _) = Make(files);
        await store.RefreshAsync();
        var id = (await store.CreateAsync("laptop", "Projects")).Id!;
        files.Put(FilePath, FolderDoc.Parse(files.Read(FilePath))!.Move(new AgentRef(null, "writer"), id).ToText());
        await store.RefreshAsync();

        // When
        await store.AgentRenamedAsync("laptop", "writer", "author");

        // Then
        Assert.Equal(["author"], store.Folders("laptop")[0].Members);
    }

    [Fact]
    public async Task Given_a_filed_agent_When_Mercury_deletes_it_Then_it_leaves_the_folder_for_good()
    {
        // Given
        var (store, _) = Make(Machine("coder"));
        await store.RefreshAsync();
        var id = (await store.CreateAsync("laptop", "Projects")).Id!;
        await store.MoveAsync("laptop", "coder", id);

        // When
        await store.AgentDeletedAsync("laptop", "coder");

        // Then
        Assert.Empty(store.Folders("laptop")[0].Members);
    }

    [Fact]
    public async Task Given_a_reorder_When_applied_Then_folders_and_members_follow_by_id()
    {
        // Given
        var (store, _) = Make(Machine("coder", "writer"));
        await store.RefreshAsync();
        var a = (await store.CreateAsync("laptop", "A")).Id!;
        var b = (await store.CreateAsync("laptop", "B")).Id!;
        await store.MoveAsync("laptop", "coder", a);
        await store.MoveAsync("laptop", "writer", a);

        // When
        await store.ReorderFoldersAsync("laptop", [b, a]);
        await store.ReorderMembersAsync("laptop", a, ["writer", "coder"]);

        // Then
        Assert.Equal([b, a], store.Folders("laptop").Select(f => f.Id));
        Assert.Equal(["default"], store.Layout("laptop", ["default", "coder", "writer"]).Loose);
        Assert.Equal(["writer", "coder"], store.Layout("laptop", ["coder", "writer"]).Folders[1].Profiles);
    }

    [Fact]
    public async Task Given_an_offline_machine_When_read_Then_no_folders_and_no_editing()
    {
        // Given
        var (store, _) = Make(Machine(), online: false);

        // When
        await store.RefreshAsync();

        // Then
        Assert.False(store.CanEdit("laptop"));
        Assert.Empty(store.Folders("laptop"));
        Assert.NotNull((await store.CreateAsync("laptop", "New folder")).Error);
    }

    [Fact]
    public async Task Given_a_machine_that_refuses_the_file_routes_When_read_Then_no_folders_and_no_New_folder_and_nothing_throws()
    {
        // Given
        var files = Machine();
        files.Fail = (op, _) => op is "read" or "stat" or "list" ? "old Hermes" : null;
        var (store, _) = Make(files);

        // When
        await store.RefreshAsync();

        // Then
        Assert.False(store.CanEdit("laptop"));
        Assert.Empty(store.Folders("laptop"));
    }

    [Fact]
    public async Task Given_an_unreadable_file_When_a_change_is_asked_Then_it_is_refused_and_left_as_it_is()
    {
        // Given
        var files = Machine();
        files.Put(FilePath, "garbage{");
        var (store, _) = Make(files);
        await store.RefreshAsync();

        // When
        var made = await store.CreateAsync("laptop", "New folder");

        // Then
        Assert.False(store.CanEdit("laptop"));
        Assert.NotNull(made.Error);
        Assert.Equal("garbage{", files.Read(FilePath));
    }

    [Fact]
    public async Task Given_a_change_that_changes_nothing_When_applied_Then_nothing_is_written()
    {
        // Given
        var files = Machine();
        var (store, _) = Make(files);
        await store.RefreshAsync();

        // When
        await store.DeleteAsync("laptop", "no-such-folder");

        // Then
        Assert.Empty(files.Writes);
    }

    [Fact]
    public async Task Given_another_computer_wrote_a_folder_When_the_next_refresh_runs_Then_it_shows_and_changed_is_raised()
    {
        // Given
        var files = Machine();
        var (store, _) = Make(files);
        await store.RefreshAsync();
        var raised = 0;
        store.Changed += () => raised++;

        // When
        files.Put(FilePath, FolderDoc.Empty.Create("33333333-3333-4333-8333-333333333333", "From elsewhere").ToText());
        await store.RefreshAsync();

        // Then
        Assert.Equal("From elsewhere", Assert.Single(store.Folders("laptop")).Name);
        Assert.True(raised > 0);
    }

    [Fact]
    public async Task Given_folders_shown_When_the_machine_goes_offline_and_is_read_again_Then_they_are_gone()
    {
        // Given
        var files = Machine();
        var online = true;
        var store = new AgentFolderStore(() => [new StoreMachine("laptop", "Laptop", "laptop", true, online, files)]);
        await store.RefreshAsync();
        await store.CreateAsync("laptop", "Projects");

        // When
        online = false;
        await store.RefreshAsync();

        // Then
        Assert.Empty(store.Folders("laptop"));
        Assert.False(store.CanEdit("laptop"));
    }

    [Fact]
    public async Task Given_blank_or_padded_names_When_a_folder_is_created_Then_blank_is_New_folder_and_padding_is_trimmed()
    {
        // Given
        var (store, _) = Make(Machine());
        await store.RefreshAsync();

        // When
        await store.CreateAsync("laptop", "   ");
        await store.CreateAsync("laptop", "  Work ");

        // Then
        Assert.Equal(["New folder", "Work"], store.Folders("laptop").Select(f => f.Name));
    }

    [Fact]
    public async Task Given_no_file_and_a_machine_whose_listing_route_is_refused_When_read_Then_folders_are_not_offered()
    {
        // Given: an older Hermes answers a missing route like a missing file, but a folder listing fails
        var files = Machine();
        files.Fail = (op, _) => op == "list" ? "no such route" : null;
        var (store, _) = Make(files);

        // When
        await store.RefreshAsync();

        // Then
        Assert.False(store.CanEdit("laptop"));
    }

    [Fact]
    public async Task Given_a_profile_name_now_held_by_another_agent_When_read_again_Then_the_old_id_does_not_follow_the_name()
    {
        // Given
        var files = Machine("coder");
        files.Put(AgentIdFile.Path(ProfileHome("coder")), AgentIdFile.Text(CoderId));
        var (store, _) = Make(files);
        await store.RefreshAsync();
        var id = (await store.CreateAsync("laptop", "Projects")).Id!;
        await store.MoveAsync("laptop", "coder", id);

        // When: the name "coder" now belongs to a different agent (another home, another id)
        files.Agents = [new MachineAgent("default", Home), new MachineAgent("coder", Home + "/profiles/other-home")];
        files.Put(AgentIdFile.Path(Home + "/profiles/other-home"), AgentIdFile.Text("d00d0000-0000-4000-8000-000000000002"));
        await store.RefreshAsync();

        // Then
        var shown = store.Layout("laptop", ["default", "coder"]);
        Assert.Empty(shown.Folders[0].Profiles);
        Assert.Equal(["default", "coder"], shown.Loose);
    }

    // ---- parallel reads, timeouts, display cache ----

    private static string DocWith(string name) => FolderDoc.Empty.Create("aaaaaaaa-0000-4000-8000-000000000001", name).ToText();

    private static MemoryMachineFiles WithFolder(string name)
    {
        var files = Machine();
        files.Put(FilePath, DocWith(name));
        return files;
    }

    private static async Task<bool> Until(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++) await Task.Delay(10);
        return done();
    }

    [Fact]
    public async Task Given_a_slow_machine_When_refreshed_Then_a_fast_one_shows_and_raises_Changed_before_the_slow_read_ends()
    {
        // Given
        var slow = WithFolder("Slow");
        slow.Delay = TimeSpan.FromSeconds(30);
        var fast = WithFolder("Fast");
        var store = new AgentFolderStore(() => [new("slow", "Slow", "slow", false, true, slow), new("fast", "Fast", "fast", true, true, fast)]);
        var raised = 0;
        store.Changed += () => Interlocked.Increment(ref raised);
        using var stop = new CancellationTokenSource();

        // When
        var refresh = store.RefreshAsync(stop.Token);
        var shown = await Until(() => store.Folders("fast").Count == 1);

        // Then
        Assert.True(shown);
        Assert.True(raised >= 1);
        Assert.False(refresh.IsCompleted);
        Assert.Empty(store.Folders("slow"));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => refresh);
    }

    [Fact]
    public async Task Given_a_known_machine_When_its_next_read_times_out_Then_it_keeps_its_folders()
    {
        // Given
        var files = WithFolder("Work");
        var machine = new StoreMachine("laptop", "Laptop", "laptop", true, true, files);
        var store = new AgentFolderStore(() => [machine], readTimeout: TimeSpan.FromMilliseconds(100));
        await store.RefreshAsync();
        files.Delay = TimeSpan.FromSeconds(30);

        // When
        var refresh = store.RefreshAsync();
        var finished = await Task.WhenAny(refresh, Task.Delay(TimeSpan.FromSeconds(10))) == refresh;

        // Then
        Assert.True(finished);
        Assert.Equal("Work", Assert.Single(store.Folders("laptop")).Name);
        Assert.True(store.CanEdit("laptop"));
    }

    [Fact]
    public async Task Given_a_known_machine_When_its_read_fails_or_it_goes_offline_Then_it_drops()
    {
        // Given
        var files = WithFolder("Work");
        var online = true;
        var store = new AgentFolderStore(() => [new("laptop", "Laptop", "laptop", true, online, files)], readTimeout: TimeSpan.FromSeconds(5));
        await store.RefreshAsync();

        // When / Then
        files.Fail = (_, _) => "boom";
        await store.RefreshAsync();
        Assert.Empty(store.Folders("laptop"));
        files.Fail = null;
        await store.RefreshAsync();
        Assert.Single(store.Folders("laptop"));
        online = false;
        await store.RefreshAsync();
        Assert.Empty(store.Folders("laptop"));
    }

    [Fact]
    public async Task Given_only_some_machines_asked_for_When_refreshed_Then_the_others_are_not_read()
    {
        // Given
        var a = WithFolder("A");
        var b = WithFolder("B");
        var store = new AgentFolderStore(() => [new("a", "A", "a", true, true, a), new("b", "B", "b", false, true, b)]);

        // When
        await store.RefreshAsync(only: new HashSet<string> { "b" });

        // Then
        Assert.Empty(store.Folders("a"));
        Assert.Single(store.Folders("b"));
    }

    private static string CachePath() => Path.Combine(Path.GetTempPath(), "folders-cache-" + Guid.NewGuid().ToString("N"), "c.json");

    [Fact]
    public async Task Given_a_saved_cache_When_the_store_is_made_Then_folders_show_before_any_read_marked_from_cache()
    {
        // Given
        var path = CachePath();
        var machine = new StoreMachine("laptop", "Laptop", "laptop", true, true, WithFolder("Work"));
        await new AgentFolderStore(() => [machine], cache: new AgentFolderCache(path)).RefreshAsync();

        // When
        var fresh = new AgentFolderStore(() => [machine], cache: new AgentFolderCache(path));

        // Then
        Assert.Equal("Work", Assert.Single(fresh.Folders("laptop")).Name);
        Assert.True(fresh.IsFromCache("laptop"));
        Assert.True(fresh.CanEdit("laptop"));
    }

    [Fact]
    public async Task Given_a_cached_machine_that_is_still_offline_When_refreshed_Then_the_cached_folders_stay()
    {
        // Given
        var path = CachePath();
        var files = WithFolder("Work");
        await new AgentFolderStore(() => [new("laptop", "Laptop", "laptop", true, true, files)], cache: new AgentFolderCache(path)).RefreshAsync();
        var store = new AgentFolderStore(() => [new("laptop", "Laptop", "laptop", true, false, files)], cache: new AgentFolderCache(path));

        // When
        await store.RefreshAsync();

        // Then
        Assert.Single(store.Folders("laptop"));
    }

    [Fact]
    public async Task Given_a_cache_When_a_live_read_arrives_Then_it_replaces_the_cache_and_clears_the_mark()
    {
        // Given
        var path = CachePath();
        var files = WithFolder("Old");
        await new AgentFolderStore(() => [new("laptop", "Laptop", "laptop", true, true, files)], cache: new AgentFolderCache(path)).RefreshAsync();
        files.Put(FilePath, DocWith("New"));
        var store = new AgentFolderStore(() => [new("laptop", "Laptop", "laptop", true, true, files)], cache: new AgentFolderCache(path));
        var raised = 0;
        store.Changed += () => raised++;

        // When
        await store.RefreshAsync();

        // Then
        Assert.Equal("New", Assert.Single(store.Folders("laptop")).Name);
        Assert.False(store.IsFromCache("laptop"));
        Assert.Equal(1, raised);
        Assert.Equal("New", Assert.Single(new AgentFolderStore(() => [], cache: new AgentFolderCache(path)).Folders("laptop")).Name);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Given_a_cached_entry_When_the_live_file_is_gone_or_unreadable_Then_it_is_dropped_from_display_and_cache(bool unreadable)
    {
        // Given
        var path = CachePath();
        var files = WithFolder("Work");
        var machine = new StoreMachine("laptop", "Laptop", "laptop", true, true, files);
        await new AgentFolderStore(() => [machine], cache: new AgentFolderCache(path)).RefreshAsync();
        var store = new AgentFolderStore(() => [machine], cache: new AgentFolderCache(path));
        if (unreadable) files.Put(FilePath, "not json"); else await files.DeleteAsync(FilePath, false);

        // When
        await store.RefreshAsync();

        // Then
        Assert.Empty(store.Folders("laptop"));
        Assert.Equal(!unreadable, store.CanEdit("laptop"));
        var later = new AgentFolderStore(() => [], cache: new AgentFolderCache(path));
        Assert.Empty(later.Folders("laptop"));
        Assert.False(later.CanEdit("laptop"));
    }

    [Fact]
    public async Task Given_a_cached_state_When_a_folder_is_created_Then_it_is_applied_to_the_live_file_not_the_cache()
    {
        // Given
        var path = CachePath();
        var files = WithFolder("Cached");
        var machine = new StoreMachine("laptop", "Laptop", "laptop", true, true, files);
        await new AgentFolderStore(() => [machine], cache: new AgentFolderCache(path)).RefreshAsync();
        files.Put(FilePath, DocWith("Live"));
        var store = new AgentFolderStore(() => [machine], cache: new AgentFolderCache(path));

        // When
        await store.CreateAsync("laptop", "Extra");

        // Then
        Assert.Contains("Live", files.Read(FilePath));
        Assert.DoesNotContain("Cached", files.Read(FilePath));
        Assert.False(store.IsFromCache("laptop"));
        Assert.Equal(["Live", "Extra"], new AgentFolderStore(() => [], cache: new AgentFolderCache(path)).Folders("laptop").Select(f => f.Name));
    }

    [Fact]
    public async Task Given_a_cache_that_matches_the_live_file_When_read_Then_Changed_is_raised_once_and_the_mark_clears()
    {
        // Given
        var path = CachePath();
        var machine = new StoreMachine("laptop", "Laptop", "laptop", true, true, WithFolder("Work"));
        await new AgentFolderStore(() => [machine], cache: new AgentFolderCache(path)).RefreshAsync();
        var store = new AgentFolderStore(() => [machine], cache: new AgentFolderCache(path));
        var raised = 0;
        store.Changed += () => raised++;

        // When
        await store.RefreshAsync();
        await store.RefreshAsync();

        // Then
        Assert.Equal(1, raised);
        Assert.False(store.IsFromCache("laptop"));
    }

    [Fact]
    public async Task Given_a_cached_state_When_a_change_alters_nothing_Then_it_is_confirmed_live_and_Changed_is_raised()
    {
        // Given
        var path = CachePath();
        var machine = new StoreMachine("laptop", "Laptop", "laptop", true, true, WithFolder("Work"));
        await new AgentFolderStore(() => [machine], cache: new AgentFolderCache(path)).RefreshAsync();
        var store = new AgentFolderStore(() => [machine], cache: new AgentFolderCache(path));
        var raised = 0;
        store.Changed += () => raised++;

        // When
        await store.RenameAsync("laptop", "no-such-folder", "x");

        // Then
        Assert.False(store.IsFromCache("laptop"));
        Assert.Equal(1, raised);
    }

    [Fact]
    public void Given_a_damaged_cache_file_When_the_store_is_made_Then_it_shows_nothing_and_does_not_throw()
    {
        // Given
        var path = CachePath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{{{");

        // When
        var store = new AgentFolderStore(() => [], cache: new AgentFolderCache(path));

        // Then
        Assert.Empty(store.Folders("laptop"));
    }

    [Fact]
    public void Given_the_same_entry_saved_twice_When_the_file_was_removed_between_Then_it_is_not_written_again()
    {
        // Given
        var path = CachePath();
        var cache = new AgentFolderCache(path);
        var agents = new Dictionary<string, (string, string?)> { ["coder"] = ("/h/coder", "id1") };
        cache.Set("laptop", DocWith("Work"), agents);
        File.Delete(path);

        // When
        cache.Set("laptop", DocWith("Work"), agents);

        // Then
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(path + ".tmp"));
    }

    [Fact]
    public void Given_an_entry_When_saved_Then_it_loads_back_with_its_agents_and_leaves_no_temp_file()
    {
        // Given
        var path = CachePath();
        var cache = new AgentFolderCache(path);

        // When
        cache.Set("laptop", DocWith("Work"), new Dictionary<string, (string, string?)> { ["coder"] = ("/h/coder", "id1") });

        // Then
        var loaded = new AgentFolderCache(path).Load()["laptop"];
        Assert.Equal(new CachedAgent("/h/coder", "id1"), loaded.Agents["coder"]);
        Assert.False(File.Exists(path + ".tmp"));
    }
}
