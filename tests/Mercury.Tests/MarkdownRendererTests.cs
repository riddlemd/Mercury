using Mercury.Core.Chat;

namespace Mercury.Tests;

public class MarkdownRendererTests
{
    [Fact]
    public void Given_bold_and_code_When_rendering_Then_they_become_html()
    {
        // Given
        var md = "The command printed **mercury-probe**.\n\n```bash\necho hi\n```";

        // When
        var html = MarkdownRenderer.ToHtml(md);

        // Then
        Assert.Contains("<strong>mercury-probe</strong>", html);
        Assert.Contains("data-lang=\"bash\"", html);
        Assert.Contains("echo hi", html);
    }

    [Fact]
    public void Given_raw_html_in_a_message_When_rendering_Then_it_is_escaped_not_executed()
    {
        // Given
        var md = "hi <script>alert(1)</script> <img src=x onerror=alert(1)>";

        // When
        var html = MarkdownRenderer.ToHtml(md);

        // Then
        Assert.DoesNotContain("<script>", html);
        Assert.DoesNotContain("<img", html);
        Assert.Contains("&lt;script&gt;", html);
    }

    [Fact]
    public void Given_a_javascript_link_When_rendering_Then_its_target_is_removed()
    {
        // Given
        var md = "[click](javascript:alert(1)) and [site](https://example.com)";

        // When
        var html = MarkdownRenderer.ToHtml(md);

        // Then
        Assert.DoesNotContain("javascript:", html);
        Assert.Contains("href=\"https://example.com\"", html);
        Assert.Contains("ext-link", html);
    }

    [Fact]
    public void Given_a_remote_image_When_rendering_Then_it_does_not_load()
    {
        // Given
        var md = "![tracker](https://example.com/pixel.png)";

        // When
        var html = MarkdownRenderer.ToHtml(md);

        // Then
        Assert.DoesNotContain("example.com/pixel.png", html);
    }
}
