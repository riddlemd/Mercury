using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

public class RewindTests
{
    // Two stored turns: "first" (row 11) answered, then "second" (row 13) answered.
    private static JsonObject TwoTurns() => new()
    {
        ["rows"] = new JsonArray
        {
            new JsonObject { ["role"] = "user", ["text"] = "first", ["row_id"] = 11 },
            new JsonObject { ["role"] = "assistant", ["text"] = "answer one", ["row_id"] = 12 },
            new JsonObject { ["role"] = "user", ["text"] = "@file:/w/notes.txt\n\nsecond\n\n[Image attached at: /g/images/shot.png]\n[screenshot]", ["row_id"] = 13 },
            new JsonObject { ["role"] = "assistant", ["text"] = "answer **two**", ["row_id"] = 14 },
        },
    };

    private static async Task<(FakeRpc Rpc, ChatSession Session)> OpenAsync()
    {
        var rpc = new FakeRpc();
        rpc.Answers["session.resume"] = _ => FakeRpc.Snapshot(generation: 3);
        rpc.Answers["session.transcript"] = _ => TwoTurns();
        rpc.Answers["session.mutate"] = _ => new JsonObject { ["revision"] = 9, ["execution_generation"] = 4, ["operation"] = "rewind" };
        rpc.Answers["prompt.submit"] = _ => new JsonObject { ["status"] = "started", ["admission_id"] = "adm-1" };
        var session = new ChatSession(rpc, "default", "s1", true);
        await session.OpenAsync();
        return (rpc, session);
    }

    private static ChatMessage User(ChatSession s, string text) => s.Messages.Single(m => m.Role == ChatRole.User && m.PlainText == text);

    [Fact]
    public async Task Given_an_earlier_message_When_edited_Then_it_is_rewound_by_row_then_the_new_text_is_sent_and_later_turns_leave()
    {
        // Given
        var (rpc, session) = await OpenAsync();

        // When
        var problem = await session.RewindAsync(User(session, "first"), "  first, better  ");

        // Then
        Assert.Null(problem);
        var mutate = rpc.Last("session.mutate");
        Assert.Equal(("rewind", 11L, 3L), (mutate["operation"]!.GetValue<string>(), mutate["payload"]!["target_message_id"]!.GetValue<long>(), mutate["expected_generation"]!.GetValue<long>()));
        Assert.Equal("first, better", rpc.Last("prompt.submit")["text"]!.GetValue<string>());
        Assert.Equal(["first, better"], session.Messages.Select(m => m.PlainText));
        Assert.Equal((9L, 4L), (session.Revision, session.ExecutionGeneration));
        Assert.True(rpc.Calls.ToList().FindIndex(c => c.Method == "session.mutate") < rpc.Calls.ToList().FindIndex(c => c.Method == "prompt.submit"));
    }

    [Fact]
    public async Task Given_a_reply_When_retried_Then_its_own_prompt_is_resent_with_the_files_it_carried()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        var reply = session.Messages[^1];

        // When
        var problem = await session.RetryAsync(reply);

