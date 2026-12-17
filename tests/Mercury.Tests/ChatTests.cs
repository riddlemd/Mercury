using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

internal static class ChatFixtures
{
    public static string Path(string name) => System.IO.Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    /// <summary>A real turn captured from the gateway: start, tool call, two text deltas, complete.</summary>
    public static List<GatewayEvent> Turn() => [.. File.ReadAllLines(Path("turn-with-tool.jsonl"))
        .Where(l => l.Length > 0)
        .Select(l => (JsonObject)JsonNode.Parse(l)!)
        .Select(o => new GatewayEvent(o["type"]!.GetValue<string>(), o["session_id"]?.GetValue<string>(), o["payload"], o))];

    public static GatewayEvent Ev(string type, string payload, long? seq = null) =>
        new(type, "s1", JsonNode.Parse(payload), seq is null ? null : new JsonObject { ["seq"] = seq });

    public static GatewayEvent Delta(string text, int segment, int offset, string turn = "t1", long? seq = null) =>
        Ev("message.delta", new JsonObject { ["text"] = text, ["turn_id"] = turn, ["segment"] = segment, ["offset"] = offset }.ToJsonString(), seq);
}

public class TranscriptBuilderTests
{
    [Fact]
    public void Given_the_captured_turn_transcript_When_building_Then_the_prompt_and_one_assistant_bubble_with_the_tool_then_text()
    {
        // Given
        var rows = JsonNode.Parse(File.ReadAllText(ChatFixtures.Path("turn-transcript.json")))!["rows"]!.AsArray();

        // When
        var messages = TranscriptBuilder.Build(rows);

        // Then
        Assert.Equal([ChatRole.User, ChatRole.Assistant], messages.Select(m => m.Role));
        var turn = messages[1];
        Assert.IsType<ToolPart>(turn.Parts[0]);
        Assert.Equal(("terminal", "echo mercury-probe"), (((ToolPart)turn.Parts[0]).Name, ((ToolPart)turn.Parts[0]).Context));
        Assert.Equal("The command printed **mercury-probe**.", ((TextPart)turn.Parts[1]).Text);
        Assert.Equal(31461, turn.RowId);
    }

    [Fact]
    public void Given_two_turns_When_building_Then_each_user_row_starts_a_bubble_and_its_replies_join_one()
    {
        // Given
        var rows = JsonNode.Parse("""
            [{"role":"user","text":"a","row_id":1},{"role":"assistant","text":"thinking aloud","row_id":2},
             {"role":"tool","name":"read","tool_call_id":"c1"},{"role":"assistant","text":"done","row_id":4},
             {"role":"user","text":"b","row_id":5},{"role":"assistant","text":"ok","row_id":6}]
            """)!.AsArray();

        // When
        var messages = TranscriptBuilder.Build(rows);

        // Then
        Assert.Equal(["user", "assistant", "user", "assistant"], messages.Select(m => m.Role.ToString().ToLowerInvariant()));
        Assert.Equal(["TextPart", "ToolPart", "TextPart"], messages[1].Parts.Select(p => p.GetType().Name));
        Assert.Equal(["u1", "a2", "u5", "a6"], messages.Select(m => m.Id));
    }

    [Fact]
    public void Given_reasoning_stored_twice_over_When_building_Then_it_shows_once()
    {
        // Given
        var once = "I'm tracing the case where the stream skips message.start.\n\nI'm settling on the fix.";
        var rows = new JsonArray(
            new JsonObject { ["role"] = "user", ["text"] = "q" },
            new JsonObject { ["role"] = "assistant", ["text"] = "a", ["reasoning"] = once + "\n\n" + once });

        // When
        var turn = TranscriptBuilder.Build(rows)[1];

        // Then
        Assert.Equal(once, ((ReasoningPart)turn.Parts[0]).Text);
    }

