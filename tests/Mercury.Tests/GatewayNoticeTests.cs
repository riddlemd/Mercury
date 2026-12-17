using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

public class GatewayNoticeTests
{
    private static JsonNode? J(string json) => JsonNode.Parse(json);

    [Theory]
    [InlineData("async_delegation_complete", """{"display_text":"Subagent Task Completed: write docs"}""", "Subagent Task Completed: write docs")]
    [InlineData("async_delegation_complete", "\"{\\\"display_text\\\":\\\"From text JSON\\\"}\"", "From text JSON")]
    [InlineData("async_delegation_complete", """{"task_count":3}""", "3 background agents finished")]
    [InlineData("async_delegation_complete", """{"task_count":1}""", "1 background agent finished")]
    [InlineData("async_delegation_complete", "null", "Background agent work finished")]
    [InlineData("process_complete", """{"display_text":"  "}""", "Background process finished")]
    [InlineData("model_switch", "null", "Model changed")]
    [InlineData("auto_continue", "null", "Resumed interrupted turn")]
    [InlineData("personality_switch", "null", "Personality changed")]
    [InlineData("internal_notification", "null", "Hermes notice")]
    public void Given_a_notice_row_When_titled_Then_the_gateways_text_wins_else_the_kinds_words(string kind, string metadata, string title)
    {
        // Given / When / Then
        Assert.Equal(title, GatewayNotice.Title(kind, J(metadata)));
    }

    [Fact]
    public void Given_a_delegation_batch_When_its_body_is_read_Then_only_the_task_results_remain()
    {
        // Given
        var content = "[ASYNC DELEGATION BATCH COMPLETE — deleg_1]\nheader line\n\n--- ✓ TASK 1/2: Write the doc\nacross lines  (status=completed, api_calls=3) ---\nFirst result.\n--- ✗ TASK 2/2: Probe  (status=failed) ---\nSecond result.\nFull live transcript (complete tool/assistant trace): /tmp/x.log\n";

        // When
        var body = GatewayNotice.Body(content);

        // Then
        Assert.Equal("First result.\n\nSecond result.", body);
    }

    [Fact]
    public void Given_a_single_delegation_When_its_body_is_read_Then_the_result_after_its_header_remains()
    {
        // Given / When / Then
        Assert.Equal("Done it.", GatewayNotice.Body("[ASYNC DELEGATION COMPLETE]\nmeta\n--- RESULT ---\nDone it.\n"));
        Assert.Null(GatewayNotice.Body("[ASYNC DELEGATION COMPLETE]\nno result header"));
    }

