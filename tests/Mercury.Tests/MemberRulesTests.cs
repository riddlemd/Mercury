using System.Text.Json.Nodes;
using Mercury.Core.Groups.Board;
using Mercury.Core.Groups.Store;

namespace Mercury.Tests;

public class MemberRulesTests
{
    private const string Id = "studio-1a2b3c";

    private static StoreMachine M(string id, MemoryMachineFiles files, bool online = true) => new(id, id.ToUpperInvariant(), id, false, online, files);

    private static MemberRulesItem Item(string machine, string profile, string rules) =>
        new(machine, profile, rules, MemberRulesFiles.MetaJson("Studio", Id, profile, BoardConfig.None, null));

    [Fact]
    public void Given_a_home_and_a_profile_When_the_rules_paths_are_built_Then_they_sit_under_the_groups_members_folder()
    {
        // Given / When / Then
        Assert.Equal("/h/mercury/groups/studio-1a2b3c/members/scribe.md", MemberRulesFiles.Rules("/h", Id, "scribe"));
        Assert.Equal("/h/mercury/groups/studio-1a2b3c/members/scribe.json", MemberRulesFiles.Meta("/h", Id, "scribe"));
        Assert.Equal(@"C:\h\mercury\groups\studio-1a2b3c\members", MemberRulesFiles.Dir(@"C:\h", Id));
    }

    [Fact]
    public void Given_a_group_with_a_board_When_the_meta_is_written_Then_it_names_the_board_and_the_env_names_but_no_token()
    {
        // Given
        var board = new BoardConfig(BoardKind.Vikunja, "tasks.example.com/", "7", 2, new Dictionary<string, string>());
        // When
        var meta = JsonNode.Parse(MemberRulesFiles.MetaJson("Studio", Id, "scribe", board, "bot-scribe"))!.AsObject();
        // Then
        Assert.Equal("Studio", meta["group"]!.ToString());
        Assert.Equal(Id, meta["group_id"]!.ToString());
        Assert.Equal("scribe", meta["profile"]!.ToString());
        Assert.Equal("bot-scribe", meta["user"]!.ToString());
        var b = meta["board"]!.AsObject();
        Assert.Equal("vikunja", b["kind"]!.ToString());
        Assert.Equal("https://tasks.example.com", b["url"]!.ToString());
        Assert.Equal("7", b["project"]!.ToString());
        Assert.Equal(BoardNames.TokenEnv(Id), b["token_env"]!.ToString());
        Assert.Equal(BoardNames.UrlEnv(Id), b["url_env"]!.ToString());
        Assert.Equal(BoardNames.UserEnv(Id), b["user_env"]!.ToString());
        Assert.DoesNotContain("token\":", meta.ToJsonString().Replace("token_env\":", ""));
    }

    [Fact]
    public void Given_a_group_without_a_board_When_the_meta_is_written_Then_board_is_null_and_no_user_is_named()
    {
        // Given / When
        var meta = JsonNode.Parse(MemberRulesFiles.MetaJson("Studio", Id, "scribe", BoardConfig.None, null))!.AsObject();
        // Then
        Assert.Null(meta["board"]);
        Assert.False(meta.ContainsKey("user"));
    }

    [Fact]
    public async Task Given_a_member_already_moved_to_the_plugin_When_its_rules_changed_Then_its_file_is_rewritten()
    {
        // Given
        var files = new MemoryMachineFiles("/h");
        files.Put(MemberRulesFiles.Rules("/h", Id, "scribe"), "Old rules.");
        // When
        var results = await MemberRulesSync.RefreshAsync(Id, [Item("m1", "scribe", "New rules.")], [M("m1", files)], [], CancellationToken.None);
        // Then
        Assert.Equal(RulesFileOutcome.Written, Assert.Single(results).Outcome);
        Assert.Equal("New rules.", files.Read(MemberRulesFiles.Rules("/h", Id, "scribe")));
        Assert.NotNull(files.Read(MemberRulesFiles.Meta("/h", Id, "scribe")));
    }