        // Then
        Assert.Null(problem);
        Assert.Equal(13L, rpc.Last("session.mutate")["payload"]!["target_message_id"]!.GetValue<long>());
        var submit = rpc.Last("prompt.submit");
        Assert.Equal("@file:/w/notes.txt\n\nsecond", submit["text"]!.GetValue<string>());
        Assert.Equal("""[{"path":"/g/images/shot.png","mime":"image/png"}]""", submit["attachments"]!.ToJsonString());
        Assert.Equal(["first", "answer one", "second"], session.Messages.Select(m => m.PlainText));
        Assert.Equal(2, session.Messages[^1].Attachments.Count);
    }

    [Fact]
    public async Task Given_a_running_turn_When_edited_Then_it_is_stopped_first_and_a_busy_refusal_is_tried_again()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        session.HandleEvent(new GatewayEvent("message.start", "s1", JsonNode.Parse("""{"turn_id":"t9"}""")));
        var busy = 2;
        rpc.Answers["session.mutate"] = _ => busy-- > 0
            ? throw new GatewayRpcException("session.mutate", 4001, "session_busy", JsonNode.Parse("""{"reason":"session_busy"}"""))
            : new JsonObject { ["revision"] = 9 };

        // When
        var problem = await session.RewindAsync(User(session, "second"), "second again");

        // Then
        Assert.Null(problem);
        Assert.Equal(3, rpc.Calls.Count(c => c.Method == "session.mutate"));
        Assert.True(rpc.Calls.Count(c => c.Method == "session.interrupt") >= 1);
        Assert.Equal("session.interrupt", rpc.Calls.First(c => c.Method is "session.interrupt" or "session.mutate").Method);
        Assert.DoesNotContain(session.Messages, m => m.Pending && m.Role == ChatRole.Assistant && m.Id.StartsWith("live-t9", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Given_a_chat_that_stays_busy_When_edited_Then_it_gives_up_and_sends_nothing()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        rpc.Failures["session.mutate"] = new GatewayRpcException("session.mutate", 4001, "session_busy", JsonNode.Parse("""{"reason":"session_busy"}"""));
        var started = DateTimeOffset.UtcNow;

        // When
        var problem = await session.RewindAsync(User(session, "first"), "x");

        // Then
        Assert.Equal("Edit failed: Hermes is still replying.", problem);
        Assert.InRange(DateTimeOffset.UtcNow - started, ChatSession.RewindPatience - TimeSpan.FromMilliseconds(200), ChatSession.RewindPatience + TimeSpan.FromSeconds(3));
        Assert.DoesNotContain(rpc.Calls, c => c.Method == "prompt.submit");
        Assert.Equal(4, session.Messages.Count);
    }

    [Theory]
    [InlineData("compacted: target user message was summarized when the session was compressed", ChatSession.NoLongerInHistory)]
    [InlineData("target user message is no longer in session history", ChatSession.NoLongerInHistory)]
    [InlineData("something else", "Edit failed: something else")]
    [InlineData(null, "Edit failed: invalid_params")]
    public async Task Given_a_refused_rewind_When_edited_Then_the_reason_is_told_and_nothing_is_cut(string? detail, string told)
    {
        // Given
        var (rpc, session) = await OpenAsync();
        var data = new JsonObject { ["reason"] = "invalid_params", ["field"] = "target_message_id" };
        if (detail is not null) data["detail"] = detail;
        rpc.Failures["session.mutate"] = new GatewayRpcException("session.mutate", 4001, "invalid_params", data);

        // When
        var problem = await session.RewindAsync(User(session, "first"), "x");

        // Then
        Assert.Equal(told, problem);
        Assert.Equal(4, session.Messages.Count);
        Assert.DoesNotContain(rpc.Calls, c => c.Method == "prompt.submit");
    }

    [Fact]
    public async Task Given_a_fence_another_window_moved_When_edited_Then_the_fresh_fences_are_taken_and_it_tries_once_more()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        var first = true;
        rpc.Answers["session.mutate"] = _ =>
        {
            if (!first) return new JsonObject();
            first = false;
            throw new GatewayRpcException("session.mutate", 4001, "revision_conflict", JsonNode.Parse("""{"reason":"revision_conflict","revision":40,"execution_generation":7}"""));
        };

        // When
        var problem = await session.RewindAsync(User(session, "first"), "x");

        // Then
        Assert.Null(problem);
        Assert.Equal((40L, 7L), (rpc.Last("session.mutate")["expected_revision"]!.GetValue<long>(), rpc.Last("session.mutate")["expected_generation"]!.GetValue<long>()));
    }

    [Fact]
    public async Task Given_a_fence_that_keeps_moving_When_edited_Then_the_second_refusal_is_told()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        rpc.Failures["session.mutate"] = new GatewayRpcException("session.mutate", 4001, "stale_generation", JsonNode.Parse("""{"reason":"stale_generation"}"""));

        // When
        var problem = await session.RewindAsync(User(session, "first"), "x");

        // Then
        Assert.Equal("Edit failed: stale_generation", problem);
        Assert.Equal(2, rpc.Calls.Count(c => c.Method == "session.mutate"));
    }

    [Fact]
    public async Task Given_the_same_text_sent_twice_When_the_first_is_edited_Then_its_own_row_is_cut_not_the_later_one()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        foreach (var turn in new[] { "t1", "t2" })
        {
            await session.SendAsync("same");
            session.HandleEvent(new GatewayEvent("message.start", "s1", JsonNode.Parse($$"""{"turn_id":"{{turn}}"}""")));
            session.HandleEvent(new GatewayEvent("message.complete", "s1", JsonNode.Parse($$"""{"turn_id":"{{turn}}","status":"complete","text":"ok"}""")));
        }
        var first = session.Messages.First(m => m.Role == ChatRole.User && m.PlainText == "same");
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
        await session.RewindAsync(first, "changed");

        // Then
        Assert.Equal(31L, rpc.Last("session.mutate")["payload"]!["target_message_id"]!.GetValue<long>());
    }

    [Fact]
    public async Task Given_a_reply_that_streamed_for_a_while_When_it_finishes_Then_its_time_is_when_it_finished()
    {
        // Given
        var (_, session) = await OpenAsync();
        session.HandleEvent(new GatewayEvent("message.start", "s1", JsonNode.Parse("""{"turn_id":"t5"}""")));
        await Task.Delay(30);
        var beforeEnd = DateTimeOffset.Now;

        // When
        session.HandleEvent(new GatewayEvent("message.complete", "s1", JsonNode.Parse("""{"turn_id":"t5","status":"complete","text":"done"}""")));

        // Then
        Assert.True(session.Messages[^1].Timestamp >= beforeEnd);
    }

    [Fact]
    public async Task Given_a_message_sent_in_this_window_When_edited_Then_its_stored_row_is_found_by_place_and_text()
    {
        // Given: "hello" was sent here (no row id yet); the store has it as row 21, after an older "hello" (row 5)
        var (rpc, session) = await OpenAsync();
        rpc.Answers["session.transcript"] = _ => TwoTurns();
        await session.SendAsync("hello");
        var sent = session.Messages.Last(m => m.Role == ChatRole.User);
        session.HandleEvent(new GatewayEvent("message.start", "s1", JsonNode.Parse("""{"turn_id":"t1"}""")));
        session.HandleEvent(new GatewayEvent("message.complete", "s1", JsonNode.Parse("""{"turn_id":"t1","status":"complete","text":"hi"}""")));
        rpc.Answers["session.transcript"] = _ => new JsonObject
        {
            ["rows"] = new JsonArray
            {
                new JsonObject { ["role"] = "user", ["text"] = "hello", ["row_id"] = 5 },
                new JsonObject { ["role"] = "user", ["text"] = "first", ["row_id"] = 11 },
                new JsonObject { ["role"] = "user", ["text"] = "hello", ["row_id"] = 21 },
                new JsonObject { ["role"] = "assistant", ["text"] = "hi", ["row_id"] = 22 },
            },
        };

        // When
        var problem = await session.RewindAsync(sent, "hello there");

        // Then
        Assert.Null(problem);
        Assert.Equal(21L, rpc.Last("session.mutate")["payload"]!["target_message_id"]!.GetValue<long>());
    }

    [Fact]
    public async Task Given_a_message_the_store_does_not_hold_When_edited_Then_it_is_not_saved_yet_and_nothing_is_sent()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        await session.SendAsync("brand new");
        var sent = session.Messages.Last(m => m.Role == ChatRole.User);
        session.HandleEvent(new GatewayEvent("message.start", "s1", JsonNode.Parse("""{"turn_id":"t1"}""")));
        session.HandleEvent(new GatewayEvent("message.complete", "s1", JsonNode.Parse("""{"turn_id":"t1","status":"complete","text":"ok"}""")));

        // When
        var problem = await session.RewindAsync(sent, "changed");

        // Then
        Assert.Equal(ChatSession.NotSavedYet, problem);
        Assert.DoesNotContain(rpc.Calls, c => c.Method == "session.mutate");
    }

    [Fact]
    public async Task Given_bubbles_When_asked_what_can_be_rewound_Then_only_the_persons_taken_messages_can_and_later_prompts_are_seen()
    {
        // Given
        var (_, session) = await OpenAsync();
        var first = User(session, "first");
        var second = User(session, "second");

        // When / Then
        Assert.True(session.CanRewind(first));
        Assert.False(session.CanRewind(session.Messages[1]));
        Assert.False(session.CanRewind(new ChatMessage { Id = "x", Role = ChatRole.User }));
        Assert.True(session.HasLaterPrompts(first));
        Assert.False(session.HasLaterPrompts(second));
        Assert.Same(second, session.PromptOf(session.Messages[^1]));
        Assert.Null(session.PromptOf(first));
        Assert.Equal("Edit failed", await session.RewindAsync(first, "   "));
    }

    [Fact]
    public async Task Given_a_failed_send_When_asked_Then_it_cannot_be_rewound()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        rpc.Failures["prompt.submit"] = new GatewayRpcException("prompt.submit", 4001, "invalid_params");
        await session.SendAsync("doomed");

        // When / Then
        Assert.False(session.CanRewind(session.Messages.Last(m => m.Role == ChatRole.User)));
    }
}

