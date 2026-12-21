using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

/// <summary>
/// A turn another agent's delivery starts in an open chat: the gateway stores the "Message from …" row but streams only
/// message.start and the deltas, so the chat reads the transcript once and merges the missing user row in front of the
/// live reply.
/// </summary>
public class ChatSessionInboundNoteTests
{
    private const string Note = "Message from 🤖 Sam (@sam): can you check the build?";

    private static JsonObject Row(string role, string text, long id) => new() { ["role"] = role, ["text"] = text, ["row_id"] = id };

    private static JsonObject PageOf(params JsonObject[] rows) => new() { ["rows"] = new JsonArray(rows.Select(r => (JsonNode?)r.DeepClone()).ToArray()), ["next_cursor"] = null };

    private static JsonObject[] Before() => [Row("user", "hello", 1), Row("assistant", "hi", 2)];

    private static JsonObject[] WithNote() => [.. Before(), Row("user", Note, 3)];

    private sealed class Chat
    {
        public FakeRpc Rpc { get; } = new();
        public ChatSession Session { get; } = null!;
        public JsonObject[] Stored { get; set; } = Before();

        public Chat()
        {
            Rpc.Answers["session.resume"] = _ => FakeRpc.Snapshot();
            Rpc.Answers["session.transcript"] = _ => PageOf(Stored);
            Session = new ChatSession(Rpc, "default", "s1", true);
        }

        public int Reads => Rpc.Calls.Count(c => c.Method == "session.transcript");

        public void Send(string type, string payload) => Session.HandleEvent(new GatewayEvent(type, "s1", JsonNode.Parse(payload), null));

        public void Start(string turn = "t1") => Send("message.start", $$"""{"turn_id":"{{turn}}"}""");

        public string[] Texts => [.. Session.Messages.Select(m => m.PlainText)];
    }

