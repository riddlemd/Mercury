using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;
using Mercury.Core.Sessions;
using Mercury.Core.Tabs;

namespace Mercury.Tests;

public class SessionActionsTests
{
    private static (FakeRpc Rpc, SessionActions Actions, List<(string Profile, string Path)> Reads) Make(string? snapshot = """{"runtime_revision":7,"runtime_generation":2}""")
    {
        var rpc = new FakeRpc();
        var reads = new List<(string, string)>();
        var actions = new SessionActions(rpc, (profile, path, _) =>
        {
            reads.Add((profile, path));
            return Task.FromResult(snapshot is null ? null : JsonNode.Parse(snapshot));
        });
        return (rpc, actions, reads);
    }

    private static JsonObject Mutate(FakeRpc rpc) => rpc.Last("session.mutate");

    [Fact]
    public async Task Given_a_chat_When_pinned_Then_a_sidebar_mutation_carries_the_snapshot_fences()
    {
        // Given
        var (rpc, actions, reads) = Make();

        // When
        await actions.SetPinnedAsync("default", "s1", true);

        // Then
        var sent = Mutate(rpc);
        Assert.Equal(("default", "/api/sessions/s1/mutation-snapshot"), Assert.Single(reads));
        Assert.Equal(("s1", "sidebar", 7L, 2L), (sent["session_id"]!.GetValue<string>(), sent["operation"]!.GetValue<string>(),
            sent["expected_revision"]!.GetValue<long>(), sent["expected_generation"]!.GetValue<long>()));
        Assert.Equal("""{"pinned":true}""", sent["payload"]!.ToJsonString());
        Assert.False(sent.ContainsKey("profile"));
        Assert.False(string.IsNullOrEmpty(sent["request_id"]?.GetValue<string>()));
    }

    [Fact]
    public async Task Given_a_chat_of_another_profile_When_acted_on_Then_the_request_names_that_profile()
    {
        // Given
        var (rpc, actions, reads) = Make();

        // When
        await actions.SetUnreadAsync("coder", "s2", false);

        // Then
        Assert.Equal("coder", Mutate(rpc)["profile"]!.GetValue<string>());
        Assert.Equal("coder", reads[0].Profile);
        Assert.Equal("""{"unread":false}""", Mutate(rpc)["payload"]!.ToJsonString());
    }

    [Fact]
    public async Task Given_no_snapshot_row_When_mutated_Then_revision_zero_and_no_generation_are_sent()
    {
        // Given
        var (rpc, actions, _) = Make(snapshot: """{"exists":false,"runtime_revision":0,"runtime_generation":null}""");

        // When
        await actions.RenameAsync("default", "s1", "  Release notes ");

        // Then
        var sent = Mutate(rpc);
        Assert.Equal(0L, sent["expected_revision"]!.GetValue<long>());
        Assert.False(sent.ContainsKey("expected_generation"));
        Assert.Equal(("rename", """{"title":"Release notes"}"""), (sent["operation"]!.GetValue<string>(), sent["payload"]!.ToJsonString()));
    }

    [Fact]
    public async Task Given_the_snapshot_route_answers_nothing_When_mutated_Then_revision_zero_is_sent()
    {
        // Given
        var (rpc, actions, _) = Make(snapshot: null);

        // When
        await actions.DeleteAsync("default", "s1");

        // Then
        Assert.Equal(0L, Mutate(rpc)["expected_revision"]!.GetValue<long>());
    }

    [Theory]
    [InlineData(true, """{"archived":true,"pinned":false}""")]
    [InlineData(false, """{"archived":false}""")]
    public async Task Given_a_chat_When_archived_or_restored_Then_archiving_also_unpins(bool archived, string payload)
    {
        // Given
        var (rpc, actions, _) = Make();

        // When
        await actions.SetArchivedAsync("default", "s1", archived);

        // Then
        Assert.Equal(payload, Mutate(rpc)["payload"]!.ToJsonString());
    }

