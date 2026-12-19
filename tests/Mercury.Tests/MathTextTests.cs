using Mercury.Core.Chat;

namespace Mercury.Tests;

public class MathTextTests
{
    private static IReadOnlyList<MathSpan> Spans(string md) => MathText.Extract(md).Spans;

    [Fact]
    public void Given_inline_dollars_When_extracting_Then_the_formula_is_lifted_out()
    {
        // Given
        var md = "Energy is $E = mc^2$ here.";

        // When
        var found = MathText.Extract(md);

        // Then
        var span = Assert.Single(found.Spans);
        Assert.Equal("E = mc^2", span.Tex);
        Assert.False(span.Display);
        Assert.Equal("$E = mc^2$", span.Source);
        Assert.DoesNotContain("mc^2", found.Text);
    }

    [Fact]
    public void Given_prices_When_extracting_Then_no_math_is_found()
    {
        // Given
        var md = "It costs $5 and the other is $10, so $5-$10 overall; R$ 12.345 and R$ 98.765 too.";

        // When
        var spans = Spans(md);

        // Then
        Assert.Empty(spans);
    }

    [Fact]
    public void Given_a_price_and_a_formula_on_one_line_When_extracting_Then_only_the_formula_is_math()
    {
        // Given
        var md = "Pay $5 for $x^2$ today.";

        // When
        var spans = Spans(md);

        // Then
        Assert.Equal("x^2", Assert.Single(spans).Tex);
    }

    [Fact]
    public void Given_numeric_math_When_extracting_Then_it_is_not_taken_for_a_price()
    {
        // Given
        var md = @"Take $4\in A$ and $5x = 10$.";

        // When
        var spans = Spans(md);

        // Then
        Assert.Equal([@"4\in A", "5x = 10"], spans.Select(s => s.Tex));
    }

    [Fact]
    public void Given_a_shell_variable_pair_When_extracting_Then_it_is_prose()
    {
        // Given
        var md = "Set $HOME and $PATH first.";

        // When
        var spans = Spans(md);

        // Then
        Assert.Empty(spans);
    }

    [Fact]
    public void Given_an_escaped_dollar_When_extracting_Then_it_is_a_dollar_sign()
    {
        // Given
        var md = @"Just \$x\$ here, and $y + \$5$ there.";

        // When
        var spans = Spans(md);

        // Then
        Assert.Equal(@"y + \$5", Assert.Single(spans).Tex);
    }

    [Fact]
    public void Given_display_math_in_all_forms_When_extracting_Then_each_is_display()
    {
        // Given
        var md = "$$a^2+b^2$$\n\n\\[\nc = \\sqrt{a}\n\\]\n\n$$\n\\begin{aligned}x&=1\\\\y&=2\\end{aligned}\n$$\n\n```math\nz = 3\n```\n";

        // When
        var spans = Spans(md);

        // Then
        Assert.Equal(4, spans.Count);
        Assert.All(spans, s => Assert.True(s.Display));
        Assert.Equal("a^2+b^2", spans[0].Tex);
        Assert.Equal(@"c = \sqrt{a}", spans[1].Tex);
        Assert.Contains(@"\begin{aligned}", spans[2].Tex);
        Assert.Equal("z = 3", spans[3].Tex);
    }

    [Fact]
    public void Given_latex_parentheses_When_extracting_Then_the_formula_is_inline()
    {
        // Given
        var md = @"Where \(x_1 + x_2\) is the sum, and \\(y\\) too.";

        // When
        var spans = Spans(md);

        // Then
        Assert.Equal(["x_1 + x_2", "y"], spans.Select(s => s.Tex));
        Assert.All(spans, s => Assert.False(s.Display));
    }

    [Fact]
    public void Given_code_When_extracting_Then_dollars_in_it_are_left_alone()
    {
        // Given
        var md = "Run `echo $x$ and $y$` now.\n\n```bash\necho $a$ $$b$$\n```\n\n~~~\n\\[ c \\]\n~~~\n";

        // When
        var found = MathText.Extract(md);

        // Then
        Assert.Empty(found.Spans);
        Assert.Equal(md, found.Text);
    }

    [Fact]
    public void Given_a_math_fence_inside_a_longer_fence_When_extracting_Then_it_is_code()
    {
        // Given
        var md = "````\n```math\nz\n```\n````\n";

        // When
        var spans = Spans(md);

        // Then
        Assert.Empty(spans);
    }

    [Fact]
    public void Given_unfinished_math_When_extracting_Then_it_stays_text()
    {
        // Given
        var md = "So $$a^2 + b\n\nand \\[ x and $y";

        // When
        var found = MathText.Extract(md);

        // Then
        Assert.Empty(found.Spans);
        Assert.Equal(md, found.Text);
    }

    [Fact]
    public void Given_cjk_prose_between_dollars_When_extracting_Then_it_is_not_math()
    {
        // Given
        var md = "变量 $foo 是这样的 $bar 好";

        // When
        var spans = Spans(md);

        // Then
        Assert.Empty(spans);
    }

