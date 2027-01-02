using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

public class ChatQueueTests
{
    private static async Task<(FakeRpc Rpc, ChatSession Session)> OpenAsync(JsonArray? pending = null)
    {
        var rpc = new FakeRpc();
        rpc.Answers["session.resume"] = _ =>
        {
            var snap = FakeRpc.Snapshot(running: true);
            if (pending is not null) snap["pending"] = pending.DeepClone();
            return snap;
        };
        rpc.Answers["session.transcript"] = _ => FakeRpc.Page(null, "q", "a");
        rpc.Answers["session.events.since"] = _ => new JsonObject { ["events"] = new JsonArray() };
        // These tests cover the queue: the profile's busy setting says to queue a message sent mid-turn.
        rpc.Answers["config.get"] = _ => new JsonObject { ["key"] = "busy", ["value"] = "queue" };
        var session = new ChatSession(rpc, "default", "s1", true);
        await session.OpenAsync();
        await session.RefreshBusyModeAsync();
        return (rpc, session);
    }

    private static long s_seq = 100;

    private static GatewayEvent Ev(string type, string payload) =>
        new(type, "s1", JsonNode.Parse(payload), new JsonObject { ["seq"] = Interlocked.Increment(ref s_seq), ["session_id"] = "s1", ["type"] = type });

    private static JsonObject Row(string id, string text, string status, params string[] controls) => new()
    {
        ["admission_id"] = id, ["text"] = text, ["status"] = status, ["input_id"] = "i-" + id,
        ["controls"] = new JsonArray([.. controls.Select(c => (JsonNode)JsonValue.Create(c)!)]),
    };

    private static GatewayEvent Info(params JsonObject[] rows) =>
        Ev("session.info", new JsonObject { ["pending"] = new JsonArray([.. rows]), ["running"] = true }.ToJsonString());

    private static string[] Texts(ChatSession s) => [.. s.Messages.Select(m => m.PlainText)];

    [Fact]
    public async Task Given_a_running_turn_When_the_gateway_lists_queued_messages_Then_they_show_in_order_with_their_verbs()
    {
        // Given
        var (_, session) = await OpenAsync();

        // When
        session.HandleEvent(Info(Row("a1", "running one", "started"), Row("a2", "first queued", "queued", "steer"), Row("a3", "second queued", "queued", "replace")));

        // Then
        Assert.Equal(["first queued", "second queued"], session.Queued.Select(q => q.Text));
        Assert.Equal((true, false), (session.Queued[0].CanSteer, session.Queued[0].CanEdit));
        Assert.Equal((false, true), (session.Queued[1].CanSteer, session.Queued[1].CanEdit));
    }

    [Fact]
    public async Task Given_a_turn_running_When_a_send_is_started_at_once_Then_it_leaves_the_queue_for_the_transcript()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        session.HandleEvent(Ev("message.start", """{"turn_id":"t1"}"""));
        session.HandleEvent(Ev("message.complete", """{"text":"done","status":"complete"}"""));
        session.HandleEvent(Ev("message.start", """{"turn_id":"t2"}"""));
        rpc.Answers["prompt.submit"] = _ => new JsonObject { ["admission_id"] = "a8", ["status"] = "started" };

        // When
        await session.SendAsync("go on");

