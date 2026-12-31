using Mercury.Core.Agents;
using Mercury.Core.Shell;

namespace Mercury.Tests;

/// <summary>The agent menu's New folder row and the chats panel's list names for chat folders.</summary>
public class ChatFolderMenuTests
{
    private static AgentMenuContext Ctx(bool online = true, bool chatFolders = true) =>
        new("Coder", "Laptop", false, true, online, "/agents/coder", true, 0, false, chatFolders);

    [Fact]
    public void Given_a_machine_that_keeps_chat_folders_When_building_the_agent_menu_Then_New_folder_follows_New_chat()
    {
        // Given
        var context = Ctx();

        // When
        var items = AgentMenu.Items(context);

        // Then
        Assert.Equal([AgentMenuAction.NewChat, AgentMenuAction.NewFolder], items.Take(2).Select(i => i.Action));
        var row = items[1];
        Assert.Equal(("New folder", 0, true), (row.Label, row.Group, row.Enabled));
    }

    [Fact]
    public void Given_an_offline_machine_or_one_without_chat_folders_When_building_the_agent_menu_Then_there_is_no_New_folder()
    {
        // Given
        var offline = Ctx(online: false);
        var none = Ctx(chatFolders: false);

        // When / Then
        Assert.DoesNotContain(AgentMenu.Items(offline), i => i.Action == AgentMenuAction.NewFolder);
        Assert.DoesNotContain(AgentMenu.Items(none), i => i.Action == AgentMenuAction.NewFolder);
    }

    [Fact]
    public void Given_an_agents_chat_folders_list_When_parsed_Then_it_gives_machine_and_profile_and_is_not_an_agent_folders_list()
    {
        // Given
        var list = ShellLayout.ChatFoldersList("laptop", "coder");

        // When
        var parsed = ShellLayout.ParseChatFoldersList(list);

        // Then
        Assert.Equal(("laptop", "coder"), parsed);
        Assert.Null(ShellLayout.ParseFoldersList(list));
        Assert.Null(ShellLayout.ParseFolderList(list));
        Assert.Null(ShellLayout.ParseChatFoldersList(ShellLayout.FoldersList("laptop")));
        Assert.Null(ShellLayout.ParseChatFoldersList(ShellLayout.ChatFolderList("laptop", "coder", "11111111-1111-4111-8111-111111111111")));
    }

    [Fact]
    public void Given_a_profile_with_a_slash_on_a_remote_When_its_chat_folders_list_is_parsed_Then_the_machine_ends_at_the_first_slash()
    {
        // Given
        var list = ShellLayout.ChatFoldersList("tower", "a/b");

        // When
        var parsed = ShellLayout.ParseChatFoldersList(list);

        // Then
        Assert.Equal(("tower", "a/b"), parsed);
    }
}
