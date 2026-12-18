using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

public class BranchTests
{
    // Two stored turns: "first" (row 11) answered by a tool call and row 12, then "second" (row 13) answered by row 14.
    private static JsonObject TwoTurns() => new()
    {
        ["rows"] = new JsonArray
        {
            new JsonObject { ["role"] = "user", ["text"] = "first", ["row_id"] = 11 },
            new JsonObject { ["role"] = "tool", ["name"] = "terminal", ["tool_call_id"] = "c1" },
            new JsonObject { ["role"] = "assistant", ["text"] = "answer one", ["row_id"] = 12 },
            new JsonObject { ["role"] = "user", ["text"] = "second", ["row_id"] = 13 },
            new JsonObject { ["role"] = "assistant", ["text"] = "answer two", ["row_id"] = 14 },
        },
    };

    private static async Task<(FakeRpc Rpc, ChatSession Session)> OpenAsync()
    {
        var rpc = new FakeRpc();
        rpc.Answers["session.resume"] = _ => FakeRpc.Snapshot(generation: 3);
        rpc.Answers["session.transcript"] = _ => TwoTurns();
        rpc.Answers["session.mutate"] = _ => new JsonObject { ["branched_session_id"] = "child-1", ["copied_messages"] = 3 };
        var session = new ChatSession(rpc, "default", "s1", true);
        await session.OpenAsync();
        return (rpc, session);
    }

    private static ChatMessage Reply(ChatSession s, string text) => s.Messages.Single(m => m.Role == ChatRole.Assistant && m.PlainText == text);

    private static void Turn(ChatSession s, string id, string text, long? finalRow = null)
    {
        s.HandleEvent(new GatewayEvent("message.start", "s1", JsonNode.Parse($$"""{"turn_id":"{{id}}"}""")));
        var complete = new JsonObject { ["turn_id"] = id, ["status"] = "complete", ["text"] = text };
        if (finalRow is { } row) complete["persisted_turn"] = new JsonObject { ["final_assistant_row_id"] = row };
        s.HandleEvent(new GatewayEvent("message.complete", "s1", complete));
    }

    [Fact]
    public async Task Given_an_earlier_reply_When_branched_Then_a_branch_mutation_keeps_rows_through_that_reply_and_this_chat_stays()
    {
        // Given
        var (rpc, session) = await OpenAsync();

        // When
        var (child, problem) = await session.BranchAsync(Reply(session, "answer one"));

        // Then
        Assert.Null(problem);
        Assert.Equal("child-1", child);
        var mutate = rpc.Last("session.mutate");
        Assert.Equal("branch", mutate["operation"]!.GetValue<string>());
        Assert.Equal("""{"through_message_id":12}""", mutate["payload"]!.ToJsonString());
        Assert.Equal(3L, mutate["expected_generation"]!.GetValue<long>());
        Assert.Equal("s1", mutate["session_id"]!.GetValue<string>());
        Assert.Equal(4, session.Messages.Count);
    }

    [Fact]
    public async Task Given_a_running_turn_When_branched_Then_it_asks_to_stop_first_and_sends_nothing()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        session.HandleEvent(new GatewayEvent("message.start", "s1", JsonNode.Parse("""{"turn_id":"t9"}""")));

        // When
        var (child, problem) = await session.BranchAsync(Reply(session, "answer one"));

