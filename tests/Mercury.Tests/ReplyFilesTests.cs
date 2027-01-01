using Mercury.Core.Chat;

namespace Mercury.Tests;

public class ReplyFilesTests
{
    [Fact]
    public void Given_a_media_line_with_spaces_in_its_path_When_rendering_Then_it_becomes_a_card_for_the_whole_path()
    {
        // Given
        var md = "Here it is:\n\nMEDIA:/w/mock ups/Scroll_Indicators.html";

        // When
        var html = MarkdownRenderer.ToHtml(md);

        // Then
        Assert.Contains("class=\"file-card\" data-path=\"/w/mock ups/Scroll_Indicators.html\" data-kind=\"file\"", html);
        Assert.Contains("<span class=\"file-card-name\">Scroll_Indicators.html</span>", html);
        Assert.DoesNotContain("MEDIA:", html);
    }

    [Fact]
    public void Given_a_media_line_naming_an_image_When_rendering_Then_the_card_asks_for_a_thumbnail()
    {
        // Given
        var md = "MEDIA:`/w/shot.PNG`";

        // When
        var html = MarkdownRenderer.ToHtml(md);

        // Then
        Assert.Contains("data-path=\"/w/shot.PNG\" data-kind=\"image\"", html);
    }

    [Fact]
    public void Given_a_media_line_inside_a_code_fence_When_rendering_Then_it_stays_text()
    {
        // Given
        var md = "```\nMEDIA:/w/a.txt\n```\nMEDIA:/w/b.txt";

        // When
        var html = MarkdownRenderer.ToHtml(md);

        // Then
        Assert.Contains("MEDIA:/w/a.txt", html);
        Assert.Contains("data-path=\"/w/b.txt\"", html);
        Assert.DoesNotContain("data-path=\"/w/a.txt\"", html);
    }

    [Fact]
    public void Given_a_markdown_link_to_an_escaped_file_path_When_rendering_Then_it_is_a_file_link_to_the_real_path()
    {
        // Given
        var md = "[the mockup](/Users/me/mock%20ups/a.html) and [notes](file:///Users/me/n.md)";

        // When
        var html = MarkdownRenderer.ToHtml(md);

        // Then
        Assert.Contains("class=\"file-ref\" data-path=\"/Users/me/mock ups/a.html\"", html);
        Assert.Contains(">the mockup</a>", html);
        Assert.Contains("data-path=\"/Users/me/n.md\"", html);
        Assert.DoesNotContain("ext-link", html);
    }

    [Fact]
    public void Given_a_web_link_When_rendering_Then_it_stays_an_external_link()
    {
        // Given
        var md = "[site](https://example.com/Users/x)";

        // When
        var html = MarkdownRenderer.ToHtml(md);

        // Then
        Assert.Contains("href=\"https://example.com/Users/x\" class=\"ext-link\"", html);
        Assert.DoesNotContain("file-ref", html);
    }

    [Fact]
    public void Given_full_paths_written_in_a_sentence_When_rendering_Then_each_is_a_file_link_without_the_full_stop()
    {
        // Given
        var md = "Saved to ~/scratch/my_file_v2.html and /Users/me/out.png.";

        // When
        var html = MarkdownRenderer.ToHtml(md);

        // Then
        Assert.Contains("<a href=\"\" class=\"file-ref\" data-path=\"~/scratch/my_file_v2.html\" title=\"~/scratch/my_file_v2.html\">~/scratch/my_file_v2.html</a>", html);
        Assert.Contains("data-path=\"/Users/me/out.png\"", html);
        Assert.Contains("out.png</a>.", html);
        Assert.StartsWith("<p>Saved to <a", html);
    }

    [Fact]
    public void Given_a_web_link_whose_text_is_a_path_When_rendering_Then_the_text_is_not_linked_again()
    {
        // Given
        var md = "[/Users/me/a.txt](https://example.com/a)";

        // When
        var html = MarkdownRenderer.ToHtml(md);

        // Then
        Assert.Contains("class=\"ext-link\">/Users/me/a.txt</a>", html);
        Assert.DoesNotContain("file-ref", html);
    }

    [Fact]
    public void Given_a_path_in_inline_code_or_a_relative_one_When_rendering_Then_it_stays_text()
    {
        // Given
        var md = "Run `cat /Users/me/a.txt` in src/app/x.cs, see https://h.example/Users/q";

        // When
        var html = MarkdownRenderer.ToHtml(md);

        // Then
        Assert.DoesNotContain("file-ref", html);
    }

    [Fact]
    public void Given_a_chat_on_another_machine_When_asking_whether_its_file_opens_Then_nothing_here_refuses_it()
    {
        // Given: this machine's disk says nothing about another machine's file (it is fetched from there when opened)
        var exists = (string _) => false;

        // When
        var problem = ReplyFiles.Problem("/w/a.txt", "desk", "/home/me", exists);

        // Then
        Assert.Null(problem);
    }

    [Fact]
    public void Given_a_local_chat_When_asking_about_a_home_path_Then_it_checks_the_expanded_path()
    {
        // Given
        var asked = new List<string>();
        bool Exists(string p) { asked.Add(p); return p == "/home/me/a.txt"; }

        // When
        var present = ReplyFiles.Problem("~/a.txt", null, "/home/me", Exists);
        var gone = ReplyFiles.Problem("/home/me/b.txt", null, "/home/me", Exists);
        var relative = ReplyFiles.Problem("a.txt", null, "/home/me", Exists);

        // Then
        Assert.Null(present);
        Assert.Equal("Not on this Mac any more", gone);
        Assert.Equal("Not a full path", relative);
        Assert.Equal(["/home/me/a.txt", "/home/me/b.txt"], asked);
    }
}