public class ResendTests
{
    [Fact]
    public void Given_a_turns_attachments_When_resent_Then_media_ride_by_path_and_files_lead_as_refs()
    {
        // Given
        MessageAttachment[] kept =
        [
            new(AttachmentKind.Image, "a.png", "/g/a.png"), new(AttachmentKind.Audio, "b.mp3", "/g/b.mp3"),
            new(AttachmentKind.File, "c.txt", "/w/c.txt"), new(AttachmentKind.Folder, "src", "/w/my src/"),
            new(AttachmentKind.Url, "https://x.y", "https://x.y"), new(AttachmentKind.Image, "pasted.png"),
        ];

        // When
        var (refs, media) = Attachments.Resend(kept);

        // Then
        Assert.Equal(["@file:/w/c.txt", "@folder:\"/w/my src/\"", "@url:https://x.y"], refs);
        Assert.Equal("""[{"path":"/g/a.png","mime":"image/png"},{"path":"/g/b.mp3","mime":"audio/mpeg"}]""", media!.ToJsonString());
    }

    [Fact]
    public void Given_nothing_stored_When_resent_Then_there_is_nothing()
    {
        // Given / When
        var (refs, media) = Attachments.Resend([new(AttachmentKind.File, "x")]);

        // Then
        Assert.Empty(refs);
        Assert.Null(media);
    }
}