    [Theory]
    [InlineData("A long thought that starts the same way, every time. A long thought that starts the same way, every time, then goes elsewhere.")]
    [InlineData("short")]
    [InlineData("Step one of the plan is to read the file carefully. Then step two of the plan is to change it.")]
    public void Given_reasoning_that_is_not_an_exact_repeat_When_collapsing_Then_it_is_kept_whole(string text)
    {
        // Given / When
        var result = TranscriptBuilder.CollapseRepeat(text);

        // Then
        Assert.Equal(text, result);
    }

    [Fact]
    public void Given_an_assistant_row_with_reasoning_When_building_Then_reasoning_comes_before_its_text()
    {
        // Given
        var rows = JsonNode.Parse("""[{"role":"user","text":"q"},{"role":"assistant","text":"answer","reasoning":"because"}]""")!.AsArray();

        // When
        var turn = TranscriptBuilder.Build(rows)[1];

        // Then
        Assert.Equal("because", ((ReasoningPart)turn.Parts[0]).Text);
        Assert.Equal("answer", ((TextPart)turn.Parts[1]).Text);
    }

    [Fact]
    public void Given_a_compaction_row_and_an_empty_system_row_When_building_Then_only_the_compaction_shows()
    {
        // Given
        var rows = JsonNode.Parse("""[{"role":"system","text":"","row_kind":"message"},{"role":"system","row_kind":"compaction","text":"12 messages compacted"}]""")!.AsArray();

        // When
        var messages = TranscriptBuilder.Build(rows);

        // Then
        Assert.Equal("12 messages compacted", Assert.Single(messages).PlainText);
    }

    [Fact]
    public void Given_a_tool_row_with_stored_content_When_building_Then_its_result_is_kept()
    {
        // Given
        var rows = JsonNode.Parse("""[{"role":"user","text":"q"},{"role":"tool","name":"write_file","tool_call_id":"w","content":"wrote 3 lines"}]""")!.AsArray();

        // When
        var tool = (ToolPart)TranscriptBuilder.Build(rows)[1].Parts[0];

        // Then
        Assert.Equal(("wrote 3 lines", ToolStatus.Done), (tool.Result, tool.Status));
    }
}

public class TurnReducerTests
{
    [Fact]
    public void Given_the_captured_turn_When_applied_Then_one_settled_bubble_holds_the_tool_then_the_final_text()
    {
        // Given
        var messages = new List<ChatMessage>();
        var reducer = new TurnReducer(messages);

        // When
        foreach (var e in ChatFixtures.Turn()) reducer.Apply(e);

        // Then
        var turn = Assert.Single(messages);
        Assert.False(turn.Pending);
        Assert.False(reducer.TurnLive);
        var tool = Assert.IsType<ToolPart>(turn.Parts[0]);
        Assert.Equal((ToolStatus.Done, "terminal"), (tool.Status, tool.Name));
        Assert.Contains("mercury-probe", tool.Result);
        Assert.Equal("The command printed **mercury-probe**.", Assert.IsType<TextPart>(turn.Parts[1]).Text);
        Assert.Equal(2, turn.Parts.Count);
    }

    [Fact]
    public void Given_the_captured_turn_When_every_frame_is_delivered_twice_Then_nothing_paints_twice()
    {
        // Given
        var messages = new List<ChatMessage>();
        var reducer = new TurnReducer(messages);

        // When
        foreach (var e in ChatFixtures.Turn()) { reducer.Apply(e); reducer.Apply(e); }

        // Then
        var turn = Assert.Single(messages);
        Assert.Equal(2, turn.Parts.Count);
        Assert.Equal("The command printed **mercury-probe**.", ((TextPart)turn.Parts[1]).Text);
    }

