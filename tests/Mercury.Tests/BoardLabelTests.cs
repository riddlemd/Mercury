using System.Text.Json.Nodes;
using Mercury.Core.Groups.Board;
using Xunit;

namespace Mercury.Tests;

public class BoardLabelTests
{
    private static JsonObject Task(JsonNode? labels) => new()
    {
        ["id"] = 7, ["identifier"] = "#7", ["title"] = "Fix the mixer", ["description"] = "", ["done"] = false, ["labels"] = labels,
    };

    [Fact]
    public void Given_a_task_with_labels_When_read_Then_the_card_carries_each_label_with_its_colour()
    {
        // Given
        var task = Task(new JsonArray(
            new JsonObject { ["id"] = 1, ["title"] = "online", ["hex_color"] = "1f8fff" },
            new JsonObject { ["id"] = 2, ["title"] = "bug", ["hex_color"] = "#E11D48" }));

        // When
        var card = BoardCard.From(task, 3);

        // Then
        Assert.Equal([new BoardLabel(1, "online", "#1f8fff"), new BoardLabel(2, "bug", "#e11d48")], card.Labels);
    }

    [Fact]
    public void Given_a_task_whose_labels_are_null_When_read_Then_the_card_has_no_labels()
    {
        // Given
        var task = Task(null);

        // When
        var card = BoardCard.From(task, 3);

        // Then
        Assert.Empty(card.Labels);
    }

    [Theory]
    [InlineData("")]
    [InlineData("zzzzzz")]
    [InlineData("12345")]
    [InlineData(null)]
    public void Given_a_label_with_no_usable_colour_When_read_Then_its_colour_is_empty(string? hex)
    {
        // Given
        var task = Task(new JsonArray(new JsonObject { ["id"] = 3, ["title"] = "later", ["hex_color"] = hex }));

        // When
        var label = BoardCard.From(task, 3).Labels.Single();

        // Then
        Assert.Null(label.Color);
    }

    [Fact]
    public void Given_a_label_with_a_blank_title_When_read_Then_it_is_left_out()
    {
        // Given
        var task = Task(new JsonArray(new JsonObject { ["id"] = 4, ["title"] = "  ", ["hex_color"] = "1f8fff" }));

        // When
        var card = BoardCard.From(task, 3);

        // Then
        Assert.Empty(card.Labels);
    }

    [Theory]
    [InlineData("#ffffff", "#000000")]
    [InlineData("#fde047", "#000000")]
    [InlineData("#1f8fff", "#000000")]
    [InlineData("#000000", "#ffffff")]
    [InlineData("#7c3aed", "#ffffff")]
    [InlineData("#e11d48", "#ffffff")]
    public void Given_a_label_colour_When_choosing_its_text_colour_Then_the_more_readable_of_black_and_white_wins(string background, string expected)
    {
        // Given
        var label = new BoardLabel(1, "x", background);

        // When
        var ink = label.Ink;

        // Then
        Assert.Equal(expected, ink);
    }

    [Fact]
    public void Given_a_label_with_no_colour_When_choosing_its_text_colour_Then_there_is_none()
    {
        // Given
        var label = new BoardLabel(1, "x", null);

        // When / Then
        Assert.Null(label.Ink);
    }
}
