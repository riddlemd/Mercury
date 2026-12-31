using Mercury.Core.Agents.Folders;

namespace Mercury.Tests;

/// <summary>The chat folders file as pure transforms: folders per agent (by permanent id, else profile name), every change by folder id,
/// unknown fields kept.</summary>
public class ChatFolderDocTests
{
    private const string A = "11111111-1111-4111-8111-111111111111";
    private const string B = "22222222-2222-4222-8222-222222222222";
    private const string CoderId = "c0de0000-0000-4000-8000-000000000001";
    private static readonly AgentRef Coder = new(CoderId, "coder");
    private static readonly AgentRef Writer = new(null, "writer");

    private static ChatFolderDoc Two(AgentRef agent) => ChatFolderDoc.Empty.Create(agent, A, "Research").Create(agent, B, "Bugs");

    [Fact]
    public void Given_no_file_When_parsed_Then_it_is_an_empty_document_with_no_folders()
    {
        // Given
        string? text = null;

        // When
        var doc = ChatFolderDoc.Parse(text);

        // Then
        Assert.NotNull(doc);
        Assert.Empty(doc.FoldersOf(Coder));
        Assert.Empty(doc.AgentKeys);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[1, 2]")]
    [InlineData("{\"version\": 2, \"agents\": {}}")]
    [InlineData("{\"version\": 1, \"agents\": []}")]
    public void Given_a_file_this_Mercury_may_not_rewrite_When_parsed_Then_it_is_refused(string text)
    {
        // Given / When
        var doc = ChatFolderDoc.Parse(text);

        // Then
        Assert.Null(doc);
    }

    [Fact]
    public void Given_a_file_with_unknown_fields_When_a_folder_is_renamed_Then_every_unknown_field_survives()
    {
        // Given
        var text = $$$$"""
            {"version": 1, "extra": {"keep": true}, "agents": {"{{{{CoderId}}}}": {"pinned": "x", "folders": [{"id": "{{{{A}}}}", "name": "Research", "color": "teal", "chats": ["s1"]}]}}}
            """;
        var doc = ChatFolderDoc.Parse(text)!;

        // When
        var next = doc.Rename(Coder, A, "Reading");

        // Then
        var written = next.ToText();
        Assert.Contains("\"extra\"", written);
        Assert.Contains("\"pinned\": \"x\"", written);
        Assert.Contains("\"color\": \"teal\"", written);
        Assert.Equal("Reading", next.FoldersOf(Coder)[0].Name);
        Assert.Equal(["s1"], next.FoldersOf(Coder)[0].Chats);
    }

    [Fact]
    public void Given_a_file_with_no_version_When_written_Then_version_comes_first()
    {
        // Given
        var doc = ChatFolderDoc.Parse("{\"agents\": {}}")!;

        // When
        var text = doc.ToText();

        // Then
        Assert.StartsWith("{\n  \"version\": 1", text.Replace("\r\n", "\n"));
    }

    [Fact]
    public void Given_folders_filed_by_id_When_read_for_the_agent_Then_they_are_found_by_id_whatever_the_case()
    {
        // Given
        var doc = ChatFolderDoc.Parse($$$$"""{"version": 1, "agents": {"{{{{CoderId.ToUpperInvariant()}}}}": {"folders": [{"id": "{{{{A}}}}", "name": "Research", "chats": []}]}}}""")!;

        // When
        var folders = doc.FoldersOf(Coder);

        // Then
        Assert.Equal([A], folders.Select(f => f.Id));
        Assert.Empty(doc.FoldersOf(new AgentRef(null, "coder")));
    }

    [Fact]
    public void Given_folders_filed_by_profile_name_When_the_agent_has_an_id_Then_the_name_entry_is_the_fallback()
    {
        // Given
        var doc = ChatFolderDoc.Parse($$$$"""{"version": 1, "agents": {"coder": {"folders": [{"id": "{{{{A}}}}", "name": "Research", "chats": []}]}}}""")!;

        // When
        var folders = doc.FoldersOf(Coder);

        // Then
        Assert.Equal([A], folders.Select(f => f.Id));
    }

    [Fact]
    public void Given_entries_under_both_id_and_name_When_read_Then_the_id_entry_wins()
    {
        // Given
        var doc = ChatFolderDoc.Parse($$$$"""{"version": 1, "agents": {"coder": {"folders": [{"id": "{{{{B}}}}", "name": "Old", "chats": []}]}, "{{{{CoderId}}}}": {"folders": [{"id": "{{{{A}}}}", "name": "New", "chats": []}]}}}""")!;

        // When
        var folders = doc.FoldersOf(Coder);

        // Then
        Assert.Equal(["New"], folders.Select(f => f.Name));
    }

    [Fact]
    public void Given_an_agent_When_two_folders_are_created_Then_they_are_kept_in_order_under_its_id_and_a_repeat_id_is_ignored()
    {
        // Given
        var doc = ChatFolderDoc.Empty;

        // When
        var next = doc.Create(Coder, A, "Research").Create(Coder, B, "Bugs").Create(Coder, A, "Again");

        // Then
        Assert.Equal([("Research", A), ("Bugs", B)], next.FoldersOf(Coder).Select(f => (f.Name, f.Id)));
        Assert.Equal([CoderId], next.AgentKeys);
        Assert.Empty(next.FoldersOf(Writer));
    }

    [Fact]
    public void Given_an_agent_with_no_id_When_a_folder_is_created_Then_it_is_filed_under_the_profile_name()
    {
        // Given / When
        var next = ChatFolderDoc.Empty.Create(Writer, A, "Research");

        // Then
        Assert.Equal(["writer"], next.AgentKeys);
        Assert.Single(next.FoldersOf(Writer));
    }

    [Fact]
    public void Given_a_folder_When_renamed_Then_its_id_and_chats_stay_and_a_blank_name_keeps_the_old_one()
    {
        // Given
        var doc = Two(Coder).Move(Coder, "s1", A);

        // When
        var renamed = doc.Rename(Coder, A, "  Reading  ");
        var blank = renamed.Rename(Coder, A, "   ");

        // Then
        Assert.Equal(("Reading", A, "s1"), (blank.FoldersOf(Coder)[0].Name, blank.FoldersOf(Coder)[0].Id, string.Join(",", blank.FoldersOf(Coder)[0].Chats)));
        Assert.Same(renamed, blank);
    }

    [Fact]
    public void Given_a_folder_holding_chats_When_deleted_Then_only_it_goes_and_its_chats_are_in_no_folder()
    {
        // Given
        var doc = Two(Coder).Move(Coder, "s1", A).Move(Coder, "s2", B);

        // When
        var next = doc.Delete(Coder, A);

        // Then
        var left = Assert.Single(next.FoldersOf(Coder));
        Assert.Equal((B, "s2"), (left.Id, string.Join(",", left.Chats)));
        Assert.Null(ChatFolderView.FolderOf(next.FoldersOf(Coder), "s1"));
    }

    [Fact]
    public void Given_a_chat_in_one_folder_When_moved_to_another_Then_it_is_only_in_the_new_one_at_the_end()
    {
        // Given
        var doc = Two(Coder).Move(Coder, "s1", A).Move(Coder, "s2", B);

        // When
        var next = doc.Move(Coder, "s1", B);

        // Then
        Assert.Empty(next.FoldersOf(Coder)[0].Chats);
        Assert.Equal(["s2", "s1"], next.FoldersOf(Coder)[1].Chats);
    }

    [Fact]
    public void Given_a_folder_When_a_chat_is_moved_in_at_an_index_Then_it_lands_there_and_the_index_is_clamped()
    {
        // Given
        var doc = Two(Coder).Move(Coder, "s1", A).Move(Coder, "s2", A);

        // When
        var first = doc.Move(Coder, "s3", A, 0);
        var past = doc.Move(Coder, "s3", A, 99);

        // Then
        Assert.Equal(["s3", "s1", "s2"], first.FoldersOf(Coder)[0].Chats);
        Assert.Equal(["s1", "s2", "s3"], past.FoldersOf(Coder)[0].Chats);
    }

    [Fact]
    public void Given_a_chat_in_a_folder_When_moved_to_no_folder_or_a_folder_that_is_gone_Then_it_is_loose()
    {
        // Given
        var doc = Two(Coder).Move(Coder, "s1", A);

        // When
        var removed = doc.Move(Coder, "s1", null);
        var gone = doc.Move(Coder, "s1", "33333333-3333-4333-8333-333333333333");

        // Then
        Assert.All(removed.FoldersOf(Coder), f => Assert.Empty(f.Chats));
        Assert.All(gone.FoldersOf(Coder), f => Assert.Empty(f.Chats));
    }

    [Fact]
    public void Given_an_agent_with_no_entry_When_a_chat_is_taken_out_or_a_folder_renamed_Then_the_document_is_unchanged()
    {
        // Given
        var doc = Two(Coder);

        // When
        var moved = doc.Move(Writer, "s1", null);
        var renamed = doc.Rename(Writer, A, "Other");

        // Then
        Assert.Same(doc, moved);
        Assert.Same(doc, renamed);
        Assert.DoesNotContain("writer", doc.ToText());
    }

    [Fact]
    public void Given_folders_filed_by_name_When_the_agent_with_an_id_changes_them_Then_the_entry_moves_to_its_id_in_place_with_its_fields()
    {
        // Given
        var doc = ChatFolderDoc.Parse($$$$"""{"version": 1, "agents": {"first": {"folders": []}, "coder": {"pinned": "x", "folders": [{"id": "{{{{A}}}}", "name": "Research", "chats": []}]}, "last": {"folders": []}}}""")!;

        // When
        var next = doc.Move(Coder, "s1", A);

        // Then
        Assert.Equal(["first", CoderId, "last"], next.AgentKeys);
        Assert.Contains("\"pinned\": \"x\"", next.ToText());
        Assert.Equal(["s1"], next.FoldersOf(Coder)[0].Chats);
    }

    [Fact]
    public void Given_folders_filed_by_name_When_a_change_alters_nothing_Then_the_entry_keeps_its_name_key()
    {
        // Given
        var doc = ChatFolderDoc.Parse($$$$"""{"version": 1, "agents": {"coder": {"folders": [{"id": "{{{{A}}}}", "name": "Research", "chats": ["s1"]}]}}}""")!;

        // When
        var next = doc.Move(Coder, "s1", A, 0);

        // Then
        Assert.Same(doc, next);
    }

    [Fact]
    public void Given_folders_holding_chats_that_no_longer_exist_When_pruned_Then_only_that_agents_missing_chats_go()
    {
        // Given
        var doc = Two(Coder).Move(Coder, "s1", A).Move(Coder, "gone", A).Move(Coder, "s2", B)
            .Create(Writer, "44444444-4444-4444-8444-444444444444", "Other").Move(Writer, "w1", "44444444-4444-4444-8444-444444444444");

        // When
        var next = doc.Prune(Coder, new HashSet<string> { "s1", "s2" });
        var nothing = next.Prune(Coder, new HashSet<string> { "s1", "s2" });

        // Then
        Assert.Equal(["s1"], next.FoldersOf(Coder)[0].Chats);
        Assert.Equal(["s2"], next.FoldersOf(Coder)[1].Chats);
        Assert.Equal(["w1"], next.FoldersOf(Writer)[0].Chats);
        Assert.Same(next, nothing);
    }

    [Fact]
    public void Given_folders_When_reordered_by_id_Then_the_named_come_first_and_the_rest_keep_their_order()
    {
        // Given
        var doc = Two(Coder).Create(Coder, "33333333-3333-4333-8333-333333333333", "Notes");

        // When
        var next = doc.ReorderFolders(Coder, [B]);

        // Then
        Assert.Equal(["Bugs", "Research", "Notes"], next.FoldersOf(Coder).Select(f => f.Name));
    }

    [Fact]
    public void Given_an_agent_filed_by_its_profile_name_When_the_agent_is_renamed_Then_its_folders_follow_the_new_name()
    {
        // Given
        var doc = Two(Writer).Move(Writer, "s1", A);

        // When
        var next = doc.RenameAgent("writer", "author");

        // Then
        Assert.Empty(next.FoldersOf(Writer));
        Assert.Equal(["s1"], next.FoldersOf(new AgentRef(null, "author"))[0].Chats);
    }

    [Fact]
    public void Given_an_agent_with_folders_under_id_and_name_When_forgotten_Then_both_entries_go_and_others_stay()
    {
        // Given
        var doc = Two(Coder).Create(new AgentRef(null, "coder"), A, "Old").Create(Writer, B, "Bugs");

        // When
        var next = doc.Forget(Coder);

        // Then
        Assert.Equal(["writer"], next.AgentKeys);
    }

    [Fact]
    public void Given_a_malformed_folder_entry_When_read_and_changed_Then_it_is_not_listed_but_stays_in_the_file()
    {
        // Given
        var doc = ChatFolderDoc.Parse($$$$"""{"version": 1, "agents": {"{{{{CoderId}}}}": {"folders": [{"name": "No id"}, {"id": "  ", "name": "Blank id"}, {"id": "{{{{A}}}}", "name": "Research", "chats": ["s1", 3, ""]}]}}}""")!;

        // When
        var next = doc.Rename(Coder, A, "Reading");

        // Then
        var folder = Assert.Single(next.FoldersOf(Coder));
        Assert.Equal(["s1"], folder.Chats);
        Assert.Contains("No id", next.ToText());
        Assert.Contains("Blank id", next.ToText());
    }

    [Fact]
    public void Given_an_agent_filed_by_name_When_renamed_to_a_name_that_already_has_folders_Then_nothing_is_merged_or_lost()
    {
        // Given
        var doc = Two(Writer).Create(new AgentRef(null, "author"), "33333333-3333-4333-8333-333333333333", "Notes");

        // When
        var next = doc.RenameAgent("writer", "author");

        // Then
        Assert.Same(doc, next);
    }
}
