using Mercury.Core.Agents.Folders;

namespace Mercury.Tests;

/// <summary>The folders file as pure transforms: every change is by folder id, the name is a label, unknown fields survive.</summary>
public class AgentFolderDocTests
{
    private const string A = "11111111-1111-4111-8111-111111111111";
    private const string B = "22222222-2222-4222-8222-222222222222";
    private static readonly AgentRef Coder = new("c0de0000-0000-4000-8000-000000000001", "coder");
    private static readonly AgentRef Writer = new(null, "writer");

    private static FolderDoc Two(string nameA = "Projects", string nameB = "Projects") => FolderDoc.Empty.Create(A, nameA).Create(B, nameB);

    [Fact]
    public void Given_an_empty_document_When_a_folder_is_created_Then_it_has_the_given_id_and_name_and_no_members()
    {
        // Given
        var doc = FolderDoc.Empty;

        // When
        var next = doc.Create(A, "Projects");

        // Then
        var folder = Assert.Single(next.Folders);
        Assert.Equal((A, "Projects"), (folder.Id, folder.Name));
        Assert.Empty(folder.Members);
        Assert.Contains("\"version\": 1", next.ToText());
    }

    [Fact]
    public void Given_a_folder_with_members_When_renamed_Then_id_members_and_order_are_unchanged()
    {
        // Given
        var doc = Two("Projects", "Upkeep").Move(Coder, A).Move(Writer, A);

        // When
        var next = doc.Rename(A, "Work");

        // Then
        Assert.Equal([A, B], next.Folders.Select(f => f.Id));
        Assert.Equal("Work", next.Folders[0].Name);
        Assert.Equal([Coder.Key, "writer"], next.Folders[0].Members);
    }

    [Fact]
    public void Given_a_folder_When_renamed_to_blank_Then_the_old_name_stays()
    {
        // Given
        var doc = FolderDoc.Empty.Create(A, "Projects");

        // When
        var next = doc.Rename(A, "   ");

        // Then
        Assert.Equal("Projects", next.Folders[0].Name);
    }

    [Fact]
    public void Given_two_folders_with_the_same_name_When_one_is_deleted_by_id_Then_only_that_one_goes()
    {
        // Given
        var doc = Two().Move(Writer, B);

        // When
        var next = doc.Delete(A);

        // Then
        var left = Assert.Single(next.Folders);
        Assert.Equal(B, left.Id);
        Assert.Equal(["writer"], left.Members);
    }

    [Fact]
    public void Given_two_folders_with_the_same_name_When_an_agent_is_moved_into_the_second_Then_the_first_stays_empty()
    {
        // Given
        var doc = Two();

        // When
        var next = doc.Move(Writer, B);

        // Then
        Assert.Empty(next.Folders[0].Members);
        Assert.Equal(["writer"], next.Folders[1].Members);
    }

    [Fact]
    public void Given_an_agent_in_one_folder_When_moved_to_another_Then_it_is_in_the_second_only_and_appended()
    {
        // Given
        var doc = Two().Move(Writer, A).Move(Coder, B);

        // When
        var next = doc.Move(Writer, B);

        // Then
        Assert.Empty(next.Folders[0].Members);
        Assert.Equal([Coder.Key, "writer"], next.Folders[1].Members);
    }

    [Fact]
    public void Given_an_agent_in_a_folder_When_moved_out_Then_it_is_in_none()
    {
        // Given
        var doc = Two().Move(Writer, A);

        // When
        var next = doc.Move(Writer, null);

        // Then
        Assert.All(next.Folders, f => Assert.Empty(f.Members));
    }

    [Fact]
    public void Given_a_folder_that_was_deleted_When_an_agent_is_moved_into_it_Then_the_agent_is_left_loose_without_error()
    {
        // Given
        var doc = Two().Move(Writer, A).Delete(B);

        // When
        var next = doc.Move(Writer, B);

        // Then
        Assert.All(next.Folders, f => Assert.Empty(f.Members));
    }

    [Fact]
    public void Given_a_member_stored_by_name_When_the_agent_gets_an_id_and_moves_Then_it_is_not_listed_twice()
    {
        // Given
        var doc = Two().Move(new AgentRef(null, "coder"), A);

        // When
        var next = doc.Move(Coder, A);

        // Then
        Assert.Equal([Coder.Key], next.Folders[0].Members);
    }

    [Fact]
    public void Given_three_members_When_reordered_with_one_hidden_Then_the_shown_ones_follow_the_new_order_and_the_hidden_one_stays_in_the_file()
    {
        // Given
        var hidden = new AgentRef(null, "gone");
        var doc = Two().Move(Writer, A).Move(hidden, A).Move(Coder, A);

        // When
        var next = doc.ReorderMembers(A, [Coder, Writer]);

        // Then
        Assert.Equal([Coder.Key, "writer", "gone"], next.Folders[0].Members);
    }

