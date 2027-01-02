using Mercury.Core.Attention;

namespace Mercury.Tests;

public class AttentionTextTests
{
    [Theory]
    [InlineData(AttentionKind.Approval, "Builder needs approval")]
    [InlineData(AttentionKind.Question, "Builder has a question")]
    [InlineData(AttentionKind.Finished, "Builder finished")]
    [InlineData(AttentionKind.Failed, "Builder hit an error")]
    [InlineData(AttentionKind.Waiting, "Builder is waiting for you")]
    [InlineData(AttentionKind.Result, "Builder has a scheduled result")]
    public void Given_an_agent_When_each_kind_is_titled_Then_the_title_names_the_agent_in_plain_words(AttentionKind kind, string title)
    {
        // When / Then
        Assert.Equal(title, AttentionText.Title(kind, "Builder"));
    }

    [Fact]
    public void Given_an_agent_label_with_line_breaks_and_padding_When_titled_Then_it_is_one_trimmed_line()
    {
        // When
        var title = AttentionText.Title(AttentionKind.Finished, "  Build\n  bot ");

        // Then
        Assert.Equal("Build bot finished", title);
    }

    [Fact]
    public void Given_no_agent_label_When_titled_Then_a_neutral_name_stands_in()
    {
        // When / Then
        Assert.Equal("Your agent finished", AttentionText.Title(AttentionKind.Finished, "  "));
    }

    [Fact]
    public void Given_a_very_long_agent_label_When_titled_Then_the_label_is_capped()
    {
        // When
        var title = AttentionText.Title(AttentionKind.Finished, new string('a', 200));

        // Then
        Assert.Equal(new string('a', AttentionText.MaxAgent - 1) + "… finished", title);
    }

    [Fact]
    public void Given_a_multi_line_command_When_an_approval_body_is_made_Then_it_is_one_line()
    {
        // When
        var body = AttentionText.Body(AttentionKind.Approval, "  cd build &&\n   rm -rf out\t ");

        // Then
        Assert.Equal("cd build && rm -rf out", body);
    }

    [Fact]
    public void Given_a_reply_with_a_heading_When_a_finished_body_is_made_Then_it_is_the_first_line_without_markdown_markers()
    {
        // When
        var body = AttentionText.Body(AttentionKind.Finished, "\n\n## Summary of the fix  \nThe tests pass now.");

        // Then
        Assert.Equal("Summary of the fix", body);
    }

    [Theory]
    [InlineData("> quoted line", "quoted line")]
    [InlineData("- first point\n- second", "first point")]
    [InlineData("* star point", "star point")]
    [InlineData("1. numbered", "1. numbered")]
    public void Given_a_reply_starting_with_a_marker_When_a_finished_body_is_made_Then_the_marker_goes(string reply, string expected)
    {
        // When / Then
        Assert.Equal(expected, AttentionText.Body(AttentionKind.Finished, reply));
    }

    [Fact]
    public void Given_an_error_with_a_traceback_When_a_failed_body_is_made_Then_only_its_first_line_shows()
    {
        // When
        var body = AttentionText.Body(AttentionKind.Failed, "  \nProvider refused the request (429)\nTraceback: ...");

        // Then
        Assert.Equal("Provider refused the request (429)", body);
    }

    [Theory]
    [InlineData(AttentionKind.Approval, "Waiting for your approval.")]
    [InlineData(AttentionKind.Question, "Waiting for your answer.")]
    [InlineData(AttentionKind.Finished, "Message complete.")]
    [InlineData(AttentionKind.Failed, "The turn failed.")]
    [InlineData(AttentionKind.Waiting, "Waiting for your answer.")]
    public void Given_no_text_When_a_body_is_made_Then_a_plain_fallback_shows(AttentionKind kind, string fallback)
    {
        // When / Then
        Assert.Equal(fallback, AttentionText.Body(kind, " \n "));
        Assert.Equal(fallback, AttentionText.Body(kind, null));
    }

    [Fact]
    public void Given_a_long_question_When_a_body_is_made_Then_it_is_capped_with_an_ellipsis()
    {
        // Given
        var question = string.Join(' ', Enumerable.Repeat("word", 60));

        // When
        var body = AttentionText.Body(AttentionKind.Question, question);

        // Then
        Assert.Equal(AttentionText.MaxBody, body.Length);
        Assert.EndsWith("…", body);
        Assert.StartsWith("word word", body);
    }

    [Fact]
    public void Given_a_body_exactly_at_the_cap_When_made_Then_it_is_kept_whole()
    {
        // Given
        var text = new string('x', AttentionText.MaxBody);

        // When / Then
        Assert.Equal(text, AttentionText.Body(AttentionKind.Question, text));
    }

    [Fact]
    public void Given_an_emoji_across_the_cap_When_capped_Then_no_half_character_is_left()
    {
        // Given
        var text = new string('x', AttentionText.MaxBody - 2) + "😀😀😀";

        // When
        var body = AttentionText.Body(AttentionKind.Question, text);

        // Then
        Assert.False(char.IsHighSurrogate(body[^2]));
        Assert.EndsWith("…", body);
    }
}