    private static async Task<Chat> Opened()
    {
        var chat = new Chat();
        await chat.Session.OpenAsync();
        return chat;
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 300 && !done(); i++) await Task.Delay(10);
    }

    [Fact]
    public async Task Given_an_open_chat_When_a_turn_starts_with_no_local_prompt_Then_the_agent_note_shows_before_the_live_reply()
    {
        // Given
        var chat = await Opened();
        chat.Stored = WithNote();

        // When
        chat.Start();
        chat.Send("message.delta", """{"text":"On it.","turn_id":"t1","segment":0,"offset":0}""");
        await Until(() => chat.Session.Messages.Count == 4);

        // Then
        Assert.Equal(["hello", "hi", Note, "On it."], chat.Texts);
        Assert.True(chat.Session.Messages[^1].Pending);
        Assert.Equal(ChatRole.User, chat.Session.Messages[2].Role);
    }

    [Fact]
    public async Task Given_a_local_prompt_awaiting_confirmation_When_the_turn_starts_Then_the_transcript_is_not_read_again()
    {
        // Given
        var chat = await Opened();
        await chat.Session.SendAsync("my own question");
        var reads = chat.Reads;

        // When
        chat.Start();
        await Task.Delay(250);

        // Then
        Assert.Equal(reads, chat.Reads);
        Assert.Equal(["hello", "hi", "my own question"], chat.Texts[..3]);
    }

    [Fact]
    public async Task Given_a_streaming_turn_When_the_merge_lands_mid_stream_Then_the_live_bubble_and_its_text_survive()
    {
        // Given
        var chat = await Opened();
        chat.Stored = WithNote();
        var gate = chat.Rpc.Gates["session.transcript"] = new TaskCompletionSource();
        chat.Start();
        chat.Send("message.delta", """{"text":"Looking","turn_id":"t1","segment":0,"offset":0}""");
        chat.Send("tool.start", """{"tool_id":"c1","name":"terminal","context":"ls"}""");
        var live = chat.Session.Messages[^1];

        // When
        gate.SetResult();
        await Until(() => chat.Session.Messages.Count == 4);
        chat.Send("message.delta", """{"text":" around","turn_id":"t1","segment":0,"offset":7}""");

        // Then
        Assert.Same(live, chat.Session.Messages[^1]);
        Assert.True(live.Pending);
        Assert.Equal("Looking around", live.PlainText);
        Assert.Contains(live.Parts, p => p is ToolPart { ToolId: "c1" });
        Assert.Equal(Note, chat.Session.Messages[2].PlainText);
    }

    [Fact]
    public async Task Given_a_started_turn_When_the_same_start_is_replayed_Then_the_transcript_is_read_once()
    {
        // Given
        var chat = await Opened();
        chat.Stored = WithNote();
        var reads = chat.Reads;

        // When
        chat.Start();
        await Until(() => chat.Session.Messages.Count == 4);
        chat.Start();
        chat.Start();
        await Task.Delay(250);

        // Then
        Assert.Equal(reads + 1, chat.Reads);
        Assert.Single(chat.Session.Messages, m => m.PlainText == Note);
    }

    [Fact]
    public async Task Given_the_start_time_read_failed_When_the_turn_completes_Then_the_backstop_read_adds_the_note()
    {
        // Given
        var chat = await Opened();
        chat.Rpc.Failures["session.transcript"] = new GatewayRpcException("session.transcript", -32000, "boom");
        chat.Start();
        await Until(() => chat.Reads == 2);
        await Task.Delay(100);
        Assert.DoesNotContain(Note, chat.Texts);
        chat.Rpc.Failures.Remove("session.transcript");
        chat.Stored = WithNote();

        // When
        chat.Send("message.delta", """{"text":"Done.","turn_id":"t1","segment":0,"offset":0}""");
        chat.Send("message.complete", """{"text":"Done.","turn_id":"t1"}""");
        await Until(() => chat.Texts.Contains(Note));

        // Then
        Assert.Equal(["hello", "hi", Note, "Done."], chat.Texts);
        Assert.Equal(3, chat.Reads);
    }

    [Fact]
    public async Task Given_the_start_read_found_the_note_When_the_turn_completes_Then_no_second_read_happens()
    {
        // Given
        var chat = await Opened();
        chat.Stored = WithNote();
        chat.Start();
        await Until(() => chat.Texts.Contains(Note));
        var reads = chat.Reads;

        // When
        chat.Send("message.complete", """{"text":"Done.","turn_id":"t1"}""");
        await Task.Delay(250);

        // Then
        Assert.Equal(reads, chat.Reads);
    }

    [Fact]
    public async Task Given_the_row_is_already_shown_When_the_merge_runs_Then_it_is_not_duplicated()
    {
        // Given
        var chat = new Chat { Stored = WithNote() };
        await chat.Session.OpenAsync();
        var reads = chat.Reads;

        // When
        chat.Start();
        await Until(() => chat.Reads > reads);
        await Task.Delay(100);

        // Then
        Assert.Single(chat.Session.Messages, m => m.PlainText == Note);
        Assert.Equal(["hello", "hi", Note], chat.Texts[..3]);
    }

    [Fact]
    public async Task Given_a_confirmed_local_prompt_with_no_row_id_When_a_later_turn_merges_Then_its_stored_copy_is_not_added_twice()
    {
        // Given
        var chat = await Opened();
        await chat.Session.SendAsync("my own question");
        chat.Start("t1");
        chat.Send("message.complete", """{"text":"ok","turn_id":"t1"}""");
        chat.Stored = [.. Before(), Row("user", "my own question", 3), Row("assistant", "ok", 4), Row("user", Note, 5)];
        var reads = chat.Reads;

        // When
        chat.Start("t2");
        await Until(() => chat.Texts.Contains(Note));

        // Then
        Assert.Single(chat.Session.Messages, m => m.PlainText == "my own question");
        Assert.Single(chat.Session.Messages, m => m.PlainText == Note);
        Assert.Equal(reads + 1, chat.Reads);
    }

    [Fact]
    public async Task Given_a_read_in_flight_When_the_turn_completes_Then_no_second_read_runs_alongside_it()
    {
        // Given
        var chat = await Opened();
        chat.Stored = WithNote();
        var gate = chat.Rpc.Gates["session.transcript"] = new TaskCompletionSource();
        var reads = chat.Reads;
        chat.Start();
        await Until(() => chat.Reads == reads + 1);

        // When
        chat.Send("message.complete", """{"text":"Done.","turn_id":"t1"}""");
        await Task.Delay(150);

        // Then
        Assert.Equal(reads + 1, chat.Reads);
        gate.SetResult();
        await Until(() => chat.Texts.Contains(Note));
        Assert.Single(chat.Session.Messages, m => m.PlainText == Note);
    }

    [Fact]
    public async Task Given_a_started_turn_with_the_note_merged_When_it_completes_Then_the_note_stays_before_the_reply()
    {
        // Given
        var chat = await Opened();
        chat.Stored = WithNote();
        chat.Start();
        await Until(() => chat.Texts.Contains(Note));

        // When
        chat.Send("message.delta", """{"text":"All good.","turn_id":"t1","segment":0,"offset":0}""");
        chat.Send("message.complete", """{"text":"All good.","turn_id":"t1"}""");

        // Then
        Assert.Equal(["hello", "hi", Note, "All good."], chat.Texts);
        Assert.False(chat.Session.Messages[^1].Pending);
    }
}
