using Mercury.Core.Agents;
using Mercury.Core.Agents.Folders;
using Mercury.Core.Gateway;
using Mercury.Core.Groups.Store;
using Mercury.Core.Updates;

namespace Mercury.Tests;

/// <summary>New agent here, a rename or a delete reaching the folders, and the machine menu's New folder row.</summary>
public class AgentFolderFollowTests
{
    private const string Home = "/home/pat/.hermes";

    private static (AgentFolderStore Store, AgentsPageState Page, AgentFolderFollow Follow) Make(params string[] profiles) => Make(out _, profiles);

    private static (AgentFolderStore Store, AgentsPageState Page, AgentFolderFollow Follow) Make(out MemoryMachineFiles files, params string[] profiles)
    {
        files = new MemoryMachineFiles(Home);
        files.Put(Home + "/config.yaml", "x");
        files.Agents = [.. profiles.Prepend("default").Select(p => new MachineAgent(p, p == "default" ? Home : $"{Home}/profiles/{p}"))];
        var machine = new StoreMachine("laptop", "Laptop", "laptop", true, true, files);
        var store = new AgentFolderStore(() => [machine]);
        var page = new AgentsPageState();
        return (store, page, new AgentFolderFollow(page, store));
    }

    [Fact]
    public void Given_New_agent_here_for_a_folder_When_the_page_takes_it_Then_it_has_machine_source_and_folder_id()
    {
        // Given
        var page = new AgentsPageState();

        // When
        page.RequestCreate("laptop", null, "11111111-1111-4111-8111-111111111111");
        var target = page.TakePendingCreateTarget();

        // Then
        Assert.Equal(("laptop", (string?)null, (string?)"11111111-1111-4111-8111-111111111111"), target);
        Assert.Null(page.TakePendingCreateTarget());
    }

    [Fact]
    public void Given_a_machine_plus_When_the_page_takes_it_Then_no_folder()
    {
        // Given
        var page = new AgentsPageState();

        // When
        page.RequestCreate("laptop");

        // Then
        Assert.Equal(("laptop", (string?)null, (string?)null), page.TakePendingCreateTarget());
    }

    [Fact]
    public async Task Given_a_create_for_a_folder_that_was_renamed_meanwhile_When_it_finishes_Then_the_agent_is_in_that_folder()
    {
        // Given
        var (store, _, follow) = Make("coder");
        await store.RefreshAsync();
        var id = (await store.CreateAsync("laptop", "Projects")).Id!;
        var creation = new AgentCreation("laptop", "Laptop", "coder", null, null, "") { FolderId = id };
        await store.RenameAsync("laptop", id, "Work");

        // When
        await follow.OnCreatedAsync(creation);

        // Then
        Assert.Single(store.Folders("laptop")[0].Members);
    }

    [Fact]
    public async Task Given_a_create_for_a_folder_that_was_deleted_meanwhile_When_it_finishes_Then_the_agent_stays_loose_without_error()
    {
        // Given
        var (store, _, follow) = Make("coder");
        await store.RefreshAsync();
        var id = (await store.CreateAsync("laptop", "Projects")).Id!;
        await store.DeleteAsync("laptop", id);
        var creation = new AgentCreation("laptop", "Laptop", "coder", null, null, "") { FolderId = id };

        // When
        var error = await Record.ExceptionAsync(() => follow.OnCreatedAsync(creation));

        // Then
        Assert.Null(error);
        Assert.Empty(store.Folders("laptop"));
        Assert.Equal(["default", "coder"], store.Layout("laptop", ["default", "coder"]).Loose);
    }

    [Fact]
    public async Task Given_a_create_with_no_folder_When_it_finishes_Then_nothing_is_written()
    {
        // Given
        var (store, _, follow) = Make(out var files, "coder");
        await store.RefreshAsync();

        // When
        await follow.OnCreatedAsync(new AgentCreation("laptop", "Laptop", "coder", null, null, ""));

        // Then
        Assert.Empty(store.Folders("laptop"));
        Assert.Empty(files.Writes);
    }

    [Fact]
    public async Task Given_an_agent_filed_by_name_When_the_page_reports_its_rename_Then_the_folder_follows()
    {
        // Given: no id can be written in its home, so it is filed by profile name
        var (store, page, follow) = Make(out var files, "writer");
        files.Fail = (op, path) => op == "write" && path.EndsWith("agent-id.json") ? "read-only" : null;
        await store.RefreshAsync();
        var id = (await store.CreateAsync("laptop", "Projects")).Id!;
        await store.MoveAsync("laptop", "writer", id);

        // When
        page.AgentRenamed("laptop", "writer", "author");
        await follow.WhenIdleAsync();

        // Then
        Assert.Equal(["author"], store.Folders("laptop")[0].Members);
    }

    [Fact]
    public async Task Given_a_filed_agent_When_the_page_reports_its_deletion_Then_it_leaves_the_folder()
    {
        // Given
        var (store, page, follow) = Make("writer");
        await store.RefreshAsync();
        var id = (await store.CreateAsync("laptop", "Projects")).Id!;
        await store.MoveAsync("laptop", "writer", id);

        // When
        page.AgentGone("laptop", "writer");
        await follow.WhenIdleAsync();

        // Then
        Assert.Empty(store.Folders("laptop")[0].Members);
    }

    [Fact]
    public void Given_a_folder_request_that_the_page_took_Then_the_folder_does_not_linger_for_the_next_request()
    {
        // Given
        var page = new AgentsPageState();
        page.RequestCreate("laptop", null, "11111111-1111-4111-8111-111111111111");

        // When
        page.TakePendingCreate();

        // Then
        Assert.Null(page.PendingCreateFolder);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void Given_a_machine_When_its_menu_is_built_Then_New_folder_is_listed_only_where_folders_work(bool folders, bool listed)
    {
        // Given
        var context = new MachineMenuContext("Laptop", true, true, false, true, MachineVersionStatus.None, UpdateFlowState.Idle) { Folders = folders };

        // When
        var items = MachineActions.Items(context);

        // Then
        Assert.Equal(listed, items.Any(i => i.Action == MachineAction.NewFolder && i.Enabled));
    }
}