    [Fact]
    public async Task Given_a_member_whose_file_matches_but_for_CRLF_When_refreshed_Then_it_is_left_unchanged()
    {
        // Given: a Windows template or indented JSON carries CRLF; the machine holds the LF copy that was written
        var files = new MemoryMachineFiles("/h");
        files.Put(MemberRulesFiles.Rules("/h", Id, "scribe"), "Line one.\nLine two.\n");
        files.Put(MemberRulesFiles.Meta("/h", Id, "scribe"), "{\n  \"v\": 1\n}");
        var item = new MemberRulesItem("m1", "scribe", "Line one.\r\nLine two.\r\n", "{\r\n  \"v\": 1\r\n}");
        // When
        var results = await MemberRulesSync.RefreshAsync(Id, [item], [M("m1", files)], [], CancellationToken.None);
        // Then
        Assert.Equal(RulesFileOutcome.Unchanged, Assert.Single(results).Outcome);
    }

    [Fact]
    public async Task Given_a_member_whose_board_details_changed_When_refreshed_Then_its_details_file_is_rewritten()
    {
        // Given: same rules, but the group got a board since
        var files = new MemoryMachineFiles("/h");
        files.Put(MemberRulesFiles.Rules("/h", Id, "scribe"), "Rules.");
        files.Put(MemberRulesFiles.Meta("/h", Id, "scribe"), MemberRulesFiles.MetaJson("Studio", Id, "scribe", BoardConfig.None, null));
        var board = new BoardConfig(BoardKind.Vikunja, "https://tasks.example.com", "7", 2, new Dictionary<string, string>());
        var item = new MemberRulesItem("m1", "scribe", "Rules.", MemberRulesFiles.MetaJson("Studio", Id, "scribe", board, null));
        // When
        var results = await MemberRulesSync.RefreshAsync(Id, [item], [M("m1", files)], [], CancellationToken.None);
        // Then
        Assert.Equal(RulesFileOutcome.Written, Assert.Single(results).Outcome);
        Assert.Contains("vikunja", files.Read(MemberRulesFiles.Meta("/h", Id, "scribe")));
    }

    [Fact]
    public async Task Given_a_member_with_current_files_When_refreshed_Then_nothing_is_written()
    {
        // Given
        var files = new MemoryMachineFiles("/h");
        var item = Item("m1", "scribe", "Rules.");
        files.Put(MemberRulesFiles.Rules("/h", Id, "scribe"), "Rules.");
        files.Put(MemberRulesFiles.Meta("/h", Id, "scribe"), item.Meta);
        // When
        var results = await MemberRulesSync.RefreshAsync(Id, [item], [M("m1", files)], [], CancellationToken.None);
        // Then
        Assert.Equal(RulesFileOutcome.Unchanged, Assert.Single(results).Outcome);
        Assert.Empty(files.Writes);
    }

    [Fact]
    public async Task Given_a_member_without_a_rules_file_When_refreshed_Then_its_folder_and_files_are_written()
    {
        // Given: rules always go to rules files
        var files = new MemoryMachineFiles("/h");
        // When
        var results = await MemberRulesSync.RefreshAsync(Id, [Item("m1", "scribe", "Rules.")], [M("m1", files)], [], CancellationToken.None);
        // Then
        Assert.Equal(RulesFileOutcome.Written, Assert.Single(results).Outcome);
        Assert.Equal("Rules.", files.Read(MemberRulesFiles.Rules("/h", Id, "scribe")));
        Assert.NotNull(files.Read(MemberRulesFiles.Meta("/h", Id, "scribe")));
    }

    [Fact]
    public async Task Given_the_members_machine_is_offline_When_refreshed_Then_it_is_skipped()
    {
        // Given
        var files = new MemoryMachineFiles("/h");
        // When
        var results = await MemberRulesSync.RefreshAsync(Id, [Item("m1", "scribe", "Rules.")], [M("m1", files, online: false)], [], CancellationToken.None);
        // Then
        Assert.Equal(RulesFileOutcome.Offline, Assert.Single(results).Outcome);
    }

    [Fact]
    public async Task Given_a_write_is_refused_When_refreshed_Then_that_member_failed_and_the_next_one_is_still_written()
    {
        // Given
        var files = new MemoryMachineFiles("/h");
        files.Put(MemberRulesFiles.Rules("/h", Id, "a"), "old");
        files.Put(MemberRulesFiles.Rules("/h", Id, "b"), "old");
        files.Fail = (op, path) => op == "write" && path.EndsWith("a.md", StringComparison.Ordinal) ? "refused" : null;
        // When
        var results = await MemberRulesSync.RefreshAsync(Id, [Item("m1", "a", "new"), Item("m1", "b", "new")], [M("m1", files)], [], CancellationToken.None);
        // Then
        Assert.Equal([RulesFileOutcome.Failed, RulesFileOutcome.Written], results.Select(r => r.Outcome));
        Assert.Contains("refused", results[0].Note);
    }

