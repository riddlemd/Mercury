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
}