    [Fact]
    public void Given_streaming_deltas_When_applied_Then_text_accumulates_in_one_part_while_pending()
    {
        // Given
        var messages = new List<ChatMessage>();
        var reducer = new TurnReducer(messages);
        reducer.Apply(ChatFixtures.Ev("message.start", """{"turn_id":"t1"}"""));

        // When
        var first = reducer.Apply(ChatFixtures.Delta("Hello", 0, 0));
        reducer.Apply(ChatFixtures.Delta(", world", 0, 5));

        // Then
        Assert.Equal(TurnChange.Text, first);
        Assert.Equal("Hello, world", messages[0].PlainText);
        Assert.True(messages[0].Pending);
        Assert.True(reducer.TurnLive);
    }

    [Fact]
    public void Given_an_overlapping_resend_When_applied_Then_only_the_new_tail_is_added()
    {
        // Given
        var messages = new List<ChatMessage>();
        var reducer = new TurnReducer(messages);
        reducer.Apply(ChatFixtures.Ev("message.start", """{"turn_id":"t1"}"""));
        reducer.Apply(ChatFixtures.Delta("Hello", 0, 0));

        // When
        reducer.Apply(ChatFixtures.Delta("lo there", 0, 3));

        // Then
        Assert.Equal("Hello there", messages[0].PlainText);
    }

    [Fact]
    public void Given_a_frame_from_an_earlier_segment_When_applied_Then_it_is_dropped()
    {
        // Given
        var messages = new List<ChatMessage>();
        var reducer = new TurnReducer(messages);
        reducer.Apply(ChatFixtures.Ev("message.start", """{"turn_id":"t1"}"""));
        reducer.Apply(ChatFixtures.Delta("one", 0, 0));
        reducer.Apply(ChatFixtures.Delta("two", 1, 0));

        // When
        var change = reducer.Apply(ChatFixtures.Delta("onemore", 0, 0));

        // Then
        Assert.Equal(TurnChange.None, change);
        Assert.Equal(["one", "two"], messages[0].Parts.OfType<TextPart>().Select(t => t.Text));
    }

    [Fact]
    public void Given_text_then_a_tool_then_text_When_streamed_Then_the_tool_stays_between_two_text_parts()
    {
        // Given
        var messages = new List<ChatMessage>();
        var reducer = new TurnReducer(messages);
        reducer.Apply(ChatFixtures.Ev("message.start", """{"turn_id":"t1"}"""));
        reducer.Apply(ChatFixtures.Delta("Let me check.", 0, 0));

        // When
        reducer.Apply(ChatFixtures.Ev("tool.start", """{"tool_id":"x","name":"read_file","context":"a.txt"}"""));
        reducer.Apply(ChatFixtures.Ev("tool.complete", """{"tool_id":"x","name":"read_file","result_text":"ok","duration_s":0.5}"""));
        reducer.Apply(ChatFixtures.Delta("\n\nIt says ok.", 1, 0));

        // Then
        Assert.Equal(["TextPart", "ToolPart", "TextPart"], messages[0].Parts.Select(p => p.GetType().Name));
        Assert.Equal("It says ok.", ((TextPart)messages[0].Parts[2]).Text);
        Assert.Equal((ToolStatus.Done, 0.5), (((ToolPart)messages[0].Parts[1]).Status, ((ToolPart)messages[0].Parts[1]).DurationS));
    }

    [Fact]
    public void Given_a_sealed_interim_When_more_text_streams_in_the_same_segment_Then_it_opens_a_new_part()
    {
        // Given
        var messages = new List<ChatMessage>();
        var reducer = new TurnReducer(messages);
        reducer.Apply(ChatFixtures.Ev("message.start", """{"turn_id":"t1"}"""));
        reducer.Apply(ChatFixtures.Delta("commentary", 0, 0));

        // When
        reducer.Apply(ChatFixtures.Ev("message.interim", """{"text":"commentary","turn_id":"t1","segment":0}"""));
        reducer.Apply(ChatFixtures.Delta("answer", 1, 0));

        // Then
        Assert.Equal(["commentary", "answer"], messages[0].Parts.OfType<TextPart>().Select(t => t.Text));
    }