    [Fact]
    public void Given_background_process_blocks_When_their_body_is_read_Then_the_wrappers_and_batch_header_go()
    {
        // Given
        var content = "[IMPORTANT: 2 background processes completed.]\n\n[IMPORTANT: Process a finished (exit 0).]\n\n[IMPORTANT: Process b finished (exit 1).]";

        // When
        var body = GatewayNotice.Body(content);

        // Then
        Assert.Equal("Process a finished (exit 0).\n\nProcess b finished (exit 1).", body);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public void Given_no_content_When_read_Then_there_is_no_body(string? content)
    {
        // Given / When / Then
        Assert.Null(GatewayNotice.Body(content));
    }

    [Fact]
    public void Given_stored_rows_with_a_notice_and_hidden_scaffolding_When_built_Then_the_notice_is_a_line_and_scaffolding_is_gone()
    {
        // Given
        var rows = new JsonArray
        {
            new JsonObject { ["role"] = "user", ["text"] = "hello", ["row_id"] = 1 },
            new JsonObject { ["role"] = "assistant", ["text"] = "hi", ["row_id"] = 2 },
            new JsonObject { ["role"] = "user", ["text"] = "[ASYNC DELEGATION COMPLETE]\n--- RESULT ---\nDone.", ["row_id"] = 3,
                ["display_kind"] = "async_delegation_complete", ["display_metadata"] = new JsonObject { ["display_text"] = "Subagent Task Completed: x" } },
            new JsonObject { ["role"] = "user", ["text"] = "wake up", ["row_id"] = 4, ["display_kind"] = "hidden" },
            new JsonObject { ["role"] = "assistant", ["text"] = "scaffold", ["row_id"] = 5, ["display_kind"] = "hidden" },
            new JsonObject { ["role"] = "assistant", ["text"] = "Noted.", ["row_id"] = 6 },
        };

        // When
        var messages = TranscriptBuilder.Build(rows);

        // Then
        Assert.Equal(["User:hello", "Assistant:hi", "System[Subagent Task Completed: x]:Done.", "Assistant:Noted."],
            messages.Select(m => $"{m.Role}{(m.Notice is { } n ? $"[{n}]" : "")}:{m.PlainText}"));
    }

    private static long s_seq = 900;

    private static GatewayEvent Ev(string type, JsonObject payload) =>
        new(type, "s1", payload, new JsonObject { ["seq"] = Interlocked.Increment(ref s_seq), ["session_id"] = "s1", ["type"] = type });

    [Fact]
    public void Given_a_turn_the_gateway_starts_for_a_finished_process_When_it_starts_Then_a_notice_opens_it_not_a_message_of_the_persons()
    {
        // Given: the queued copy of the gateway's text already shown as a started prompt
        var messages = new List<ChatMessage>();
        var reducer = new TurnReducer(messages);
        var raw = "[IMPORTANT: Background process p1 completed normally (exit code 0).]";
        reducer.AddStartedPrompt(raw);

        // When
        reducer.Apply(Ev("message.start", new JsonObject { ["turn_id"] = "t1", ["display_kind"] = "process_complete", ["text"] = raw }));
        reducer.Apply(Ev("message.delta", new JsonObject { ["turn_id"] = "t1", ["segment"] = 0, ["offset"] = 0, ["text"] = "ok" }));

        // Then
        Assert.Equal(["System[Background process finished]:Background process p1 completed normally (exit code 0).", "Assistant:ok"],
            messages.Select(m => $"{m.Role}{(m.Notice is { } n ? $"[{n}]" : "")}:{m.PlainText}"));
    }

    [Fact]
    public void Given_a_live_notice_start_with_its_own_title_When_it_starts_Then_the_line_uses_that_title()
    {
        // Given
        var messages = new List<ChatMessage>();
        var reducer = new TurnReducer(messages);

        // When
        reducer.Apply(Ev("message.start", new JsonObject
        {
            ["turn_id"] = "t2", ["display_kind"] = "process_complete", ["display_text"] = "Background Process Finished: make test",
            ["text"] = "[IMPORTANT: Background process p2 completed normally (exit code 0).]",
        }));

        // Then
        Assert.Equal("Background Process Finished: make test", messages[0].Notice);
    }

    [Fact]
    public void Given_an_ordinary_turn_When_it_starts_Then_the_persons_prompt_is_confirmed_as_before()
    {
        // Given
        var messages = new List<ChatMessage>();
        var reducer = new TurnReducer(messages);
        var prompt = reducer.AddPrompt("hi");

        // When
        reducer.Apply(Ev("message.start", new JsonObject { ["turn_id"] = "t1" }));

        // Then
        Assert.False(prompt.Unconfirmed);
        Assert.DoesNotContain(messages, m => m.Notice is not null);
    }

    [Fact]
    public void Given_a_hidden_turn_When_it_starts_Then_no_prompt_is_confirmed_by_it()
    {
        // Given
        var messages = new List<ChatMessage>();
        var reducer = new TurnReducer(messages);
        var prompt = reducer.AddPrompt("hi");

        // When
        reducer.Apply(Ev("message.start", new JsonObject { ["turn_id"] = "t1", ["display_kind"] = "hidden" }));

        // Then
        Assert.True(prompt.Unconfirmed);
    }
}