    [Fact]
    public async Task Given_a_removed_members_files_When_pruned_Then_they_are_deleted_and_current_members_kept()
    {
        // Given
        var files = new MemoryMachineFiles("/h");
        files.Put(MemberRulesFiles.Rules("/h", Id, "gone"), "Rules.");
        files.Put(MemberRulesFiles.Meta("/h", Id, "gone"), "{}");
        files.Put(MemberRulesFiles.Rules("/h", Id, "scribe"), "Rules.");
        files.Put(MemberRulesFiles.Dir("/h", Id) + "/notes.txt", "a person's file");
        // When
        var results = await MemberRulesSync.RefreshAsync(Id, [Item("m1", "scribe", "Rules.")], [M("m1", files)], ["m1"], CancellationToken.None);
        // Then
        Assert.Null(files.Read(MemberRulesFiles.Rules("/h", Id, "gone")));
        Assert.Null(files.Read(MemberRulesFiles.Meta("/h", Id, "gone")));
        Assert.NotNull(files.Read(MemberRulesFiles.Rules("/h", Id, "scribe")));
        Assert.NotNull(files.Read(MemberRulesFiles.Dir("/h", Id) + "/notes.txt"));
        Assert.Contains(results, r => r is { Profile: "gone", Outcome: RulesFileOutcome.Removed });
    }

    [Fact]
    public async Task Given_a_member_on_another_machine_When_pruned_Then_the_same_profile_name_elsewhere_is_removed()
    {
        // Given: scribe is a member on m1 only; m2 still has a scribe file from before
        var one = new MemoryMachineFiles("/a");
        var two = new MemoryMachineFiles("/b");
        one.Put(MemberRulesFiles.Rules("/a", Id, "scribe"), "Rules.");
        two.Put(MemberRulesFiles.Rules("/b", Id, "scribe"), "Rules.");
        // When
        await MemberRulesSync.RefreshAsync(Id, [Item("m1", "scribe", "Rules.")], [M("m1", one), M("m2", two)], ["m1", "m2"], CancellationToken.None);
        // Then
        Assert.NotNull(one.Read(MemberRulesFiles.Rules("/a", Id, "scribe")));
        Assert.Null(two.Read(MemberRulesFiles.Rules("/b", Id, "scribe")));
    }

    [Fact]
    public async Task Given_one_member_When_its_files_are_written_directly_Then_the_folder_is_made_and_both_files_land()
    {
        // Given
        var files = new MemoryMachineFiles("/h");
        // When
        await MemberRulesSync.WriteAsync(files, Id, Item("m1", "scribe", "Rules."), CancellationToken.None);
        // Then
        Assert.Equal("Rules.", await MemberRulesSync.ReadAsync(files, Id, "scribe", CancellationToken.None));
        Assert.NotNull(files.Read(MemberRulesFiles.Meta("/h", Id, "scribe")));
        await MemberRulesSync.DeleteAsync(files, Id, "scribe", CancellationToken.None);
        Assert.Null(await MemberRulesSync.ReadAsync(files, Id, "scribe", CancellationToken.None));
        Assert.Null(files.Read(MemberRulesFiles.Meta("/h", Id, "scribe")));
    }

    [Fact]
    public void Given_a_member_with_a_permanent_id_When_its_details_file_is_written_Then_it_carries_the_agent_id_and_one_without_has_none()
    {
        // When
        var with = JsonNode.Parse(MemberRulesFiles.MetaJson("Studio", Id, "scribe", BoardConfig.None, null, agentId: "0f8e4b2a-1111-4222-8333-944455556666"))!.AsObject();
        var without = JsonNode.Parse(MemberRulesFiles.MetaJson("Studio", Id, "scribe", BoardConfig.None, null))!.AsObject();

        // Then
        Assert.Equal("0f8e4b2a-1111-4222-8333-944455556666", with["agent_id"]!.GetValue<string>());
        Assert.False(without.ContainsKey("agent_id"));
    }
}