        // Then
        Assert.Empty(session.Queued);
        Assert.Equal(1, Texts(session).Count(t => t == "go on"));
    }

    [Fact]
    public async Task Given_a_chat_opened_with_messages_queued_When_the_snapshot_lists_them_Then_they_show()
    {
        // Given
        var pending = new JsonArray(Row("a1", "now", "started"), Row("a2", "later", "queued"));

        // When
        var (_, session) = await OpenAsync(pending);

        // Then
        Assert.Equal(["later"], session.Queued.Select(q => q.Text));
        Assert.DoesNotContain("now", Texts(session));
    }

    [Fact]
    public async Task Given_a_turn_running_When_the_person_sends_another_message_Then_it_waits_in_the_queue_not_the_transcript()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        session.HandleEvent(Ev("message.start", """{"turn_id":"t1"}"""));
        var gate = rpc.Gates["prompt.submit"] = new TaskCompletionSource();
        rpc.Answers["prompt.submit"] = _ => new JsonObject { ["admission_id"] = "a9", ["status"] = "queued" };

        // When
        var send = session.SendAsync("and then this");
        var whileSending = session.Queued.ToList();
        gate.SetResult();
        await send;

        // Then
        Assert.Equal((true, "and then this"), (whileSending.Single().Local, whileSending.Single().Text));
        var queued = Assert.Single(session.Queued);
        Assert.Equal(("a9", false), (queued.Id, queued.Local));
        Assert.DoesNotContain("and then this", Texts(session));
    }

    [Fact]
    public async Task Given_a_queued_message_When_its_turn_starts_Then_it_leaves_the_queue_and_joins_the_transcript_once()
    {
        // Given
        var (_, session) = await OpenAsync();
        session.HandleEvent(Ev("message.start", """{"turn_id":"t1"}"""));
        session.HandleEvent(Ev("message.delta", """{"text":"first reply","turn_id":"t1","segment":0,"offset":0}"""));
        session.HandleEvent(Info(Row("a1", "running", "started"), Row("a2", "next please", "queued")));
        session.HandleEvent(Ev("message.complete", """{"text":"first reply","status":"complete"}"""));

        // When
        session.HandleEvent(Info(Row("a2", "next please", "started")));
        session.HandleEvent(Ev("message.start", """{"turn_id":"t2"}"""));
        session.HandleEvent(Info(Row("a2", "next please", "started")));

        // Then
        Assert.Empty(session.Queued);
        Assert.Equal(1, Texts(session).Count(t => t == "next please"));
        var texts = Texts(session);
        Assert.True(Array.IndexOf(texts, "first reply") < Array.IndexOf(texts, "next please"));
        Assert.True(session.Messages[^1] is { Role: ChatRole.Assistant, Pending: true });
    }

    [Fact]
    public async Task Given_the_turn_start_arrives_before_the_queue_update_When_both_land_Then_the_prompt_sits_above_the_new_reply()
    {
        // Given
        var (_, session) = await OpenAsync();
        session.HandleEvent(Info(Row("a2", "next please", "queued")));

        // When
        session.HandleEvent(Ev("message.start", """{"turn_id":"t2"}"""));
        session.HandleEvent(Info(Row("a2", "next please", "started")));

        // Then
        Assert.Equal(ChatRole.User, session.Messages[^2].Role);
        Assert.Equal("next please", session.Messages[^2].PlainText);
        Assert.True(session.Messages[^1] is { Role: ChatRole.Assistant, Pending: true });
    }

    [Fact]
    public async Task Given_a_message_steered_into_the_running_turn_When_reported_Then_it_leaves_the_queue_without_a_bubble()
    {
        // Given
        var (_, session) = await OpenAsync();
        session.HandleEvent(Info(Row("a2", "steer me", "queued", "steer")));

        // When
        var steered = Row("a2", "steer me", "started");
        steered["steering"] = true;
        session.HandleEvent(Info(steered));

        // Then
        Assert.Empty(session.Queued);
        Assert.DoesNotContain("steer me", Texts(session));
    }

    [Fact]
    public async Task Given_an_idle_chat_When_the_person_sends_Then_the_bubble_shows_at_once_and_the_start_report_adds_no_copy()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        session.HandleEvent(Ev("message.complete", """{"text":"","status":"complete"}"""));
        session.HandleEvent(Ev("session.info", """{"running":false}"""));
        rpc.Answers["prompt.submit"] = _ => new JsonObject { ["admission_id"] = "a5", ["status"] = "started" };

        // When
        await session.SendAsync("hello");
        session.HandleEvent(Info(Row("a5", "hello", "queued")));
        session.HandleEvent(Info(Row("a5", "hello", "started")));

        // Then
        Assert.Equal(1, Texts(session).Count(t => t == "hello"));
        Assert.DoesNotContain(session.Queued, q => q.Text == "hello" && q.Local);
    }

    [Theory]
    [InlineData("remove", "prompt.cancel")]
    [InlineData("steer", "prompt.steer_queued")]
    public async Task Given_a_queued_message_When_acted_on_Then_the_verbs_rpc_names_it_and_the_row_goes(string verb, string method)
    {
        // Given
        var (rpc, session) = await OpenAsync();
        session.HandleEvent(Info(Row("a2", "later", "queued", "steer")));

        // When
        if (verb == "remove") await session.RemoveQueuedAsync(session.Queued[0]);
        else await session.SteerQueuedAsync(session.Queued[0]);

        // Then
        var sent = rpc.Last(method);
        Assert.Equal(("s1", "a2"), (sent["session_id"]!.GetValue<string>(), sent["admission_id"]!.GetValue<string>()));
        Assert.Empty(session.Queued);
    }

    [Fact]
    public async Task Given_a_queued_message_When_edited_Then_replace_queued_carries_the_new_text()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        session.HandleEvent(Info(Row("a2", "draft", "queued", "replace")));

        // When
        await session.EditQueuedAsync(session.Queued[0], "  final text ");

        // Then
        var sent = rpc.Last("prompt.replace_queued");
        Assert.Equal(("a2", "final text"), (sent["admission_id"]!.GetValue<string>(), sent["text"]!.GetValue<string>()));
        Assert.False(string.IsNullOrEmpty(sent["submission_id"]?.GetValue<string>()));
    }

    [Fact]
    public async Task Given_a_queued_message_When_edited_to_nothing_Then_it_is_removed()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        session.HandleEvent(Info(Row("a2", "draft", "queued", "replace")));

        // When
        await session.EditQueuedAsync(session.Queued[0], "   ");

        // Then
        Assert.Contains(rpc.Calls, c => c.Method == "prompt.cancel");
        Assert.DoesNotContain(rpc.Calls, c => c.Method == "prompt.replace_queued");
    }

    [Fact]
    public async Task Given_the_gateway_refuses_a_removal_When_removing_Then_the_row_comes_back_with_the_reason()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        session.HandleEvent(Info(Row("a2", "later", "queued")));
        rpc.Failures["prompt.cancel"] = new GatewayRpcException("prompt.cancel", 4009, "already_started", null);

        // When
        await session.RemoveQueuedAsync(session.Queued[0]);

        // Then
        Assert.Single(session.Queued);
        Assert.Contains("already_started", session.Error);
    }

    [Fact]
    public async Task Given_a_send_the_gateway_already_lists_When_its_receipt_is_still_on_the_way_Then_it_shows_once()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        session.HandleEvent(Ev("message.start", """{"turn_id":"t1"}"""));
        var gate = rpc.Gates["prompt.submit"] = new TaskCompletionSource();
        var send = session.SendAsync("twice?");

        // When
        session.HandleEvent(Info(Row("a7", "twice?", "queued")));

        // Then
        Assert.Single(session.Queued);
        gate.SetResult();
        await send;
    }

    [Fact]
    public void Given_a_pending_entry_from_an_automation_When_read_Then_it_says_where_it_came_from()
    {
        // Given
        var entry = Row("a1", "cron result", "queued");
        entry["automation"] = true;

        // When
        var read = QueuedPrompt.FromPending(entry);

        // Then
        Assert.Equal(("automation", "queued", false, true), (read!.Value.Prompt.From, read.Value.Status, read.Value.Steering, read.Value.Prompt.Automation));
        Assert.False(QueuedPrompt.FromPending(Row("a2", "mine", "queued"))!.Value.Prompt.Automation);
    }

    [Fact]
    public async Task Given_a_background_process_result_queued_then_started_When_its_turn_begins_Then_it_is_a_notice_never_the_persons_message()
    {
        // Given: the gateway queues the result as an automation entry (no notice marking on the entry itself)
        var (_, session) = await OpenAsync();
        var raw = "[IMPORTANT: Background process p1 completed normally (exit code 0).]";
        var entry = Row("a9", raw, "queued");
        entry["automation"] = true;
        session.HandleEvent(Info(entry));
        var queuedShown = session.Queued.Count;

        // When: its turn starts (the start event carries the notice) and the entry reads started
        session.HandleEvent(Ev("message.start", new JsonObject
        {
            ["turn_id"] = "t9", ["display_kind"] = "process_complete", ["display_text"] = "Background Process Finished: make", ["text"] = raw,
        }.ToJsonString()));
        var started = Row("a9", raw, "started");
        started["automation"] = true;
        session.HandleEvent(Info(started));

        // Then
        Assert.Equal(0, queuedShown);
        Assert.DoesNotContain(session.Messages, m => m.Role == ChatRole.User && m.PlainText.Contains("IMPORTANT", StringComparison.Ordinal));
        Assert.Contains(session.Messages, m => m.Notice == "Background Process Finished: make");
    }

    private static JsonObject LostRow(string id, string text, long generation, double? holdSeconds = null)
    {
        var row = Row(id, text, "unknown");
        row["execution_generation"] = generation;
        if (holdSeconds is { } remaining)
            row["detached_hold"] = new JsonObject { ["first_detected_at"] = 1.0, ["check_deadline_at"] = 2.0, ["remaining_s"] = remaining };
        return row;
    }

    [Fact]
    public async Task Given_a_turn_lost_in_a_gateway_restart_When_the_pending_list_reports_it_unknown_Then_it_heads_the_queue_without_queue_verbs()
    {
        // Given
        var (_, session) = await OpenAsync();
        var lost = LostRow("a1", "deploy it", 7);
        lost["controls"] = new JsonArray("steer", "replace");

        // When
        session.HandleEvent(Info(lost, Row("a2", "and then this", "queued", "steer")));

        // Then
        Assert.Equal(["deploy it", "and then this"], session.Queued.Select(q => q.Text));
        var row = session.Queued[0];
        Assert.Equal((true, false, 7L, true), (row.Lost, row.Held, row.Generation, row.CanResolve));
        Assert.Equal((false, false), (row.CanSteer, row.CanEdit));
        Assert.False(session.Queued[1].Lost);
    }

    [Fact]
    public async Task Given_a_lost_turn_When_resolved_Then_resolve_unknown_names_its_generation_and_nothing_is_sent_again()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        session.HandleEvent(Info(LostRow("a1", "deploy it", 7), Row("a2", "later", "queued")));
        rpc.Answers["prompt.resolve_unknown"] = _ => new JsonObject { ["admission_id"] = "a1", ["status"] = "terminal", ["outcome"] = "interrupted" };

        // When
        await session.ResolveLostAsync(session.Queued[0]);

        // Then
        var sent = rpc.Last("prompt.resolve_unknown");
        Assert.Equal(("s1", "a1", 7L), (sent["session_id"]!.GetValue<string>(), sent["admission_id"]!.GetValue<string>(), sent["execution_generation"]!.GetValue<long>()));
        Assert.DoesNotContain(rpc.Calls, c => c.Method is "prompt.submit" or "prompt.cancel");
        Assert.Equal(["later"], session.Queued.Select(q => q.Text));
    }

    [Fact]
    public async Task Given_a_lost_turn_When_the_person_removes_it_Then_it_is_resolved_not_cancelled()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        session.HandleEvent(Info(LostRow("a1", "deploy it", 3)));
        rpc.Answers["prompt.resolve_unknown"] = _ => new JsonObject { ["admission_id"] = "a1", ["status"] = "terminal" };

        // When
        await session.RemoveQueuedAsync(session.Queued[0]);

        // Then
        Assert.Contains(rpc.Calls, c => c.Method == "prompt.resolve_unknown");
        Assert.DoesNotContain(rpc.Calls, c => c.Method == "prompt.cancel");
    }

    [Fact]
    public async Task Given_an_older_gateway_When_resolving_a_lost_turn_Then_the_row_stays_without_actions_and_no_error_shows()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        session.HandleEvent(Info(LostRow("a1", "deploy it", 3)));
        rpc.Failures["prompt.resolve_unknown"] = new GatewayRpcException("prompt.resolve_unknown", -32601, "Method not found", null);

        // When
        await session.ResolveLostAsync(session.Queued[0]);

        // Then
        Assert.True(session.LostTurnActionsUnsupported);
        Assert.Equal("a1", Assert.Single(session.Queued).Id);
        Assert.Null(session.Error);
    }

    [Fact]
    public async Task Given_the_gateway_refuses_a_resolution_When_resolving_Then_the_row_comes_back_with_the_reason()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        session.HandleEvent(Info(LostRow("a1", "deploy it", 3)));
        rpc.Failures["prompt.resolve_unknown"] = new GatewayRpcException("prompt.resolve_unknown", 4009, "stale_generation", null);

        // When
        await session.ResolveLostAsync(session.Queued[0]);

        // Then
        Assert.Single(session.Queued);
        Assert.Contains("stale_generation", session.Error);
        Assert.False(session.LostTurnActionsUnsupported);
    }

    [Fact]
    public void Given_a_held_lost_turn_When_read_Then_it_cannot_be_resolved_and_a_check_waits_for_the_gateways_own_checks()
    {
        // Given
        var now = DateTimeOffset.Parse("2027-01-01T12:00:00Z");
        var entry = LostRow("a1", "long job", 4, holdSeconds: 30);

        // When
        var row = QueuedPrompt.FromPending(entry, now)!.Value.Prompt;

        // Then
        Assert.Equal((true, true, false), (row.Lost, row.Held, row.CanResolve));
        Assert.Equal(now.AddSeconds(30), row.ChecksUntil);
        Assert.False(row.CanRecheck(now.AddSeconds(29)));
        Assert.True(row.CanRecheck(now.AddSeconds(30)));
    }

    [Theory]
    [InlineData("alive", HoldCheck.Alive)]
    [InlineData("dead", HoldCheck.Dead)]
    [InlineData("unverified", HoldCheck.Unverified)]
    public async Task Given_a_held_turn_past_its_checks_When_checked_again_Then_recheck_names_it_and_reports_what_it_found(string status, HoldCheck expected)
    {
        // Given
        var (rpc, session) = await OpenAsync();
        session.HandleEvent(Info(LostRow("a1", "long job", 4, holdSeconds: 0)));
        rpc.Answers["prompt.recheck_detached_hold"] = _ => new JsonObject { ["status"] = status };

        // When
        var found = await session.RecheckLostAsync(session.Queued[0]);

        // Then
        Assert.Equal(expected, found);
        var sent = rpc.Last("prompt.recheck_detached_hold");
        Assert.Equal(("a1", 4L), (sent["admission_id"]!.GetValue<string>(), sent["execution_generation"]!.GetValue<long>()));
        Assert.DoesNotContain(rpc.Calls, c => c.Method is "prompt.resolve_unknown" or "prompt.submit");
    }

    [Fact]
    public async Task Given_an_older_gateway_When_checking_a_held_turn_again_Then_it_reports_unsupported()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        session.HandleEvent(Info(LostRow("a1", "long job", 4, holdSeconds: 0)));
        rpc.Failures["prompt.recheck_detached_hold"] = new GatewayRpcException("prompt.recheck_detached_hold", -32601, "Method not found", null);

        // When
        var found = await session.RecheckLostAsync(session.Queued[0]);

        // Then
        Assert.Equal(HoldCheck.Unsupported, found);
        Assert.True(session.LostTurnActionsUnsupported);
    }

    [Fact]
    public async Task Given_a_held_turn_When_the_same_hold_is_reported_again_Then_its_deadline_and_the_queue_stay_unchanged()
    {
        // Given
        var (_, session) = await OpenAsync();
        session.HandleEvent(Info(LostRow("a1", "long job", 4, holdSeconds: 60)));
        var first = session.Queued[0];

        // When
        await Task.Delay(20);
        session.HandleEvent(Info(LostRow("a1", "long job", 4, holdSeconds: 59.99)));

        // Then
        Assert.Equal(first, session.Queued[0]);
    }

    [Fact]
    public async Task Given_a_held_worker_found_alive_When_its_turn_resumes_as_started_Then_no_second_copy_of_the_prompt_is_added()
    {
        // Given
        var (_, session) = await OpenAsync();
        session.HandleEvent(Info(LostRow("a1", "long job", 4, holdSeconds: 0)));

        // When
        session.HandleEvent(Info(Row("a1", "long job", "started")));

        // Then
        Assert.Empty(session.Queued);
        Assert.DoesNotContain("long job", Texts(session));
    }
}