    [Fact]
    public void Given_an_older_chunk_already_covered_When_resent_Then_nothing_changes()
    {
        // Given
        var messages = new List<ChatMessage>();
        var reducer = new TurnReducer(messages);
        reducer.Apply(ChatFixtures.Ev("message.start", """{"turn_id":"t1"}"""));
        reducer.Apply(ChatFixtures.Delta("Hello", 0, 0));
        reducer.Apply(ChatFixtures.Delta(" there", 0, 5));

        // When
        var change = reducer.Apply(ChatFixtures.Delta("Hel", 0, 0));

        // Then
        Assert.Equal(TurnChange.None, change);
        Assert.Equal("Hello there", messages[0].PlainText);
    }

    [Fact]
    public void Given_a_seal_for_an_earlier_segment_When_it_arrives_late_Then_the_current_text_stays_open()
    {
        // Given
        var messages = new List<ChatMessage>();
        var reducer = new TurnReducer(messages);
        reducer.Apply(ChatFixtures.Ev("message.start", """{"turn_id":"t1"}"""));
        reducer.Apply(ChatFixtures.Delta("first", 0, 0));
        reducer.Apply(ChatFixtures.Delta("second", 1, 0));

        // When
        reducer.Apply(ChatFixtures.Ev("message.interim", """{"text":"first","turn_id":"t1","segment":0}"""));
        reducer.Apply(ChatFixtures.Delta(" half", 1, 6));

        // Then
        Assert.Equal(["first", "second half"], messages[0].Parts.OfType<TextPart>().Select(t => t.Text));
    }

    [Fact]
    public void Given_unstamped_text_sealed_by_an_interim_When_more_text_streams_Then_it_opens_a_new_part()
    {
        // Given
        var messages = new List<ChatMessage>();
        var reducer = new TurnReducer(messages);
        reducer.Apply(ChatFixtures.Ev("message.start", """{"turn_id":"t1"}"""));
        reducer.Apply(ChatFixtures.Ev("message.delta", """{"text":"commentary"}"""));

        // When
        reducer.Apply(ChatFixtures.Ev("message.interim", """{"text":"commentary"}"""));
        reducer.Apply(ChatFixtures.Ev("message.delta", """{"text":"answer"}"""));

        // Then
        Assert.Equal(["commentary", "answer"], messages[0].Parts.OfType<TextPart>().Select(t => t.Text));
    }

    [Fact]
    public void Given_a_reply_streaming_When_a_prompt_is_sent_mid_turn_Then_the_reply_keeps_streaming_into_its_own_bubble_and_settles()
    {
        // Given
        var messages = new List<ChatMessage>();
        var reducer = new TurnReducer(messages);
        reducer.Apply(ChatFixtures.Ev("message.start", """{"turn_id":"t1"}"""));
        reducer.Apply(ChatFixtures.Delta("First part", 0, 0));

        // When
        reducer.AddPrompt("and also this");
        reducer.Apply(ChatFixtures.Delta(", second part", 0, 10));
        reducer.Apply(ChatFixtures.Ev("message.complete", """{"text":"First part, second part","status":"complete"}"""));

        // Then
        Assert.Equal(["First part, second part", "and also this"], messages.Select(m => m.PlainText));
        Assert.DoesNotContain(messages, m => m.Pending);
        Assert.False(reducer.TurnLive);
    }

