using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

/// <summary>
/// A chat whose connection is replaced while its turn runs re-reads the stored transcript and resumes: the person's
/// message for that turn is in the transcript, and the snapshot's queue still lists its admission as started.
/// </summary>
public class ChatSessionReattachDuplicateTests
{
    private static GatewayEvent Ev(string type, JsonObject payload, long seq) =>
        new(type, "s1", payload, new JsonObject { ["seq"] = seq, ["session_id"] = "s1", ["type"] = type });

    private static JsonObject Row(string id, string text, string status) => new() { ["admission_id"] = id, ["text"] = text, ["status"] = status };

    private static GatewayEvent Info(long seq, params JsonObject[] rows) =>
        Ev("session.info", new JsonObject { ["pending"] = new JsonArray([.. rows]), ["running"] = true }, seq);

    private static FakeRpc Reconnected(string text)
    {
        // The new connection: the turn is still running, the prompt is stored, and the queue lists its admission started.
        var rpc = new FakeRpc();
        rpc.Answers["session.resume"] = _ =>
        {
            var snap = FakeRpc.Snapshot(lastSeq: 60, running: true);
            snap["pending"] = new JsonArray(Row("a1", text, "started"));
            return snap;
        };
        rpc.Answers["session.transcript"] = _ => FakeRpc.Page(null, text);
        rpc.Answers["session.events.since"] = _ => new JsonObject { ["events"] = new JsonArray() };
        return rpc;
    }

    private static int Count(ChatSession session, string text) =>
        session.Messages.Count(m => m.Role == ChatRole.User && m.PlainText == text);

    [Fact]
    public async Task Given_a_message_sent_from_an_idle_chat_and_seen_queued_When_the_connection_is_replaced_mid_turn_Then_the_message_shows_once()
    {
        // Given
        var first = new FakeRpc();
        first.Answers["session.resume"] = _ => FakeRpc.Snapshot();
        first.Answers["session.transcript"] = _ => FakeRpc.Page(null);
        first.Answers["prompt.submit"] = _ => new JsonObject { ["admission_id"] = "a1", ["status"] = "queued" };
        var session = new ChatSession(first, "default", "s1", true);
        await session.OpenAsync();
        await session.SendAsync("look into the logs");
        session.HandleEvent(Info(11, Row("a1", "look into the logs", "queued")));
        session.HandleEvent(Info(12, Row("a1", "look into the logs", "started")));
        session.HandleEvent(Ev("message.start", new JsonObject { ["turn_id"] = "t1" }, 13));
        Assert.Equal(1, Count(session, "look into the logs"));

        // When
        Assert.True(session.Rebind(Reconnected("look into the logs")));
        await session.OpenAsync();

        // Then
        Assert.Equal(1, Count(session, "look into the logs"));
    }

    [Fact]
    public async Task Given_a_message_queued_behind_a_turn_and_now_running_When_the_connection_is_replaced_mid_turn_Then_the_message_shows_once()
    {
        // Given
        var first = new FakeRpc();
        first.Answers["session.resume"] = _ => FakeRpc.Snapshot(running: true);
        first.Answers["session.transcript"] = _ => FakeRpc.Page(null, "q0", "a0");
        first.Answers["session.events.since"] = _ => new JsonObject { ["events"] = new JsonArray() };
        first.Answers["config.get"] = _ => new JsonObject { ["key"] = "busy", ["value"] = "queue" };
        first.Answers["prompt.submit"] = _ => new JsonObject { ["admission_id"] = "a1", ["status"] = "queued" };
        var session = new ChatSession(first, "default", "s1", true);
        await session.OpenAsync();
        await session.RefreshBusyModeAsync();
        await session.SendAsync("then check this");
        session.HandleEvent(Ev("message.complete", new JsonObject { ["text"] = "done", ["status"] = "complete" }, 11));
        session.HandleEvent(Ev("message.start", new JsonObject { ["turn_id"] = "t2" }, 12));
        session.HandleEvent(Info(13, Row("a1", "then check this", "started")));
        Assert.Equal(1, Count(session, "then check this"));

        // When
        Assert.True(session.Rebind(Reconnected("then check this")));
        await session.OpenAsync();

        // Then
        Assert.Equal(1, Count(session, "then check this"));
    }

    [Fact]
    public async Task Given_a_message_still_queued_When_the_connection_is_replaced_and_its_turn_starts_afterwards_Then_it_joins_the_transcript_once()
    {
        // Given: a1 runs, a2 waits in the queue.
        var first = new FakeRpc();
        first.Answers["session.resume"] = _ => FakeRpc.Snapshot(running: true);
        first.Answers["session.transcript"] = _ => FakeRpc.Page(null, "q0");
        first.Answers["session.events.since"] = _ => new JsonObject { ["events"] = new JsonArray() };
        var session = new ChatSession(first, "default", "s1", true);
        await session.OpenAsync();
        session.HandleEvent(Info(11, Row("a1", "q0", "started"), Row("a2", "after that", "queued")));
        var second = new FakeRpc();
        second.Answers["session.resume"] = _ =>
        {
            var snap = FakeRpc.Snapshot(lastSeq: 60, running: true);
            snap["pending"] = new JsonArray(Row("a1", "q0", "started"), Row("a2", "after that", "queued"));
            return snap;
        };
        second.Answers["session.transcript"] = _ => FakeRpc.Page(null, "q0");
        second.Answers["session.events.since"] = _ => new JsonObject { ["events"] = new JsonArray() };
        Assert.True(session.Rebind(second));
        await session.OpenAsync();

        // When: a2's turn begins after the reconnect.
        session.HandleEvent(Ev("message.complete", new JsonObject { ["text"] = "done", ["status"] = "complete" }, 61));
        session.HandleEvent(Info(62, Row("a2", "after that", "started")));

        // Then
        Assert.Equal(1, Count(session, "after that"));
        Assert.Empty(session.Queued);
    }
}
