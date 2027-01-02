using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

public class SharedPromptHistoryTests
{
    private static JsonObject Entries(params string[] newestFirst) => new() { ["entries"] = new JsonArray([.. newestFirst.Select(e => (JsonNode)e)]) };

    private static async Task<(FakeRpc Rpc, ChatSession Session)> OpenAsync(SharedPromptHistory shared, string profile = "default", params string[] rows)
    {
        var rpc = new FakeRpc();
        rpc.Answers["session.resume"] = _ => FakeRpc.Snapshot();
        rpc.Answers["session.transcript"] = _ => FakeRpc.Page(null, rows);
        var session = new ChatSession(rpc, profile, "s1", profile == ChatHub.LaunchProfile) { SharedHistory = shared };
        await session.OpenAsync();
        return (rpc, session);
    }

    [Fact]
    public async Task Given_a_chat_with_its_own_messages_When_recall_runs_past_them_Then_the_shared_history_comes_back_oldest_first_without_the_chats_own()
    {
        // Given (Page alternates user, assistant)
        var (rpc, session) = await OpenAsync(new SharedPromptHistory(), "default", "fix the build", "ok", "run tests", "ok");
        rpc.Answers["prompt.history.list"] = _ => Entries("run tests", "typed in the tui", "fix the build", "typed in the cli");

        // When
        var older = await session.SharedPromptHistoryAsync();

        // Then
        Assert.Equal(["typed in the cli", "typed in the tui"], older);
    }

    [Fact]
    public async Task Given_a_chat_of_another_agent_When_the_shared_history_is_read_Then_it_names_that_agent()
    {
        // Given
        var (rpc, session) = await OpenAsync(new SharedPromptHistory(), "work");
        rpc.Answers["prompt.history.list"] = _ => Entries("a");

        // When
        await session.SharedPromptHistoryAsync();

        // Then
        Assert.Equal("work", rpc.Last("prompt.history.list")["profile"]?.ToString());
    }

    [Fact]
    public async Task Given_the_history_was_read_a_moment_ago_When_recall_asks_again_Then_the_cache_answers_without_a_second_read()
    {
        // Given
        var now = DateTimeOffset.UtcNow;
        var shared = new SharedPromptHistory(() => now);
        var rpc = new FakeRpc();
        rpc.Answers["prompt.history.list"] = _ => Entries("one");
        await shared.EntriesAsync(rpc, "default", true);

        // When
        now += TimeSpan.FromSeconds(30);
        var again = await shared.EntriesAsync(rpc, "default", true);
        now += SharedPromptHistory.RefreshAfter;
        await shared.EntriesAsync(rpc, "default", true);

        // Then
        Assert.Equal(["one"], again);
        Assert.Equal(2, rpc.Calls.Count(c => c.Method == "prompt.history.list"));
    }

    [Fact]
    public async Task Given_an_older_gateway_When_the_history_is_asked_for_Then_it_is_empty_and_never_asked_again_on_that_connection()
    {
        // Given
        var shared = new SharedPromptHistory();
        var rpc = new FakeRpc();
        rpc.Failures["prompt.history.list"] = new GatewayRpcException("prompt.history.list", -32601, "unknown_method");
        rpc.Failures["prompt.history.add"] = new GatewayRpcException("prompt.history.add", -32601, "unknown_method");

        // When
        var first = await shared.EntriesAsync(rpc, "default", true);
        var second = await shared.EntriesAsync(rpc, "default", true);
        await shared.RememberAsync(rpc, "default", true, "hello");

        // Then
        Assert.Empty(first);
        Assert.Empty(second);
        Assert.Single(rpc.Calls, c => c.Method == "prompt.history.list");
        Assert.DoesNotContain(rpc.Calls, c => c.Method == "prompt.history.add");
    }