    [Fact]
    public void Given_a_queued_prompt_When_its_turn_starts_Then_it_is_confirmed_and_the_new_reply_follows_it()
    {
        // Given
        var messages = new List<ChatMessage>();
        var reducer = new TurnReducer(messages);
        reducer.Apply(ChatFixtures.Ev("message.start", """{"turn_id":"t1"}"""));
        var queued = reducer.AddPrompt("next");
        reducer.Apply(ChatFixtures.Ev("message.complete", """{"text":"done","status":"complete"}"""));

        // When
        reducer.Apply(ChatFixtures.Ev("message.start", """{"turn_id":"t2"}"""));
        reducer.Apply(ChatFixtures.Delta("on it", 0, 0, turn: "t2"));

        // Then
        Assert.False(queued.Unconfirmed);
        Assert.Equal(["done", "next", "on it"], messages.Select(m => m.PlainText));
        Assert.Single(messages, m => m.Pending);
    }

    [Fact]
    public void Given_a_turn_whose_end_was_lost_When_the_next_turn_starts_Then_the_old_bubble_settles()
    {
        // Given
        var messages = new List<ChatMessage>();
        var reducer = new TurnReducer(messages);
        reducer.Apply(ChatFixtures.Ev("message.start", """{"turn_id":"t1"}"""));
        reducer.Apply(ChatFixtures.Delta("unfinished", 0, 0));

        // When
        reducer.Apply(ChatFixtures.Ev("message.start", """{"turn_id":"t2"}"""));

        // Then
        Assert.False(messages[0].Pending);
        Assert.True(messages[1].Pending);
    }

    [Fact]
    public void Given_a_live_bubble_When_the_gateway_says_not_running_well_after_the_send_Then_the_bubble_settles()
    {
        // Given
        var messages = new List<ChatMessage>();
        var reducer = new TurnReducer(messages);
        reducer.Apply(ChatFixtures.Ev("message.start", """{"turn_id":"t1"}"""));
        reducer.Apply(ChatFixtures.Ev("tool.start", """{"tool_id":"x","name":"terminal"}"""));

        // When
        var change = reducer.Apply(ChatFixtures.Ev("session.info", """{"running":false}"""));

        // Then
        Assert.Equal(TurnChange.Structure, change);
        Assert.False(messages[0].Pending);
        Assert.Equal(ToolStatus.Failed, ((ToolPart)messages[0].Parts[0]).Status);
        Assert.False(reducer.TurnLive);
    }

    [Fact]
    public void Given_a_prompt_just_sent_When_the_gateway_says_not_running_before_the_turn_starts_Then_the_wait_continues()
    {
        // Given
        var messages = new List<ChatMessage>();
        var reducer = new TurnReducer(messages);
        reducer.AddPrompt("go");

        // When
        var change = reducer.Apply(ChatFixtures.Ev("session.info", """{"running":false}"""));

        // Then
        Assert.Equal(TurnChange.None, change);
        Assert.True(reducer.TurnLive);
    }

    [Fact]
    public void Given_a_tool_start_delivered_twice_When_applied_Then_one_tool_part_exists()
    {
        // Given
        var messages = new List<ChatMessage>();
        var reducer = new TurnReducer(messages);
        var start = ChatFixtures.Ev("tool.start", """{"tool_id":"x","name":"terminal"}""");

        // When
        reducer.Apply(start);
        var second = reducer.Apply(start);

        // Then
        Assert.Equal(TurnChange.None, second);
        Assert.Single(messages[0].Parts);
    }

    [Fact]
    public void Given_a_late_tool_complete_after_the_turn_moved_on_When_applied_Then_it_completes_its_own_call()
    {
        // Given
        var messages = new List<ChatMessage>();
        var reducer = new TurnReducer(messages);
        reducer.Apply(ChatFixtures.Ev("message.start", """{"turn_id":"t1"}"""));
        reducer.Apply(ChatFixtures.Ev("tool.start", """{"tool_id":"bg","name":"terminal"}"""));
        reducer.Apply(ChatFixtures.Ev("message.complete", """{"text":"started it","status":"complete"}"""));
        reducer.Apply(ChatFixtures.Ev("message.start", """{"turn_id":"t2"}"""));

        // When
        reducer.Apply(ChatFixtures.Ev("tool.complete", """{"tool_id":"bg","name":"terminal","result_text":"finished"}"""));

        // Then
        var tool = (ToolPart)messages[0].Parts[0];
        Assert.Equal("finished", tool.Result);
        Assert.DoesNotContain(messages[1].Parts, p => p is ToolPart);
    }

