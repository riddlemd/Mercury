using System.Text.Json.Nodes;
using Mercury.Core.Chat;

namespace Mercury.Tests;

public class SubagentModelTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    private static JsonObject P(string json) => (JsonObject)JsonNode.Parse(json)!;

    [Fact]
    public void Given_a_childs_events_When_some_leave_the_model_out_or_empty_Then_the_last_named_model_is_kept()
    {
        // Given
        var tracker = new SubagentTracker(() => T0);
        tracker.Apply("subagent.start", P("""{"subagent_id":"a","goal":"g","model":"anthropic/claude-sonnet-4"}"""));

        // When
        tracker.Apply("subagent.progress", P("""{"subagent_id":"a","text":"step"}"""));
        var row = tracker.Apply("subagent.tool", P("""{"subagent_id":"a","tool_name":"terminal","model":""}"""))!;

        // Then
        Assert.Equal("anthropic/claude-sonnet-4", row.Model);
    }

    [Fact]
    public void Given_a_nested_child_When_its_own_events_name_another_model_Then_each_row_keeps_its_own()
    {
        // Given
        var tracker = new SubagentTracker(() => T0);
        tracker.Apply("subagent.start", P("""{"subagent_id":"a","goal":"parent","depth":0,"model":"anthropic/claude-opus-4"}"""));

        // When
        tracker.Apply("subagent.start", P("""{"subagent_id":"b","parent_id":"a","goal":"child","depth":1,"model":"openai/gpt-5-mini"}"""));

        // Then
        Assert.Equal(["anthropic/claude-opus-4", "openai/gpt-5-mini"], SubagentTracker.Tree(tracker.All).Select(t => t.Row.Model));
    }

    [Fact]
    public void Given_the_list_When_it_names_a_model_or_leaves_it_out_Then_a_named_one_wins_and_an_absent_one_keeps_what_was_heard()
    {
        // Given
        var tracker = new SubagentTracker(() => T0);
        tracker.Apply("subagent.start", P("""{"subagent_id":"a","goal":"first","model":"anthropic/claude-opus-4"}"""));
        tracker.Apply("subagent.start", P("""{"subagent_id":"b","goal":"second","model":"anthropic/claude-opus-4"}"""));

        // When
        tracker.Reconcile((JsonArray)JsonNode.Parse("""
            [{"subagent_id":"a","goal":"first","status":"running","model":"anthropic/claude-haiku-4"},
             {"subagent_id":"b","goal":"second","status":"running","model":""},
             {"subagent_id":"c","parent_id":"a","depth":1,"goal":"third","status":"running","model":"x-ai/grok-4"}]
            """)!);

        // Then
        Assert.Equal(["anthropic/claude-haiku-4", "anthropic/claude-opus-4", "x-ai/grok-4"], tracker.All.Select(r => r.Model));
    }

    [Theory]
    [InlineData("anthropic/claude-sonnet-4", "claude-sonnet-4")]
    [InlineData("openrouter/anthropic/claude-opus-4.1", "claude-opus-4.1")]
    [InlineData("gpt-5", "gpt-5")]
    [InlineData(" nous/hermes-4/ ", "hermes-4")]
    public void Given_a_model_id_When_shortened_Then_the_provider_prefix_goes(string model, string shown)
    {
        // Given / When / Then
        Assert.Equal(shown, SubagentTracker.ShortModel(model));
    }

    [Fact]
    public void Given_a_live_child_When_the_window_reads_it_Then_the_copy_and_its_card_row_keep_the_model()
    {
        // Given
        var tracker = new SubagentTracker(() => T0);
        var row = tracker.Apply("subagent.start", P("""{"subagent_id":"a","goal":"g","model":"anthropic/claude-sonnet-4"}"""), "t")!;

        // When
        var copy = row.Copy();
        var card = DelegateCard.Rows(new ToolPart { ToolId = "t", Name = DelegateCard.ToolName, Args = """{"goal":"g"}""" }, [copy]);

        // Then
        Assert.Equal("anthropic/claude-sonnet-4", copy.Model);
        Assert.Equal("anthropic/claude-sonnet-4", card![0].Model);
    }
}
