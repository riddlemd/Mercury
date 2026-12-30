using Mercury.Core.Agents.Folders;
using Mercury.Core.Shell;

namespace Mercury.Tests;

/// <summary>Which shown agents sit in which folder, and a folder's open state kept per computer by host and folder id.</summary>
public class AgentFolderLayoutTests
{
    private const string A = "11111111-1111-4111-8111-111111111111";
    private const string B = "22222222-2222-4222-8222-222222222222";
    private const string CoderId = "c0de0000-0000-4000-8000-000000000001";

    private static AgentFolder Folder(string id, string name, params string[] members) => new(id, name, members);

    [Fact]
    public void Given_members_stored_by_id_and_by_name_When_resolved_Then_each_lists_its_agent_in_member_order()
    {
        // Given
        var folders = new[] { Folder(A, "Projects", "writer", CoderId) };
        var agents = new (string, string?)[] { ("coder", CoderId), ("writer", null), ("tester", null) };

        // When
        var layout = FolderResolver.Resolve(folders, agents);

        // Then
        Assert.Equal(["writer", "coder"], layout.Folders[0].Profiles);
        Assert.Equal(["tester"], layout.Loose);
    }

    [Fact]
    public void Given_an_agent_renamed_since_it_was_filed_When_resolved_Then_its_id_keeps_it_in_the_folder()
    {
        // Given
        var folders = new[] { Folder(A, "Projects", CoderId) };

        // When
        var layout = FolderResolver.Resolve(folders, [("builder", CoderId)]);

        // Then
        Assert.Equal(["builder"], layout.Folders[0].Profiles);
        Assert.Empty(layout.Loose);
    }

    [Fact]
    public void Given_a_member_whose_agent_is_gone_When_resolved_Then_it_is_hidden_and_the_agent_back_shows_again()
    {
        // Given
        var folders = new[] { Folder(A, "Projects", "writer", "gone") };

        // When
        var without = FolderResolver.Resolve(folders, [("writer", null)]);
        var back = FolderResolver.Resolve(folders, [("writer", null), ("gone", null)]);

        // Then
        Assert.Equal(["writer"], without.Folders[0].Profiles);
        Assert.Equal(["writer", "gone"], back.Folders[0].Profiles);
    }

    [Fact]
    public void Given_an_agent_listed_in_two_folders_When_resolved_Then_only_the_first_shows_it()
    {
        // Given
        var folders = new[] { Folder(A, "One", "writer"), Folder(B, "Two", "writer") };

        // When
        var layout = FolderResolver.Resolve(folders, [("writer", null)]);

        // Then
        Assert.Equal(["writer"], layout.Folders[0].Profiles);
        Assert.Empty(layout.Folders[1].Profiles);
    }

    [Fact]
    public void Given_two_folders_with_the_same_name_When_one_is_closed_Then_the_other_stays_open()
    {
        // Given
        var layout = new ShellLayout();

        // When
        var next = layout.WithFolderOpen("laptop", A, false);

        // Then
        Assert.False(next.IsFolderOpen("laptop", A));
        Assert.True(next.IsFolderOpen("laptop", B));
        Assert.True(next.IsFolderOpen("studio", A));
    }

    [Fact]
    public void Given_no_choice_made_When_asked_Then_a_folder_is_open()
    {
        // When / Then
        Assert.True(new ShellLayout().IsFolderOpen("laptop", A));
    }

    [Fact]
    public void Given_a_folder_choice_When_the_layout_is_saved_and_loaded_Then_it_is_kept()
    {
        // Given
        var path = Path.Combine(Path.GetTempPath(), $"folders-{Guid.NewGuid():N}.json");
        try
        {
            var store = new ShellLayoutStore(path);
            store.Update(l => l.WithFolderOpen("laptop", A, false));

            // When
            var again = new ShellLayoutStore(path);

            // Then
            Assert.False(again.Layout.IsFolderOpen("laptop", A));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Given_a_machine_and_folder_ids_When_list_names_are_made_Then_the_folder_id_is_the_key_and_parses_back()
    {
        // When
        var list = ShellLayout.FolderList("laptop", A);

        // Then
        Assert.Equal(("laptop", A), ShellLayout.ParseFolderList(list));
        Assert.Equal("laptop", ShellLayout.ParseFoldersList(ShellLayout.FoldersList("laptop")));
        Assert.Null(ShellLayout.ParseFolderList(ShellLayout.ProfilesList("laptop")));
        Assert.Null(ShellLayout.ParseFolderList("folder:/" + A));
        Assert.Null(ShellLayout.ParseFolderList("folder:laptop/"));
    }
}