    [Fact]
    public void Given_a_tool_complete_without_its_start_When_applied_Then_the_call_still_shows_done()
    {
        // Given
        var messages = new List<ChatMessage>();
        var reducer = new TurnReducer(messages);
        reducer.Apply(ChatFixtures.Ev("message.start", """{"turn_id":"t1"}"""));

        // When
        reducer.Apply(ChatFixtures.Ev("tool.complete", """{"tool_id":"y","name":"read","context":"x.txt","result_text":"r","is_error":true}"""));

        // Then
        var tool = (ToolPart)messages[0].Parts[0];
        Assert.Equal(("read", "x.txt", ToolStatus.Failed), (tool.Name, tool.Context, tool.Status));
    }

    [Fact]
    public void Given_streamed_text_that_differs_from_the_final_When_completing_Then_the_final_replaces_it_once()
    {
        // Given
        var messages = new List<ChatMessage>();
        var reducer = new TurnReducer(messages);
        reducer.Apply(ChatFixtures.Ev("message.start", """{"turn_id":"t1"}"""));
        reducer.Apply(ChatFixtures.Delta("Draft ans", 0, 0));

        // When
        reducer.Apply(ChatFixtures.Ev("message.complete", """{"text":"Final answer.","status":"complete"}"""));

        // Then
        Assert.Equal("Final answer.", Assert.Single(messages[0].Parts.OfType<TextPart>()).Text);
    }

    [Fact]
    public void Given_a_turn_with_no_streamed_text_When_completing_Then_the_final_text_appears()
    {
        // Given
        var messages = new List<ChatMessage>();
        var reducer = new TurnReducer(messages);
        reducer.Apply(ChatFixtures.Ev("message.start", """{"turn_id":"t1"}"""));

        // When
        reducer.Apply(ChatFixtures.Ev("message.complete", """{"text":"Only at the end.","status":"complete"}"""));

        // Then
        Assert.Equal("Only at the end.", messages[0].PlainText);
    }

    [Fact]
    public void Given_a_failed_turn_without_partial_text_When_completing_Then_the_error_shows_and_the_text_is_dropped()
    {
        // Given
        var messages = new List<ChatMessage>();
        var reducer = new TurnReducer(messages);
        reducer.Apply(ChatFixtures.Ev("message.start", """{"turn_id":"t1"}"""));
        reducer.Apply(ChatFixtures.Delta("half", 0, 0));

        // When
        reducer.Apply(ChatFixtures.Ev("message.complete", """{"status":"error","error":"rate limited"}"""));

        // Then
        Assert.Equal("rate limited", messages[0].Error);
        Assert.Empty(messages[0].Parts.OfType<TextPart>());
        Assert.False(reducer.TurnLive);
    }

    [Fact]
    public void Given_a_failed_turn_with_partial_text_When_completing_Then_the_partial_text_stays()
    {
        // Given
        var messages = new List<ChatMessage>();
        var reducer = new TurnReducer(messages);
        reducer.Apply(ChatFixtures.Ev("message.start", """{"turn_id":"t1"}"""));
        reducer.Apply(ChatFixtures.Delta("half", 0, 0));

        // When
        reducer.Apply(ChatFixtures.Ev("message.complete", """{"status":"error","error":"cut off","partial":true}"""));

        // Then
        Assert.Equal(("half", "cut off"), (messages[0].PlainText, messages[0].Error));
    }