public class MessageTimeTests
{
    private static readonly TimeSpan Zone = TimeZoneInfo.Local.GetUtcOffset(new DateTime(2026, 12, 17));
    private static DateTimeOffset At(int day, int hour, int minute) => new(2026, 12, day, hour, minute, 0, Zone);

    [Theory]
    [InlineData(17, 15, 27, "3:27 PM")]
    [InlineData(17, 0, 5, "12:05 AM")]
    [InlineData(16, 23, 59, "Yesterday, 11:59 PM")]
    [InlineData(15, 9, 0, "Dec 15, 9:00 AM")]
    public void Given_a_time_When_labelled_Then_days_count_by_local_midnight(int day, int hour, int minute, string label)
    {
        // Given / When / Then
        Assert.Equal(label, MessageTime.Label(At(day, hour, minute), At(17, 16, 0)));
    }

    [Fact]
    public void Given_a_recent_or_old_time_When_hovered_Then_the_age_shows_only_within_a_day()
    {
        // Given
        var now = At(17, 16, 0);

        // When / Then
        Assert.Equal("1 minute ago · Thursday, December 17, 2026 at 3:59 PM", MessageTime.Tooltip(At(17, 15, 59), now));
        Assert.Equal("33 minutes ago · Thursday, December 17, 2026 at 3:27 PM", MessageTime.Tooltip(At(17, 15, 27), now));
        Assert.Equal("5 hours ago · Thursday, December 17, 2026 at 11:00 AM", MessageTime.Tooltip(At(17, 11, 0), now));
        Assert.Equal("Tuesday, December 15, 2026 at 9:00 AM", MessageTime.Tooltip(At(15, 9, 0), now));
        Assert.Equal("Thursday, December 17, 2026 at 4:05 PM", MessageTime.Tooltip(At(17, 16, 0) + TimeSpan.FromMinutes(5), now));
        Assert.Equal("0 seconds ago · Thursday, December 17, 2026 at 4:00 PM", MessageTime.Tooltip(now, now));
    }
}