    [Fact]
    public async Task Given_a_chat_When_deleted_Then_the_delete_operation_has_an_empty_payload()
    {
        // Given
        var (rpc, actions, _) = Make();

        // When
        await actions.DeleteAsync("default", "s1");

        // Then
        Assert.Equal(("delete", "{}"), (Mutate(rpc)["operation"]!.GetValue<string>(), Mutate(rpc)["payload"]!.ToJsonString()));
    }

    [Fact]
    public async Task Given_a_branch_receipt_When_branched_Then_the_new_chat_id_comes_back()
    {
        // Given
        var (rpc, actions, _) = Make();
        rpc.Answers["session.mutate"] = _ => new JsonObject { ["branched_session_id"] = "s9" };

        // When
        var id = await actions.BranchAsync("default", "s1");

        // Then
        Assert.Equal(("s9", "branch"), (id, Mutate(rpc)["operation"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Given_a_branch_receipt_without_an_id_When_branched_Then_it_fails()
    {
        // Given
        var (_, actions, _) = Make();

        // When / Then
        await Assert.ThrowsAsync<GatewayRpcException>(() => actions.BranchAsync("default", "s1"));
    }

    [Fact]
    public async Task Given_an_export_When_asked_Then_markdown_is_requested_and_the_name_loses_any_folder()
    {
        // Given
        var (rpc, actions, _) = Make();
        rpc.Answers["session.export"] = _ => new JsonObject { ["filename"] = "../../etc/chat.md", ["content"] = "# Chat" };

        // When
        var export = await actions.ExportAsync("coder", "s1");

        // Then
        Assert.Equal(("chat.md", "# Chat"), (export.FileName, export.Content));
        var sent = rpc.Last("session.export");
        Assert.Equal(("s1", "md", "coder"), (sent["session_id"]!.GetValue<string>(), sent["format"]!.GetValue<string>(), sent["profile"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Given_an_export_without_a_name_When_asked_Then_a_name_is_made_from_the_id()
    {
        // Given
        var (rpc, actions, _) = Make();
        rpc.Answers["session.export"] = _ => new JsonObject { ["content"] = "x" };

        // When
        var export = await actions.ExportAsync("default", "s1");

        // Then
        Assert.Equal("hermes-s1.md", export.FileName);
    }

    [Fact]
    public void Given_the_launch_profile_When_a_terminal_script_is_built_Then_it_resumes_the_chat_in_the_tui()
    {
        // Given / When
        var script = TerminalScript.Build("/opt/hermes", "default", "local-ab12");

        // Then
        Assert.Equal("#!/bin/sh\ncd \"$HOME\" || exit 1\nexec '/opt/hermes' --tui --resume 'local-ab12'\n", script);
    }

    [Fact]
    public void Given_another_profile_When_a_terminal_script_is_built_Then_it_names_the_profile()
    {
        // Given / When
        var script = TerminalScript.Build("/opt/her'mes", "coder", "s1");

        // Then
        Assert.Contains("exec '/opt/her'\\''mes' --profile 'coder' --tui --resume 's1'", script);
    }

    [Theory]
    [InlineData("default", "s1; rm -rf ~")]
    [InlineData("default", "-s1")]
    [InlineData("a b", "s1")]
    [InlineData("default", "")]
    public void Given_an_id_or_profile_that_is_not_a_plain_token_When_a_script_is_built_Then_there_is_none(string profile, string id)
    {
        // Given / When / Then
        Assert.Null(TerminalScript.Build("/opt/hermes", profile, id));
    }
}

public class ChatHubWindowsTests
{
    [Fact]
    public void Given_a_detached_windows_tabs_When_attached_Then_its_tabs_are_announced_ready()
    {
        // Given
        var main = new TabStore();
        var gateway = new GatewayService(new GatewayTarget.Local(), new GatewayConnector(new EndpointCache(Path.GetTempFileName())));
        using var hub = new ChatHub(gateway, main);
        var detached = new TabStore();
        var tab = detached.OpenSession(new SessionRef("default", "s1"), "x");
        var ready = new List<Guid>();
        hub.SessionReady += ready.Add;

        // When
        hub.Attach(detached);

        // Then
        Assert.Contains(tab.Id, ready);
    }
}
