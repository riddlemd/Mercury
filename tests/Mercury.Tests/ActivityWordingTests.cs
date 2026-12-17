using Mercury.Core.Chat;

namespace Mercury.Tests;

public class ActivityWordingTests
{
    private static TurnActivity Of(ActivityKind kind, string text = "x") => new(kind, text);

    [Theory]
    [InlineData(0, "Waiting for Claude Opus 5.5", false)]
    [InlineData(9, "Waiting for Claude Opus 5.5", false)]
    [InlineData(10, "Waiting for Claude Opus 5.5 · first token", false)]
    [InlineData(45, "Waiting for Claude Opus 5.5 · taking longer than usual", true)]
    public void Given_a_wait_for_the_first_token_When_it_lengthens_Then_the_words_follow_the_reference_thresholds(int seconds, string label, bool prolonged)
    {
        // Given
        var waiting = Of(ActivityKind.Waiting);

        // When
        var words = ActivityWording.Label(waiting, TimeSpan.FromSeconds(seconds), "claude-opus-5-5");

        // Then
        Assert.Equal((label, prolonged), words);
    }

    [Theory]
    [InlineData(0, "Reviewing tool output")]
    [InlineData(24, "Reviewing tool output")]
    [InlineData(25, "Continuing with Claude Opus 5.5")]
    [InlineData(45, "Waiting for Claude Opus 5.5 · taking longer than usual")]
    public void Given_the_model_reviewing_a_tools_output_When_it_lengthens_Then_it_moves_to_continuing_then_slow(int seconds, string label)
    {
        // Given
        var reviewing = Of(ActivityKind.Reviewing);

        // When
        var (words, _) = ActivityWording.Label(reviewing, TimeSpan.FromSeconds(seconds), "claude-opus-5-5");

        // Then
        Assert.Equal(label, words);
    }

    [Theory]
    [InlineData(5, "Thinking")]
    [InlineData(25, "Still thinking")]
    public void Given_the_model_thinking_When_it_lengthens_Then_it_says_still_thinking(int seconds, string label)
    {
        // Given
        var thinking = Of(ActivityKind.Thinking, "Deliberating");

        // When
        var (words, _) = ActivityWording.Label(thinking, TimeSpan.FromSeconds(seconds), "m");

        // Then
        Assert.Equal(label, words);
    }

    [Fact]
    public void Given_no_model_name_When_waiting_Then_the_words_stay_generic()
    {
        // Given
        var waiting = Of(ActivityKind.Waiting);

        // When
        var (early, _) = ActivityWording.Label(waiting, TimeSpan.FromSeconds(12), null);
        var (late, prolonged) = ActivityWording.Label(waiting, TimeSpan.FromSeconds(50), " ");

        // Then
        Assert.Equal(("Waiting for response", "Taking longer than usual", true), (early, late, prolonged));
    }

    [Fact]
    public void Given_a_tool_step_When_labelled_Then_its_own_text_is_kept_whatever_the_time()
    {
        // Given
        var running = Of(ActivityKind.RunningTool, "Running command");

        // When
        var words = ActivityWording.Label(running, TimeSpan.FromMinutes(5), "m");

        // Then
        Assert.Equal(("Running command", false), words);
    }

    [Theory]
    [InlineData("terminal", "Running command")]
    [InlineData("mcp__terminal", "Running command")]
    [InlineData("read_file", "Reading file")]
    [InlineData("web_search", "Searching web")]
    [InlineData("mcp__browser__browser_navigate", "Opening page")]
    [InlineData("skill_view", "Running skill view")]
    [InlineData(null, "Running tool")]
    public void Given_a_tool_name_When_naming_its_action_Then_the_reference_phrase_or_a_readable_fallback(string? tool, string phrase)
    {
        // Given / When
        var action = ActivityWording.ToolPending(tool);

        // Then
        Assert.Equal(phrase, action);
    }

    [Theory]
    [InlineData("claude-opus-5-5", "Claude Opus 5.5")]
    [InlineData("claude-sonnet-5-5", "Claude Sonnet 5.5")]
    [InlineData("qwen3.8-27b-abliterated", "Qwen3.8 27b Abliterated")]
    [InlineData("/models/mlx-community/Qwen3.5-4B-MLX-4bit", "Qwen3.5 4B MLX 4bit")]
    [InlineData("gpt-5", "Gpt 5")]
    public void Given_a_model_id_When_named_Then_it_reads_as_people_say_it(string id, string name)
    {
        // Given / When
        var said = ActivityWording.ModelName(id);

        // Then
        Assert.Equal(name, said);
    }
}
