using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

/// <summary>A scripted gateway: answers by method, optionally parked on a gate, recording every request.</summary>
internal sealed class FakeRpc : IGatewayRpc
{
    public ConcurrentQueue<(string Method, JsonObject Params)> Calls { get; } = new();
    public Dictionary<string, Func<JsonObject, JsonNode?>> Answers { get; } = [];
    public Dictionary<string, TaskCompletionSource> Gates { get; } = [];
    public Dictionary<string, Exception> Failures { get; } = [];

    public async Task<JsonNode?> RequestAsync(string method, JsonObject? parameters = null, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var p = parameters ?? new JsonObject();
        Calls.Enqueue((method, (JsonObject)p.DeepClone()));
        if (Gates.TryGetValue(method, out var gate)) await gate.Task;
        if (Failures.TryGetValue(method, out var error)) throw error;
        return Answers.TryGetValue(method, out var answer) ? answer(p) : new JsonObject();
    }

    public JsonObject Last(string method) => Calls.Last(c => c.Method == method).Params;

    public static JsonObject Snapshot(string id = "s1", long lastSeq = 10, long generation = 3, bool running = false) => new()
    {
        ["session_id"] = id, ["stored_session_id"] = id, ["subscription_id"] = "sub-1", ["replay_epoch"] = "ep1",
        ["last_sequence"] = lastSeq, ["execution_generation"] = generation, ["running"] = running, ["messages"] = new JsonArray(),
    };

    public static JsonObject Page(string? next, params string[] texts)
    {
        var rows = new JsonArray();
        var i = 0;
        foreach (var t in texts)
            rows.Add(new JsonObject { ["role"] = i++ % 2 == 0 ? "user" : "assistant", ["text"] = t, ["row_id"] = Math.Abs(t.GetHashCode()) });
        return new JsonObject { ["rows"] = rows, ["next_cursor"] = next };
    }
}

public class ChatSessionTests
{
    private static (FakeRpc Rpc, ChatSession Session) Stored(string profile = "default")
    {
        var rpc = new FakeRpc();
        rpc.Answers["session.resume"] = _ => FakeRpc.Snapshot();
        rpc.Answers["session.transcript"] = p => p["cursor"] is null ? FakeRpc.Page("c1", "q2", "a2") : FakeRpc.Page(null, "q1", "a1");
        return (rpc, new ChatSession(rpc, profile, "s1", profile == ChatHub.LaunchProfile));
    }

    private static GatewayEvent Seq(string type, string payload, long seq, long? generation = null)
    {
        var p = new JsonObject { ["seq"] = seq, ["session_id"] = "s1", ["type"] = type };
        if (generation is { } g) p["execution_generation"] = g;
        return new GatewayEvent(type, "s1", JsonNode.Parse(payload), p);
    }

    [Fact]
    public async Task Given_a_prompt_sent_while_the_transcript_is_still_loading_When_it_lands_Then_history_goes_before_the_prompt()
    {
        // Given
        var (rpc, session) = Stored();
        rpc.Gates["session.transcript"] = new TaskCompletionSource();
        var open = session.OpenAsync();
        await Task.Delay(30);

        // When
        var send = session.SendAsync("new question");
        await Task.Delay(30);
        rpc.Gates["session.transcript"].SetResult();
        await open;
        await send;

        // Then
        Assert.Equal(["q2", "a2", "new question"], session.Messages.Select(m => m.PlainText));
    }

    [Fact]
    public async Task Given_a_stored_session_When_opening_Then_the_latest_page_shows_and_resume_asks_for_no_messages()
    {
        // Given
        var (rpc, session) = Stored();

        // When
        await session.OpenAsync();

        // Then
        Assert.Equal(["q2", "a2"], session.Messages.Select(m => m.PlainText));
        Assert.Equal(ChatLoadState.Ready, session.State);
        Assert.True(session.HasOlder);
        var resume = rpc.Last("session.resume");
        Assert.True(resume["omit_messages"]!.GetValue<bool>());
        Assert.Equal("latest", rpc.Last("session.transcript")["order"]!.GetValue<string>());
        Assert.Equal(("s1", "sub-1", 3L), (session.RuntimeId, session.SubscriptionId, session.ExecutionGeneration));
    }