    [Fact]
    public async Task Given_a_login_that_is_not_the_machines_owner_When_the_history_is_asked_for_Then_it_is_empty_and_not_asked_again()
    {
        // Given
        var shared = new SharedPromptHistory();
        var rpc = new FakeRpc();
        rpc.Failures["prompt.history.list"] = new GatewayRpcException("prompt.history.list", 4003, "permission_denied", new JsonObject { ["reason"] = "permission_denied" });

        // When
        await shared.EntriesAsync(rpc, "default", true);
        var again = await shared.EntriesAsync(rpc, "default", true);

        // Then
        Assert.Empty(again);
        Assert.Single(rpc.Calls, c => c.Method == "prompt.history.list");
    }

    [Fact]
    public async Task Given_an_older_gateway_When_the_machine_reconnects_Then_the_new_connection_is_asked_afresh()
    {
        // Given
        var shared = new SharedPromptHistory();
        var old = new FakeRpc();
        old.Failures["prompt.history.list"] = new GatewayRpcException("prompt.history.list", -32601, "unknown_method");
        await shared.EntriesAsync(old, "default", true);
        var fresh = new FakeRpc();
        fresh.Answers["prompt.history.list"] = _ => Entries("after the update");

        // When
        var entries = await shared.EntriesAsync(fresh, "default", true);

        // Then
        Assert.Equal(["after the update"], entries);
    }

    [Fact]
    public async Task Given_a_typed_message_When_it_is_sent_Then_it_is_added_to_the_owners_history_and_recalled_from_the_cache_in_other_chats()
    {
        // Given
        var shared = new SharedPromptHistory();
        var (rpc, session) = await OpenAsync(shared, "work");
        rpc.Answers["prompt.history.list"] = _ => Entries("older");
        rpc.Answers["prompt.history.add"] = _ => new JsonObject { ["ok"] = true, ["remembered"] = true };
        await shared.EntriesAsync(rpc, "work", false);

        // When
        await session.RememberTypedAsync("  deploy it  ");

        // Then
        var add = rpc.Last("prompt.history.add");
        Assert.Equal(("deploy it", "work"), (add["text"]?.ToString(), add["profile"]?.ToString()));
        Assert.Equal(["deploy it", "older"], await shared.EntriesAsync(rpc, "work", false));
    }

    [Fact]
    public async Task Given_a_prompt_the_owner_left_out_When_it_is_sent_Then_recall_never_offers_it()
    {
        // Given
        var shared = new SharedPromptHistory();
        var rpc = new FakeRpc();
        rpc.Answers["prompt.history.list"] = _ => Entries("older");
        rpc.Answers["prompt.history.add"] = _ => new JsonObject { ["ok"] = true, ["remembered"] = false };
        await shared.EntriesAsync(rpc, "default", true);

        // When
        await shared.RememberAsync(rpc, "default", true, "token sk-live-abc");

        // Then
        Assert.Equal(["older"], await shared.EntriesAsync(rpc, "default", true));
    }

    [Fact]
    public async Task Given_a_reconnecting_machine_or_a_hidden_chat_When_text_is_sent_Then_nothing_is_added()
    {
        // Given
        var shared = new SharedPromptHistory();
        var (rpc, session) = await OpenAsync(shared);
        var hiddenRpc = new FakeRpc();
        var hidden = new ChatSession(hiddenRpc, "default", null, true, hidden: true) { SharedHistory = shared };
        session.SetConnectionNote("Reconnecting…");

        // When
        await session.RememberTypedAsync("while offline");
        await hidden.RememberTypedAsync("self-check prompt");

        // Then
        Assert.DoesNotContain(rpc.Calls, c => c.Method == "prompt.history.add");
        Assert.DoesNotContain(hiddenRpc.Calls, c => c.Method == "prompt.history.add");
    }

    [Fact]
    public void Given_shared_entries_newest_first_When_the_older_ones_are_picked_Then_the_chats_own_are_dropped_and_the_order_is_oldest_first()
    {
        // Given
        IReadOnlyList<string> shared = ["c", "b", "own", "a"];

        // When
        var older = SharedPromptHistory.Older(shared, ["own"]);

        // Then
        Assert.Equal(["a", "b", "c"], older);
    }
}