        // Then
        Assert.Equal((null, ChatSession.BranchStopCurrent), (child, problem));
        Assert.DoesNotContain(rpc.Calls, c => c.Method == "session.mutate");
    }

    [Fact]
    public async Task Given_a_reply_that_finished_here_with_its_stored_row_When_branched_Then_that_row_is_the_boundary()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        await session.SendAsync("third");
        Turn(session, "t1", "answer three", finalRow: 27);
        var reads = rpc.Calls.Count(c => c.Method == "session.transcript");

        // When
        await session.BranchAsync(Reply(session, "answer three"));

        // Then
        Assert.Equal(27L, rpc.Last("session.mutate")["payload"]!["through_message_id"]!.GetValue<long>());
        Assert.Equal(reads, rpc.Calls.Count(c => c.Method == "session.transcript"));
    }

    [Fact]
    public async Task Given_a_reply_that_finished_here_without_a_row_When_branched_Then_its_stored_row_is_found_by_place_and_text()
    {
        // Given: "ok" answered here twice; the store holds them as rows 32 and 34
        var (rpc, session) = await OpenAsync();
        foreach (var turn in new[] { "t1", "t2" })
        {
            await session.SendAsync("same");
            Turn(session, turn, "ok");
        }
        var first = session.Messages.First(m => m.Role == ChatRole.Assistant && m.PlainText == "ok");
        rpc.Answers["session.transcript"] = _ => new JsonObject
        {
            ["rows"] = new JsonArray
            {
                new JsonObject { ["role"] = "user", ["text"] = "same", ["row_id"] = 31 },
                new JsonObject { ["role"] = "assistant", ["text"] = "ok", ["row_id"] = 32 },
                new JsonObject { ["role"] = "user", ["text"] = "same", ["row_id"] = 33 },
                new JsonObject { ["role"] = "assistant", ["text"] = "ok", ["row_id"] = 34 },
            },
        };

        // When
        var (_, problem) = await session.BranchAsync(first);

        // Then
        Assert.Null(problem);
        Assert.Equal(32L, rpc.Last("session.mutate")["payload"]!["through_message_id"]!.GetValue<long>());
    }

    [Fact]
    public async Task Given_a_later_prompt_with_no_reply_When_an_earlier_reply_is_branched_Then_its_place_counts_replies_not_prompts()
    {
        // Given: "ok" answered here twice, then a prompt the gateway refused; the store holds the replies as 32 and 34
        var (rpc, session) = await OpenAsync();
        foreach (var turn in new[] { "t1", "t2" })
        {
            await session.SendAsync("same");
            Turn(session, turn, "ok");
        }
        rpc.Failures["prompt.submit"] = new GatewayRpcException("prompt.submit", 4001, "invalid_params");
        await session.SendAsync("refused");
        rpc.Failures.Remove("prompt.submit");
        var first = session.Messages.First(m => m.Role == ChatRole.Assistant && m.PlainText == "ok");
        rpc.Answers["session.transcript"] = _ => new JsonObject
        {
            ["rows"] = new JsonArray
            {
                new JsonObject { ["role"] = "user", ["text"] = "same", ["row_id"] = 31 },
                new JsonObject { ["role"] = "assistant", ["text"] = "ok", ["row_id"] = 32 },
                new JsonObject { ["role"] = "user", ["text"] = "same", ["row_id"] = 33 },
                new JsonObject { ["role"] = "assistant", ["text"] = "ok", ["row_id"] = 34 },
            },
        };

        // When
        await session.BranchAsync(first);

        // Then
        Assert.Equal(32L, rpc.Last("session.mutate")["payload"]!["through_message_id"]!.GetValue<long>());
    }

    [Fact]
    public async Task Given_a_later_reply_of_tools_only_When_an_earlier_reply_is_branched_Then_the_stored_tool_only_reply_keeps_its_place()
    {
        // Given: "ok" twice, then a reply that only ran a tool; stored, the last has no assistant row (so no row id)
        var (rpc, session) = await OpenAsync();
        foreach (var turn in new[] { "t1", "t2" })
        {
            await session.SendAsync("same");
            Turn(session, turn, "ok");
        }
        await session.SendAsync("go");
        Turn(session, "t3", "");
        var first = session.Messages.First(m => m.Role == ChatRole.Assistant && m.PlainText == "ok");
        rpc.Answers["session.transcript"] = _ => new JsonObject
        {
            ["rows"] = new JsonArray
            {
                new JsonObject { ["role"] = "user", ["text"] = "same", ["row_id"] = 31 },
                new JsonObject { ["role"] = "assistant", ["text"] = "ok", ["row_id"] = 32 },
                new JsonObject { ["role"] = "user", ["text"] = "same", ["row_id"] = 33 },
                new JsonObject { ["role"] = "assistant", ["text"] = "ok", ["row_id"] = 34 },
                new JsonObject { ["role"] = "user", ["text"] = "go", ["row_id"] = 35 },
                new JsonObject { ["role"] = "tool", ["name"] = "terminal", ["tool_call_id"] = "c9" },
            },
        };

        // When
        await session.BranchAsync(first);

        // Then
        Assert.Equal(32L, rpc.Last("session.mutate")["payload"]!["through_message_id"]!.GetValue<long>());
    }

    [Fact]
    public async Task Given_a_reply_the_store_does_not_hold_When_branched_Then_it_is_not_saved_yet_and_nothing_is_sent()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        await session.SendAsync("brand new");
        Turn(session, "t1", "fresh answer");

        // When
        var (_, problem) = await session.BranchAsync(Reply(session, "fresh answer"));

        // Then
        Assert.Equal(ChatSession.BranchNotSavedYet, problem);
        Assert.DoesNotContain(rpc.Calls, c => c.Method == "session.mutate");
    }

    [Fact]
    public async Task Given_a_fence_another_window_moved_When_branched_Then_the_fresh_fences_are_taken_and_it_tries_once_more()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        var first = true;
        rpc.Answers["session.mutate"] = _ =>
        {
            if (!first) return new JsonObject { ["branched_session_id"] = "child-2" };
            first = false;
            throw new GatewayRpcException("session.mutate", 4001, "revision_conflict", JsonNode.Parse("""{"reason":"revision_conflict","revision":40,"execution_generation":7}"""));
        };

        // When
        var (child, _) = await session.BranchAsync(Reply(session, "answer two"));

        // Then
        Assert.Equal("child-2", child);
        Assert.Equal((40L, 7L), (rpc.Last("session.mutate")["expected_revision"]!.GetValue<long>(), rpc.Last("session.mutate")["expected_generation"]!.GetValue<long>()));
    }

    [Fact]
    public async Task Given_a_fence_that_keeps_moving_When_branched_Then_the_second_refusal_is_told()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        rpc.Failures["session.mutate"] = new GatewayRpcException("session.mutate", 4001, "stale_generation", JsonNode.Parse("""{"reason":"stale_generation"}"""));

        // When
        var (_, problem) = await session.BranchAsync(Reply(session, "answer two"));

        // Then
        Assert.Equal("Branch failed: stale_generation", problem);
        Assert.Equal(2, rpc.Calls.Count(c => c.Method == "session.mutate"));
    }

    [Theory]
    [InlineData("invalid_params", "through_message_id is not an active row", "Branch failed: through_message_id is not an active row")]
    [InlineData("invalid_params", null, "Branch failed: invalid_params")]
    [InlineData("session_busy", null, ChatSession.BranchStopCurrent)]
    public async Task Given_a_refused_branch_When_branched_Then_the_reason_is_told(string reason, string? detail, string told)
    {
        // Given
        var (rpc, session) = await OpenAsync();
        var data = new JsonObject { ["reason"] = reason };
        if (detail is not null) data["detail"] = detail;
        rpc.Failures["session.mutate"] = new GatewayRpcException("session.mutate", 4001, reason, data);

        // When
        var (child, problem) = await session.BranchAsync(Reply(session, "answer two"));

        // Then
        Assert.Equal((null, told), (child, problem));
    }

    [Fact]
    public async Task Given_an_answer_without_a_new_chat_When_branched_Then_it_failed()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        rpc.Answers["session.mutate"] = _ => new JsonObject { ["copied_messages"] = 2 };

        // When
        var (child, problem) = await session.BranchAsync(Reply(session, "answer two"));

        // Then
        Assert.Equal((null, "Branch failed"), (child, problem));
    }

    [Fact]
    public async Task Given_a_lost_connection_When_branched_Then_it_failed_with_why()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        rpc.Failures["session.mutate"] = new GatewayDisconnectedException("socket closed");

        // When
        var (_, problem) = await session.BranchAsync(Reply(session, "answer two"));

        // Then
        Assert.Equal("Branch failed: socket closed", problem);
    }

    [Fact]
    public async Task Given_bubbles_When_asked_what_can_be_branched_Then_only_finished_replies_of_this_chat_can()
    {
        // Given
        var (_, session) = await OpenAsync();
        session.HandleEvent(new GatewayEvent("message.start", "s1", JsonNode.Parse("""{"turn_id":"t9"}""")));
        var streaming = session.Messages[^1];

        // When / Then
        Assert.True(session.CanBranch(Reply(session, "answer one")));
        Assert.False(session.CanBranch(session.Messages.First(m => m.Role == ChatRole.User)));
        Assert.False(session.CanBranch(streaming));
        Assert.False(session.CanBranch(new ChatMessage { Id = "x", Role = ChatRole.Assistant }));
        Assert.Equal((null, "Branch failed"), await session.BranchAsync(streaming));
    }
}
