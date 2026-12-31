using Mercury.Core.Agents;
using Mercury.Core.Agents.Folders;
using Mercury.Core.Groups.Store;
using Mercury.Core.Tabs;

namespace Mercury.Tests;

/// <summary>"New chat here" landing in its folder once the chat exists, and an agent's rename or delete reaching its chat folders.</summary>
public class ChatFolderFollowTests
{
    private const string Home = "/home/pat/.hermes";
    private const string CoderId = "c0de0000-0000-4000-8000-000000000001";

    private static (ChatFolderStore Store, TabStore Tabs, AgentsPageState Page, ChatFolderFollow Follow, MemoryMachineFiles Files) Make()
    {
        var files = new MemoryMachineFiles(Home);
        files.Put(Home + "/config.yaml", "x");
        files.Agents = [new MachineAgent("default", Home), new MachineAgent("coder", $"{Home}/profiles/coder"), new MachineAgent("writer", $"{Home}/profiles/writer")];
        files.Put(AgentIdFile.Path($"{Home}/profiles/coder"), AgentIdFile.Text(CoderId));
        var machine = new StoreMachine("laptop", "Laptop", "laptop", true, true, files);
        var store = new ChatFolderStore(() => [machine]);
        var tabs = new TabStore();
        var page = new AgentsPageState();
        return (store, tabs, page, new ChatFolderFollow(tabs, store, page), files);
    }

    [Fact]
    public async Task Given_New_chat_here_When_the_chat_gets_its_session_id_Then_it_is_put_in_that_folder_once()
    {
        // Given
        var (store, tabs, _, follow, files) = Make();
        await store.RefreshAsync();
        var folder = (await store.CreateAsync("laptop", "coder", "Research")).Id!;
        var tab = tabs.NewChat("coder", gateway: "laptop");
        follow.Expect(tab.Id, "laptop", "coder", folder);

        // When: it lands, then the person takes it out again and the tabs change once more
        tabs.BindSession(tab.Id, new SessionRef("coder", "s1", "laptop"));
        await follow.WhenIdleAsync();
        var landed = store.Folders("laptop", "coder")[0].Chats.ToList();
        await store.MoveAsync("laptop", "coder", "s1", null);
        var writes = files.Writes.Count;
        tabs.SetTitle(new SessionRef("coder", "s1", "laptop"), "Renamed");
        await follow.WhenIdleAsync();

        // Then
        Assert.Equal(["s1"], landed);
        Assert.Empty(store.Folders("laptop", "coder")[0].Chats);
        Assert.Equal(writes, files.Writes.Count);
    }

    [Fact]
    public async Task Given_New_chat_here_When_the_tab_closes_before_any_message_Then_nothing_is_written()
    {
        // Given
        var (store, tabs, _, follow, files) = Make();
        await store.RefreshAsync();
        var folder = (await store.CreateAsync("laptop", "coder", "Research")).Id!;
        var tab = tabs.NewChat("coder", gateway: "laptop");
        follow.Expect(tab.Id, "laptop", "coder", folder);
        var writes = files.Writes.Count;

        // When
        tabs.Close(tab.Id);
        var other = tabs.NewChat("coder", gateway: "laptop");
        tabs.BindSession(other.Id, new SessionRef("coder", "s2", "laptop"));
        await follow.WhenIdleAsync();

        // Then
        Assert.Empty(store.Folders("laptop", "coder")[0].Chats);
        Assert.Equal(writes, files.Writes.Count);
    }

    [Fact]
    public async Task Given_New_chat_here_When_the_folder_was_deleted_meanwhile_Then_the_chat_stays_loose()
    {
        // Given
        var (store, tabs, _, follow, _) = Make();
        await store.RefreshAsync();
        var folder = (await store.CreateAsync("laptop", "coder", "Research")).Id!;
        var tab = tabs.NewChat("coder", gateway: "laptop");
        follow.Expect(tab.Id, "laptop", "coder", folder);
        await store.DeleteAsync("laptop", "coder", folder);

        // When
        tabs.BindSession(tab.Id, new SessionRef("coder", "s1", "laptop"));
        await follow.WhenIdleAsync();

        // Then
        Assert.Empty(store.Folders("laptop", "coder"));
    }

    [Fact]
    public async Task Given_an_agent_filed_by_name_When_the_page_reports_its_rename_and_deletion_Then_its_chat_folders_follow_then_go()
    {
        // Given: no id can be written in its home, so it is filed by profile name
        var (store, _, page, follow, files) = Make();
        files.Fail = (op, path) => op == "write" && path.EndsWith("agent-id.json") ? "read-only" : null;
        await store.RefreshAsync();
        await store.CreateAsync("laptop", "writer", "Research");

        // When
        page.AgentRenamed("laptop", "writer", "author");
        await follow.WhenIdleAsync();
        var renamed = store.Folders("laptop", "author").Count;
        page.AgentGone("laptop", "author");
        await follow.WhenIdleAsync();

        // Then
        Assert.Equal(1, renamed);
        Assert.Empty(ChatFolderDoc.Parse(files.Read(ChatFolderStore.PathOn(Home)))!.AgentKeys);
    }
}