    [Fact]
    public void Given_a_running_tool_When_the_turn_is_interrupted_Then_the_bubble_is_marked_and_the_tool_failed()
    {
        // Given
        var messages = new List<ChatMessage>();
        var reducer = new TurnReducer(messages);
        reducer.Apply(ChatFixtures.Ev("message.start", """{"turn_id":"t1"}"""));
        reducer.Apply(ChatFixtures.Ev("tool.start", """{"tool_id":"x","name":"terminal"}"""));

        // When
        reducer.Apply(ChatFixtures.Ev("message.complete", """{"status":"interrupted"}"""));

        // Then
        Assert.True(messages[0].Interrupted);
        Assert.Equal(ToolStatus.Failed, ((ToolPart)messages[0].Parts[0]).Status);
        Assert.False(messages[0].Pending);
    }

    [Fact]
    public void Given_a_sent_prompt_When_the_turn_starts_Then_the_prompt_is_confirmed()
    {
        // Given
        var messages = new List<ChatMessage>();
        var reducer = new TurnReducer(messages);
        var prompt = reducer.AddPrompt("hi");

        // When
        reducer.Apply(ChatFixtures.Ev("message.start", """{"turn_id":"t1"}"""));

        // Then
        Assert.False(prompt.Unconfirmed);
        Assert.Equal([ChatRole.User, ChatRole.Assistant], messages.Select(m => m.Role));
    }

    [Fact]
    public void Given_a_resent_start_for_the_live_turn_When_applied_Then_no_second_bubble_opens()
    {
        // Given
        var messages = new List<ChatMessage>();
        var reducer = new TurnReducer(messages);
        reducer.Apply(ChatFixtures.Ev("message.start", """{"turn_id":"t1"}"""));

        // When
        var change = reducer.Apply(ChatFixtures.Ev("message.start", """{"turn_id":"t1"}"""));

        // Then
        Assert.Equal(TurnChange.None, change);
        Assert.Single(messages);
    }

    [Fact]
    public void Given_deltas_for_a_turn_whose_start_was_missed_When_applied_Then_a_bubble_opens_for_them()
    {
        // Given
        var messages = new List<ChatMessage>();
        var reducer = new TurnReducer(messages);

        // When
        reducer.Apply(ChatFixtures.Delta("mid-stream", 2, 40, turn: "late"));

        // Then
        Assert.Equal("mid-stream", Assert.Single(messages).PlainText);
        Assert.True(messages[0].Pending);
    }

    [Fact]
    public void Given_reasoning_deltas_then_an_available_block_When_applied_Then_the_block_replaces_the_streamed_reasoning()
    {
        // Given
        var messages = new List<ChatMessage>();
        var reducer = new TurnReducer(messages);
        reducer.Apply(ChatFixtures.Ev("message.start", """{"turn_id":"t1"}"""));
        reducer.Apply(ChatFixtures.Ev("reasoning.delta", """{"text":"step "}"""));
        reducer.Apply(ChatFixtures.Ev("reasoning.delta", """{"text":"one"}"""));

        // When
        var streamed = ((ReasoningPart)messages[0].Parts[0]).Text;
        reducer.Apply(ChatFixtures.Ev("reasoning.available", """{"text":"full reasoning"}"""));

        // Then
        Assert.Equal(("step one", "full reasoning"), (streamed, ((ReasoningPart)messages[0].Parts[0]).Text));
    }

    [Fact]
    public void Given_a_part_changes_When_text_streams_Then_its_version_and_the_message_version_bump()
    {
        // Given
        var messages = new List<ChatMessage>();
        var reducer = new TurnReducer(messages);
        reducer.Apply(ChatFixtures.Ev("message.start", """{"turn_id":"t1"}"""));
        reducer.Apply(ChatFixtures.Delta("a", 0, 0));
        var (mv, pv) = (messages[0].Version, messages[0].Parts[0].Version);

        // When
        reducer.Apply(ChatFixtures.Delta("b", 0, 1));

        // Then
        Assert.True(messages[0].Version > mv && messages[0].Parts[0].Version > pv);
    }
}
