using System.Text.Json.Nodes;
using Mercury.Core;
using Mercury.Core.Chat;

namespace Mercury.Tests;

/// <summary>Opening a chat while its turn is running: the ring rebuilds the live turn, the activity line shows at once.</summary>
public class ChatSessionMidTurnTests
{
    private const long LastSeq = 1000;

    /// <summary>A ring the way the gateway answers: wrong epoch or a cursor before what it holds means snapshot_required.</summary>
    private static Func<JsonObject, JsonNode?> Ring(long oldestHeld, params string[] frames) => p =>
    {
        var cursor = JsonNumber.Long(p["last_sequence"]) ?? 0;
        if (p["replay_epoch"]?.GetValue<string>() != "ep1" || cursor < oldestHeld)
            return JsonNode.Parse("""{"events":[],"truncated":true,"snapshot_required":true}""");
        var events = new JsonArray();
        foreach (var f in frames.Select(f => JsonNode.Parse(f)!.AsObject()).Where(f => JsonNumber.Long(f["seq"]) > cursor))
            events.Add(f);
        return new JsonObject { ["events"] = events, ["truncated"] = false, ["snapshot_required"] = false };
    };

    private static (FakeRpc Rpc, ChatSession Session) Running(Func<JsonObject, JsonNode?> ring, JsonObject? page = null)
    {
        var rpc = new FakeRpc();
        rpc.Answers["session.resume"] = _ => FakeRpc.Snapshot(lastSeq: LastSeq, generation: 7, running: true);
        rpc.Answers["session.transcript"] = _ => page ?? FakeRpc.Page(null, "earlier question", "earlier answer", "current question");
        rpc.Answers["session.events.since"] = ring;
        return (rpc, new ChatSession(rpc, "default", "s1", true));
    }

    private static string F(long seq, string type, string payload, long gen = 7) =>
        $$"""{"type":"{{type}}","session_id":"s1","seq":{{seq}},"execution_generation":{{gen}},"payload":{{payload}}}""";

    [Fact]
    public async Task Given_a_running_turn_When_opening_Then_the_replay_asks_with_the_snapshots_epoch_and_narrows_until_the_ring_answers()
    {
        // Given: the ring holds only the last 120 frames, so the 500 and 250 windows come back snapshot_required.
        var (rpc, session) = Running(Ring(LastSeq - 120, F(950, "message.start", """{"turn_id":"t"}""")));

        // When
        await session.OpenAsync();

        // Then
        var asks = rpc.Calls.Where(c => c.Method == "session.events.since").Select(c => c.Params).ToList();
        Assert.All(asks, a => Assert.Equal("ep1", a["replay_epoch"]!.GetValue<string>()));
        Assert.Equal([500L, 750L, 900L], asks.Select(a => a["last_sequence"]!.GetValue<long>()));
        Assert.True(session.Messages[^1].Pending);
    }

    [Fact]
    public async Task Given_the_ring_holds_the_whole_turn_When_opening_Then_the_running_tool_and_streamed_text_show_once()
    {
        // Given
        var (_, session) = Running(Ring(0,
            F(900, "message.start", """{"turn_id":"t"}"""),
            F(901, "reasoning.delta", """{"text":"let me look"}"""),
            F(902, "message.delta", """{"text":"Checking.","turn_id":"t","segment":0,"offset":0}"""),
            F(903, "tool.start", """{"tool_id":"call-1","name":"terminal","context":"ls"}"""),
            F(880, "message.complete", """{"text":"older turn"}""", gen: 6)),
            page: FakeRpc.Page(null, "current question", "Checking."));

        // When
        await session.OpenAsync();

        // Then: the stored partial "Checking." is replaced by the live bubble, which holds it once.
        var live = session.Messages[^1];
        Assert.Equal(["current question", "Checking."], session.Messages.Select(m => m.PlainText));
        Assert.True(live.Pending);
        Assert.Equal(["ReasoningPart", "TextPart", "ToolPart"], live.Parts.Select(p => p.GetType().Name));
        Assert.Equal(ToolStatus.Running, ((ToolPart)live.Parts[2]).Status);
        Assert.Equal(("Running command", "ls"), (session.Activity!.Text, session.Activity.Detail));
    }

    [Fact]
    public async Task Given_a_turn_with_no_stored_prompt_When_opening_Then_the_previous_finished_answer_stays()
    {
        // Given: an automation turn: the transcript ends with an earlier, finished answer the live turn does not contain.
        var (_, session) = Running(Ring(0,
            F(900, "message.start", """{"turn_id":"t"}"""),
            F(901, "message.delta", """{"text":"New work.","turn_id":"t","segment":0,"offset":0}""")),
            page: FakeRpc.Page(null, "question", "earlier answer"));

        // When
        await session.OpenAsync();

        // Then
        Assert.Equal(["question", "earlier answer", "New work."], session.Messages.Select(m => m.PlainText));
    }

    [Fact]
    public async Task Given_the_turns_start_has_left_the_ring_When_opening_Then_tools_replay_but_stored_text_is_not_doubled()
    {
        // Given: only the turn's tail is held; its text so far is already in the stored rows.
        var (_, session) = Running(Ring(0,
            F(990, "message.delta", """{"text":"Stored already.","turn_id":"t","segment":0,"offset":0}"""),
            F(991, "tool.start", """{"tool_id":"call-9","name":"read_file","context":"a.txt"}""")),
            page: FakeRpc.Page(null, "question", "Stored already."));

        // When
        await session.OpenAsync();

        // Then
        Assert.Single(session.Messages, m => m.PlainText.Contains("Stored already.", StringComparison.Ordinal));
        Assert.Contains(session.Messages[^1].Parts, p => p is ToolPart { ToolId: "call-9", Status: ToolStatus.Running });
        Assert.Equal("Reading file", session.Activity!.Text);
    }

    [Fact]
    public async Task Given_a_running_turn_When_opening_Then_the_activity_clock_counts_from_the_stored_prompt()
    {
        // Given
        var asked = DateTimeOffset.Now.AddMinutes(-3);
        var page = new JsonObject
        {
            ["rows"] = new JsonArray(new JsonObject { ["role"] = "user", ["text"] = "go", ["timestamp"] = asked.ToUnixTimeMilliseconds() / 1000.0 }),
            ["next_cursor"] = null,
        };
        var (_, session) = Running(Ring(0, F(990, "agent.step", """{"iteration":4}""")), page);

        // When
        await session.OpenAsync();

        // Then
        Assert.NotNull(session.Activity);
        Assert.InRange((session.ActivityStarted!.Value - asked).Duration().TotalSeconds, 0, 1);
    }

    [Fact]
    public async Task Given_the_ring_never_answers_When_opening_Then_the_turn_still_shows_as_working()
    {
        // Given
        var (_, session) = Running(Ring(long.MaxValue));

        // When
        await session.OpenAsync();

        // Then
        Assert.True(session.TurnLive);
        Assert.Equal("Waiting for response", session.Activity!.Text);
    }
}