    [Fact]
    public async Task Given_resume_is_slow_When_opening_Then_the_transcript_paints_before_the_agent_attaches()
    {
        // Given
        var (rpc, session) = Stored();
        rpc.Gates["session.resume"] = new TaskCompletionSource();

        // When
        var open = session.OpenAsync();
        await Task.Delay(100);

        // Then
        Assert.Equal(["q2", "a2"], session.Messages.Select(m => m.PlainText));
        Assert.Null(session.RuntimeId);
        rpc.Gates["session.resume"].SetResult();
        await open;
        Assert.Equal("s1", session.RuntimeId);
    }

    [Fact]
    public async Task Given_two_opens_at_once_When_they_run_Then_one_transcript_read_and_one_resume_happen()
    {
        // Given
        var (rpc, session) = Stored();

        // When
        await Task.WhenAll(session.OpenAsync(), session.OpenAsync(), session.OpenAsync());

        // Then
        Assert.Equal(1, rpc.Calls.Count(c => c.Method == "session.resume"));
        Assert.Equal(1, rpc.Calls.Count(c => c.Method == "session.transcript"));
    }

    [Fact]
    public async Task Given_an_open_session_When_loading_older_Then_the_older_page_goes_in_front()
    {
        // Given
        var (rpc, session) = Stored();
        await session.OpenAsync();

        // When
        var added = await session.LoadOlderAsync();

        // Then
        Assert.Equal(2, added);
        Assert.Equal(["q1", "a1", "q2", "a2"], session.Messages.Select(m => m.PlainText));
        Assert.Equal("c1", rpc.Last("session.transcript")["cursor"]!.GetValue<string>());
        Assert.False(session.HasOlder);
        Assert.Equal(0, await session.LoadOlderAsync());
    }

    [Fact]
    public async Task Given_events_before_the_snapshot_When_it_arrives_Then_only_those_past_its_last_sequence_apply()
    {
        // Given
        var (rpc, session) = Stored();
        rpc.Gates["session.resume"] = new TaskCompletionSource();
        var open = session.OpenAsync();
        await Task.Delay(50);
        session.HandleEvent(Seq("message.start", """{"turn_id":"old"}""", 9));
        session.HandleEvent(Seq("message.delta", """{"text":"stale","turn_id":"old","segment":0,"offset":0}""", 10));
        session.HandleEvent(Seq("message.start", """{"turn_id":"t2"}""", 11));
        session.HandleEvent(Seq("message.delta", """{"text":"fresh","turn_id":"t2","segment":0,"offset":0}""", 12));

        // When
        rpc.Gates["session.resume"].SetResult();
        await open;

        // Then
        Assert.Equal(["q2", "a2", "fresh"], session.Messages.Select(m => m.PlainText));
    }

    [Fact]
    public async Task Given_an_attached_session_When_a_frame_repeats_its_seq_Then_it_is_dropped()
    {
        // Given
        var (_, session) = Stored();
        await session.OpenAsync();
        session.HandleEvent(Seq("message.start", """{"turn_id":"t"}""", 11));
        session.HandleEvent(Seq("message.delta", """{"text":"x"}""", 12));

        // When
        session.HandleEvent(Seq("message.delta", """{"text":"x"}""", 12));

        // Then
        Assert.Equal("x", session.Messages[^1].PlainText);
    }

    [Fact]
    public async Task Given_a_running_turn_on_open_When_attaching_Then_its_earlier_frames_are_replayed_from_the_ring()
    {
        // Given
        var (rpc, session) = Stored();
        rpc.Answers["session.resume"] = _ => FakeRpc.Snapshot(lastSeq: 20, generation: 4, running: true);
        rpc.Answers["session.events.since"] = _ => JsonNode.Parse("""
            {"events":[
              {"type":"message.start","session_id":"s1","seq":5,"execution_generation":3,"payload":{"turn_id":"prev"}},
              {"type":"message.start","session_id":"s1","seq":15,"execution_generation":4,"payload":{"turn_id":"now"}},
              {"type":"message.delta","session_id":"s1","seq":16,"execution_generation":4,"payload":{"text":"so far","turn_id":"now","segment":0,"offset":0}}
            ]}
            """);

        // When
        await session.OpenAsync();
        session.HandleEvent(Seq("message.delta", """{"text":" and more","turn_id":"now","segment":0,"offset":6}""", 21));

        // Then
        Assert.Equal("so far and more", session.Messages[^1].PlainText);
        Assert.True(session.Messages[^1].Pending);
        Assert.True(session.TurnLive);
        // The previous generation's frames are history already in the transcript: one live bubble, not two.
        Assert.Equal(3, session.Messages.Count);
        Assert.Single(session.Messages, m => m.Pending);
    }