    [Fact]
    public void Given_two_folders_When_reordered_by_id_Then_the_order_changes_and_nothing_else()
    {
        // Given
        var doc = Two("Projects", "Upkeep").Move(Writer, B);

        // When
        var next = doc.ReorderFolders([B, A]);

        // Then
        Assert.Equal([B, A], next.Folders.Select(f => f.Id));
        Assert.Equal(["writer"], next.Folders[0].Members);
    }

    [Fact]
    public void Given_a_member_stored_by_profile_name_When_the_profile_is_renamed_Then_it_follows_in_place()
    {
        // Given
        var doc = Two().Move(Coder, A).Move(Writer, A);

        // When
        var next = doc.RenameMember("writer", "author");

        // Then
        Assert.Equal([Coder.Key, "author"], next.Folders[0].Members);
    }

    [Fact]
    public void Given_an_agent_in_a_folder_When_it_is_forgotten_Then_it_leaves_whether_stored_by_id_or_name()
    {
        // Given
        var doc = Two().Move(new AgentRef(null, "coder"), A).Move(Writer, B);

        // When
        var next = doc.Forget(Coder).Forget(Writer);

        // Then
        Assert.All(next.Folders, f => Assert.Empty(f.Members));
    }

    [Fact]
    public void Given_a_file_with_fields_this_version_does_not_know_When_changed_Then_they_are_kept()
    {
        // Given
        var text = "{\"version\":1,\"sync\":{\"rev\":7},\"folders\":[{\"id\":\"" + A + "\",\"name\":\"Projects\",\"color\":\"blue\",\"members\":[]}]}";
        var doc = FolderDoc.Parse(text)!;

        // When
        var written = doc.Rename(A, "Work").Move(Writer, A).Create(B, "Upkeep").ToText();

        // Then
        Assert.Contains("\"rev\": 7", written);
        Assert.Contains("\"color\": \"blue\"", written);
        Assert.Contains("\"Work\"", written);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData("{\"version\":2,\"folders\":[]}")]
    [InlineData("{\"folders\":\"x\"}")]
    public void Given_text_this_version_may_not_rewrite_When_parsed_Then_it_is_refused(string text)
    {
        // When
        var doc = FolderDoc.Parse(text);

        // Then
        Assert.Null(doc);
    }

    [Fact]
    public void Given_no_file_When_parsed_Then_it_is_an_empty_document()
    {
        // When
        var doc = FolderDoc.Parse(null);

        // Then
        Assert.Empty(doc!.Folders);
    }

    [Fact]
    public void Given_an_entry_without_an_id_When_listed_Then_it_is_skipped_but_kept_in_the_file()
    {
        // Given
        var doc = FolderDoc.Parse("{\"folders\":[{\"name\":\"odd\"},{\"id\":\"" + A + "\",\"name\":\"ok\"}]}")!;

        // When
        var written = doc.Rename(A, "fine").ToText();

        // Then
        Assert.Equal([A], doc.Folders.Select(f => f.Id));
        Assert.Contains("odd", written);
    }

    [Fact]
    public void Given_a_folder_id_already_there_When_created_again_Then_there_is_still_one_folder_with_its_first_name()
    {
        // Given
        var doc = FolderDoc.Empty.Create(A, "Projects");

        // When
        var next = doc.Create(A, "Other");

        // Then
        var folder = Assert.Single(next.Folders);
        Assert.Equal("Projects", folder.Name);
    }

    [Fact]
    public void Given_a_name_with_spaces_around_it_When_renamed_Then_it_is_stored_trimmed()
    {
        // When
        var next = FolderDoc.Empty.Create(A, "Projects").Rename(A, "  Work  ");

        // Then
        Assert.Equal("Work", next.Folders[0].Name);
    }

    [Fact]
    public void Given_a_folder_with_two_members_When_an_agent_is_moved_in_at_an_index_Then_it_lands_there()
    {
        // Given
        var doc = Two().Move(Coder, A).Move(Writer, A);

        // When
        var next = doc.Move(new AgentRef(null, "tester"), A, 1);

        // Then
        Assert.Equal([Coder.Key, "tester", "writer"], next.Folders[0].Members);
    }

    [Fact]
    public void Given_three_folders_When_only_one_id_is_named_in_a_reorder_Then_the_others_follow_it_in_their_order()
    {
        // Given
        var c = "33333333-3333-4333-8333-333333333333";
        var doc = Two().Create(c, "Third");

        // When
        var next = doc.ReorderFolders([c]);

        // Then
        Assert.Equal([c, A, B], next.Folders.Select(f => f.Id));
    }

    [Fact]
    public void Given_a_profile_renamed_to_a_name_already_filed_When_followed_Then_the_name_is_listed_once()
    {
        // Given
        var doc = Two().Move(new AgentRef(null, "writer"), A).Move(new AgentRef(null, "author"), A);

        // When
        var next = doc.RenameMember("writer", "author");

        // Then
        Assert.Equal(["author"], next.Folders[0].Members);
    }
}