    [Fact]
    public void Given_math_When_rendering_markdown_Then_underscores_survive_and_the_page_gets_an_element()
    {
        // Given
        var md = "Sum $a_1 * b_2$ and\n\n$$\\frac{a_i}{b_i}$$\n\nmore **bold**.";

        // When
        var html = MarkdownRenderer.ToHtml(md);

        // Then
        Assert.Contains("<span class=\"math math-inline\" data-tex=\"a_1 * b_2\">$a_1 * b_2$</span>", html);
        Assert.Contains("class=\"math math-display\" data-tex=\"\\frac{a_i}{b_i}\"", html);
        Assert.Contains("<strong>bold</strong>", html);
        Assert.DoesNotContain("<em>", html);
    }

    [Fact]
    public void Given_a_tex_with_html_characters_When_rendering_Then_it_is_escaped()
    {
        // Given
        var md = "$a < b > \"c\" & d$";

        // When
        var html = MarkdownRenderer.ToHtml(md);

        // Then
        Assert.Contains("data-tex=\"a &lt; b &gt; &quot;c&quot; &amp; d\"", html);
        Assert.DoesNotContain("<b ", html);
    }

    [Fact]
    public void Given_text_that_looks_like_a_token_When_rendering_Then_it_is_left_alone()
    {
        // Given
        var md = "The word mercurymath0z and $x$.";

        // When
        var html = MarkdownRenderer.ToHtml(md);

        // Then
        Assert.Contains("The word mercurymath0z and ", html);
        Assert.Contains("data-tex=\"x\"", html);
    }

    [Fact]
    public void Given_latex_parentheses_across_lines_When_extracting_Then_it_is_not_inline_math()
    {
        // Given
        var md = "see \\(a\nb\\) there";

        // When
        var spans = Spans(md);

        // Then
        Assert.Empty(spans);
    }

    [Fact]
    public void Given_three_backslashes_before_a_bracket_When_extracting_Then_only_two_belong_to_the_delimiter()
    {
        // Given
        var md = "\\\\\\[x\\]";

        // When
        var found = MathText.Extract(md);

        // Then
        Assert.Equal("x", Assert.Single(found.Spans).Tex);
        Assert.StartsWith("\\\\" + found.Prefix, found.Text);
    }

    [Fact]
    public void Given_empty_display_math_When_extracting_Then_it_stays_text()
    {
        // Given
        var md = "a $$   $$ b and $ $ c";

        // When
        var found = MathText.Extract(md);

        // Then
        Assert.Empty(found.Spans);
        Assert.Equal(md, found.Text);
    }

    [Fact]
    public void Given_a_run_of_two_dollars_inside_an_inline_formula_When_extracting_Then_the_run_does_not_close_it()
    {
        // Given
        var md = "$x$$y$";

        // When
        var spans = Spans(md);

        // Then
        Assert.Equal("x$$y", Assert.Single(spans).Tex);
    }

    [Fact]
    public void Given_a_spaced_dollar_sign_after_a_space_When_extracting_Then_it_keeps_the_spaced_math_reading()
    {
        // Given
        var md = "cost: $ 5, then $ 6";

        // When
        var spans = Spans(md);

        // Then
        Assert.Equal("5, then", Assert.Single(spans).Tex);
    }

    [Fact]
    public void Given_numeric_math_followed_by_another_complete_formula_When_extracting_Then_the_first_dollar_is_a_price()
    {
        // Given
        var md = "$5^2$y$ end";

        // When
        var spans = Spans(md);

        // Then
        Assert.Equal("y", Assert.Single(spans).Tex);
    }

    [Theory]
    [InlineData("Range $5+$ here")]
    [InlineData("Link $1 https://x.io$ here")]
    [InlineData("Digits $5x$3 more")]
    [InlineData("Words $5 apples$y more")]
    [InlineData("变量$foo是这样$bar好")]
    [InlineData("Digits $5x$² more")]
    public void Given_text_that_only_looks_like_numeric_math_When_extracting_Then_it_is_prose(string md)
    {
        // Given
        // (the text)

        // When
        var spans = Spans(md);

        // Then
        Assert.Empty(spans);
    }

    [Theory]
    [InlineData("```\n$x$ and $$y$$\n")]
    [InlineData("~~~\n$x$\n```\n$y$\n~~~\n")]
    [InlineData("````\n$x$\n```\n$y$\n````\n")]
    [InlineData("`a``b $x$ c` d")]
    public void Given_code_that_is_unclosed_or_closes_late_When_extracting_Then_it_keeps_its_dollars(string md)
    {
        // Given
        // (the markdown)

        // When
        var spans = Spans(md);

        // Then
        Assert.Empty(spans);
    }

    [Fact]
    public void Given_an_unclosed_backtick_before_a_paragraph_break_When_extracting_Then_the_next_paragraph_is_read()
    {
        // Given
        var md = "start `a\n\nthen $x$ end`";

        // When
        var spans = Spans(md);

        // Then
        Assert.Equal("x", Assert.Single(spans).Tex);
    }
}