    [Fact]
    public async Task Given_a_new_chat_When_sending_Then_the_session_is_created_once_the_prompt_submitted_and_the_tab_told()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["session.create"] = _ => FakeRpc.Snapshot("new-1", lastSeq: 0, generation: 0);
        var session = new ChatSession(rpc, "work", null, isDefaultProfile: false);
        string? created = null;
        session.Created += id => created = id;

        // When
        await session.SendAsync("  hello  ");

        // Then
        Assert.Equal("new-1", created);
        Assert.Equal(["session.create", "prompt.submit"], rpc.Calls.Select(c => c.Method).Where(m => m != "config.get"));
        var submit = rpc.Last("prompt.submit");
        Assert.Equal(("new-1", "hello", "work"), (submit["session_id"]!.GetValue<string>(), submit["text"]!.GetValue<string>(), submit["profile"]!.GetValue<string>()));
        Assert.Equal("gui", rpc.Last("session.create")["source"]!.GetValue<string>());
        Assert.True(session.Messages.Single().Unconfirmed);
        Assert.True(session.TurnLive);
    }

    [Fact]
    public async Task Given_the_default_profile_When_requesting_Then_no_profile_selector_is_sent()
    {
        // Given
        var (rpc, session) = Stored("default");

        // When
        await session.OpenAsync();

        // Then
        Assert.False(rpc.Last("session.resume").ContainsKey("profile"));
        Assert.False(rpc.Last("session.transcript").ContainsKey("profile"));
    }

    [Fact]
    public async Task Given_a_sibling_profile_When_requesting_Then_its_name_is_sent()
    {
        // Given
        var (rpc, session) = Stored("work");

        // When
        await session.OpenAsync();

        // Then
        Assert.Equal("work", rpc.Last("session.resume")["profile"]!.GetValue<string>());
    }

    [Fact]
    public async Task Given_submit_fails_When_sending_Then_the_prompt_shows_the_error_and_no_turn_is_awaited()
    {
        // Given
        var (rpc, session) = Stored();
        await session.OpenAsync();
        rpc.Failures["prompt.submit"] = new GatewayRpcException("prompt.submit", 4001, "session_busy");

        // When
        await session.SendAsync("hi");

        // Then
        Assert.Contains("session_busy", session.Messages[^1].Error);
        Assert.False(session.TurnLive);
    }

    [Fact]
    public async Task Given_a_blank_prompt_When_sending_Then_nothing_is_sent()
    {
        // Given
        var (rpc, session) = Stored();
        await session.OpenAsync();
        var before = rpc.Calls.Count;

        // When
        await session.SendAsync("   \n ");

        // Then
        Assert.Equal(before, rpc.Calls.Count);
    }

    [Fact]
    public async Task Given_a_newer_generation_seen_on_an_event_When_interrupting_Then_that_generation_is_sent()
    {
        // Given
        var (rpc, session) = Stored();
        await session.OpenAsync();
        session.HandleEvent(Seq("message.start", """{"turn_id":"t"}""", 11, generation: 5));

        // When
        await session.InterruptAsync();

        // Then
        var interrupt = rpc.Last("session.interrupt");
        Assert.Equal(("s1", 5L), (interrupt["session_id"]!.GetValue<string>(), interrupt["execution_generation"]!.GetValue<long>()));
    }

    [Fact]
    public async Task Given_an_attached_session_When_detaching_Then_its_subscription_drops_without_ending_the_session()
    {
        // Given
        var (rpc, session) = Stored();
        await session.OpenAsync();

        // When
        await session.DetachAsync();

        // Then
        var detach = rpc.Last("session.detach");
        Assert.Equal("sub-1", detach["subscription_id"]!.GetValue<string>());
        Assert.False(detach.ContainsKey("end_reason"));
    }

    [Fact]
    public async Task Given_the_transcript_read_fails_When_opening_Then_the_tab_shows_the_failure()
    {
        // Given
        var (rpc, session) = Stored();
        rpc.Failures["session.transcript"] = new GatewayRpcException("session.transcript", 404, "session_not_found");

        // When
        await session.OpenAsync();

        // Then
        Assert.Equal(ChatLoadState.Failed, session.State);
        Assert.Contains("session_not_found", session.Error);
    }
}
