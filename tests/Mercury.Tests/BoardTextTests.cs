using Mercury.Core.Groups.Board;

namespace Mercury.Tests;

public class BoardTextTests
{
    [Theory]
    [InlineData("<p>One</p><p>Two</p>", "One\n\nTwo")]
    [InlineData("<p>Two<br>three<br/>four</p>", "Two\nthree\nfour")]
    [InlineData("<p>5 &lt; 6 &amp; &quot;ok&quot;</p>", "5 < 6 & \"ok\"")]
    [InlineData("<ul><li>a</li><li>b</li></ul>", "- a\n- b")]
    [InlineData("  <p>  spaced  </p>  ", "spaced")]
    [InlineData("plain text", "plain text")]
    [InlineData("", "")]
    [InlineData("<p>a</p><p></p><p></p><p>b</p>", "a\n\nb")]
    [InlineData("<p>Two <br>three</p>", "Two\nthree")]
    [InlineData("<h2>Title</h2><p>Body <a href=\"https://x.example\">link</a></p>", "Title\n\nBody link")]
    public void Given_the_boards_html_When_made_plain_Then_paragraphs_breaks_lists_and_entities_read_as_text(string html, string plain)
    {
        // When / Then
        Assert.Equal(plain, BoardText.ToPlain(html));
    }

    [Theory]
    [InlineData("One", "<p>One</p>")]
    [InlineData("One\n\nTwo", "<p>One</p><p>Two</p>")]
    [InlineData("a\nb", "<p>a<br>b</p>")]
    [InlineData("  a < b & \"c\"  ", "<p>a &lt; b &amp; \"c\"</p>")]
    [InlineData("a > b", "<p>a &gt; b</p>")]
    [InlineData("a \n b", "<p>a<br>b</p>")]
    [InlineData("a\r\nb\r\n\r\nc", "<p>a<br>b</p><p>c</p>")]
    [InlineData("a\n\n\n\nb", "<p>a</p><p>b</p>")]
    [InlineData("", "")]
    [InlineData("  \n ", "")]
    public void Given_typed_text_When_made_html_Then_it_is_escaped_into_paragraphs_with_breaks(string text, string html)
    {
        // When / Then
        Assert.Equal(html, BoardText.ToHtml(text));
    }

    [Fact]
    public void Given_text_made_html_and_back_When_compared_Then_it_reads_the_same()
    {
        // Given
        const string text = "First line\nsecond line\n\nNew paragraph <with> & marks";

        // When / Then
        Assert.Equal(text, BoardText.ToPlain(BoardText.ToHtml(text)));
    }

    [Theory]
    [InlineData("<p>Same</p>", "Same", true)]
    [InlineData("<p>Same</p>", "  Same \n", true)]
    [InlineData("<p>Same</p><p>More</p>", "Same\n\nMore", true)]
    [InlineData("<p>Same</p>", "Changed", false)]
    [InlineData("", "", true)]
    [InlineData("", "new", false)]
    public void Given_the_original_html_and_edited_text_When_compared_Then_only_a_real_change_counts(string html, string text, bool unchanged)
    {
        // When / Then
        Assert.Equal(unchanged, BoardText.Unchanged(html, text));
    }
}
