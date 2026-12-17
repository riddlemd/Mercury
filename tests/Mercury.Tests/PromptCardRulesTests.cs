using System.Text.Json;
using Mercury.Core.Chat;

namespace Mercury.Tests;

public class PromptCardRulesTests
{
    private static PendingPrompt Approval(string? command, string? description) =>
        new() { Id = "p1", Kind = PromptKind.Approval, Command = command, Description = description };

    [Fact]
    public void Given_an_approval_with_a_command_When_shown_Then_the_box_holds_the_command()
    {
        // Given
        var prompt = Approval("  rm -rf build  ", "delete build output");

        // When / Then
        Assert.Equal(("Command", "rm -rf build", false), (prompt.Heading, prompt.Details, prompt.ShowsDescription));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    [InlineData("<write_file> (plugin approval rule)")]
    public void Given_no_command_or_a_synthetic_one_When_shown_Then_the_description_explains_it(string? command)
    {
        // Given
        var prompt = Approval(command, " writes config.yaml ");

        // When / Then
        Assert.Equal(("Command details", "writes config.yaml", true), (prompt.Heading, prompt.Details, prompt.ShowsDescription));
    }

    [Fact]
    public void Given_neither_command_nor_description_When_shown_Then_the_box_is_empty()
    {
        // Given / When / Then
        Assert.Equal("", Approval(null, null).Details);
    }

    [Theory]
    [InlineData("Blue (Recommended)", "Blue", true)]
    [InlineData("Blue", "Blue", false)]
    [InlineData("(Recommended) Blue", "(Recommended) Blue", false)]
    public void Given_an_option_When_split_Then_the_recommended_tag_comes_off(string choice, string text, bool recommended)
    {
        // Given / When / Then
        Assert.Equal((text, recommended), PendingPrompt.SplitRecommended(choice));
    }

    [Fact]
    public void Given_option_positions_When_lettered_Then_they_run_A_B_C()
    {
        // Given / When / Then
        Assert.Equal(["A", "B", "C"], Enumerable.Range(0, 3).Select(PendingPrompt.LetterFor));
    }

    private static readonly PromptQuestion Single = new("q1", "Colour?", ["Red", "Blue (Recommended)"], false);
    private static readonly PromptQuestion Multi = new("q2", "Toppings?", ["Ham", "Olives"], true);
    private static readonly PromptQuestion Open = new("q3", "Name?", [], false);

    [Fact]
    public void Given_nothing_staged_When_answered_Then_there_is_no_answer()
    {
        // Given / When / Then
        Assert.Null(new ClarifyStage().Answer(Single));
        Assert.Null(new ClarifyStage().Answer(Multi));
    }

    [Fact]
    public void Given_a_single_select_pick_When_answered_Then_it_is_the_bare_choice_and_a_new_pick_replaces_it()
    {
        // Given
        var stage = new ClarifyStage();

        // When
        stage.Pick(Single, "Red");
        stage.Pick(Single, "Blue (Recommended)");

        // Then
        Assert.Equal("Blue", stage.Answer(Single));
        Assert.Equal(["Blue (Recommended)"], stage.Choices);
    }

    [Fact]
    public void Given_a_single_select_When_text_is_typed_Then_the_text_replaces_the_pick_and_a_later_pick_wins_back()
    {
        // Given
        var stage = new ClarifyStage();
        stage.Pick(Single, "Red");

        // When
        stage.Type(Single, "  green ");
        var typed = stage.Answer(Single);
        stage.Pick(Single, "Red");

        // Then
        Assert.Equal(("green", "Red", "  green "), (typed, stage.Answer(Single), stage.Draft));
        Assert.False(stage.Other);
    }

    [Fact]
    public void Given_a_multi_select_with_a_recommended_option_When_answered_Then_the_tag_is_not_sent()
    {
        // Given
        var question = new PromptQuestion("q4", "Extras?", ["Metrics (Recommended)", "Tracing"], true);
        var stage = new ClarifyStage();

        // When
        stage.Pick(question, "Metrics (Recommended)");

        // Then
        Assert.Equal("""["Metrics"]""", stage.Answer(question));
    }

    [Fact]
    public void Given_a_single_select_When_only_spaces_are_typed_Then_the_pick_stays()
    {
        // Given
        var stage = new ClarifyStage();
        stage.Pick(Single, "Red");

        // When
        stage.Type(Single, "   ");

        // Then
        Assert.Equal("Red", stage.Answer(Single));
    }

    [Fact]
    public void Given_a_multi_select_When_picks_toggle_and_text_is_added_Then_the_answer_is_a_json_list()
    {
        // Given
        var stage = new ClarifyStage();

        // When
        stage.Pick(Multi, "Ham");
        stage.Pick(Multi, "Olives");
        stage.Pick(Multi, "Ham");
        stage.Type(Multi, " pineapple ");

        // Then
        Assert.Equal(["Olives", "pineapple"], JsonSerializer.Deserialize<string[]>(stage.Answer(Multi)!)!);
        Assert.True(stage.IsPicked("Olives"));
        Assert.False(stage.IsPicked("Ham"));
    }

    [Fact]
    public void Given_an_open_question_When_text_is_typed_Then_the_text_is_the_answer()
    {
        // Given
        var stage = new ClarifyStage();

        // When
        stage.Type(Open, " Ada ");

        // Then
        Assert.Equal("Ada", stage.Answer(Open));
    }
}
