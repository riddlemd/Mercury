using Mercury.Core.Chat;

namespace Mercury.Tests;

public class AnsiTests
{
    private static string Show(IEnumerable<AnsiSegment> segments) =>
        string.Join("|", segments.Select(s => $"{s.Text}:{(s.Bold ? "b" : "")}{s.Color}"));

    [Fact]
    public void Given_colour_and_bold_codes_When_parsed_Then_each_run_keeps_its_style_and_resets_clear_it()
    {
        // Given
        var text = "\x1b[32mok\x1b[0m plain \x1b[1;31mFAIL\x1b[22m red\x1b[39m done";

        // When
        var segments = Ansi.Parse(text);

        // Then
        Assert.Equal("ok:green| plain :|FAIL:bred| red:red| done:", Show(segments));
    }

    [Fact]
    public void Given_bright_colours_and_extended_colour_codes_When_parsed_Then_bright_maps_and_extended_arguments_are_skipped()
    {
        // Given / When
        var segments = Ansi.Parse("\x1b[94ma\x1b[38;5;31;1mb\x1b[38;2;1;2;31;33mc");

        // Then
        Assert.Equal("a:bright-blue|b:bbright-blue|c:byellow", Show(segments));
    }

    [Fact]
    public void Given_cursor_moves_and_title_escapes_When_parsed_Then_they_vanish_and_neighbours_merge()
    {
        // Given / When
        var segments = Ansi.Parse("a\x1b[2Kb\x1b]0;title\u0007c\x1b(Bd\x1b[1K\x1b[31Ae\x1b[mx");

        // Then
        Assert.Equal("abcdex:", Show(segments));
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("no codes", "no codes:")]
    public void Given_text_without_codes_When_parsed_Then_it_is_one_plain_run_or_none(string text, string shown)
    {
        // Given / When / Then
        Assert.Equal(shown, Show(Ansi.Parse(text)));
        Assert.False(Ansi.HasCodes(text));
    }

    [Fact]
    public void Given_a_terminal_result_When_its_output_is_read_Then_output_and_lines_join_and_other_fields_drop()
    {
        // Given
        const string result = """{"output":"\u001b[32mbuilt\u001b[0m","exit_code":0,"lines":["tail 1","tail 2",3]}""";

        // When / Then
        Assert.Equal("\x1b[32mbuilt\x1b[0m\ntail 1\ntail 2", Ansi.TerminalOutput("terminal", result));
        Assert.Equal("err", Ansi.TerminalOutput("execute_code", """{"output":"","stdout":"","stderr":"err"}"""));
    }

    [Theory]
    [InlineData("read_file", """{"output":"x"}""")]
    [InlineData("terminal", """{"exit_code":1}""")]
    [InlineData("terminal", "")]
    [InlineData("terminal", "plain words, no codes")]
    [InlineData("terminal", "[1,2]")]
    public void Given_another_tool_or_no_output_When_read_Then_the_card_keeps_its_usual_view(string tool, string result)
    {
        // Given / When / Then
        Assert.Null(Ansi.TerminalOutput(tool, result));
    }

    [Fact]
    public void Given_a_raw_terminal_result_with_codes_When_read_Then_it_is_shown_as_printed()
    {
        // Given / When / Then
        Assert.Equal("\x1b[31mboom", Ansi.TerminalOutput("terminal", "\x1b[31mboom"));
    }
}

public class CodeBlockMarkupTests
{
    [Fact]
    public void Given_a_fenced_block_When_rendered_Then_it_sits_in_a_wrapper_with_its_copy_button()
    {
        // Given / When
        var html = MarkdownRenderer.ToHtml("```cs\nvar x = 1;\n```");

        // Then
        Assert.True(html.StartsWith("<div class=\"code-block\">" + MarkdownRenderer.CopyButton + "\n<pre", StringComparison.Ordinal), html);
        Assert.Contains("var x = 1;", html);
        Assert.EndsWith("</div>\n", html);
    }

    [Theory]
    [InlineData("```mermaid\nflowchart LR\n  A --> B\n```", true)]
    [InlineData("``` Mermaid \nflowchart LR\n```", true)]
    [InlineData("```mermaidish\nx\n```", false)]
    [InlineData("    indented code", false)]
    public void Given_a_code_block_When_rendered_Then_only_a_mermaid_fence_asks_for_a_diagram(string markdown, bool diagram)
    {
        // Given / When
        var html = MarkdownRenderer.ToHtml(markdown);

        // Then
        Assert.Contains(MarkdownRenderer.CopyButton, html);
        Assert.Equal(diagram, html.Contains("<div class=\"code-block\" data-diagram>"));
    }

    [Fact]
    public void Given_prose_around_a_block_When_rendered_Then_the_prose_is_untouched_and_raw_html_stays_text()
    {
        // Given / When
        var html = MarkdownRenderer.ToHtml("before\n\n```\n<script>x</script>\n```\n\nafter");

        // Then
        Assert.Contains("<p>before</p>", html);
        Assert.Contains("<p>after</p>", html);
        Assert.Contains("&lt;script&gt;", html);
        Assert.DoesNotContain("<script>", html);
    }
}
