using Mercury.Core.ChatItems;

namespace Mercury.Tests;

public class ChatItemArtifactsTests
{
    private static readonly DateTimeOffset s_now = new(2026, 12, 19, 15, 0, 0, TimeSpan.Zero);

    private static string Page(string title, int pad = 0) =>
        $"<!doctype html><html><head><title>{title}</title></head><body>{new string('x', pad)}<p>hello hello hello hello hello hello hello hello hello hello hello hello hello hello hello</p></body></html>";

    private static string Fence(string language, string body) => $"```{language}\n{body}\n```";

    [Fact]
    public void Given_a_full_html_document_When_detecting_Then_it_is_a_page_titled_by_its_title_tag()
    {
        // Given
        var code = Page("Sales dashboard");

        // When
        var found = ChatItemArtifacts.Detect("html", code);

        // Then
        Assert.Equal(new ArtifactDetection(ChatArtifactKind.Html, "html", "Sales dashboard"), found);
    }

    [Fact]
    public void Given_an_html_document_without_a_title_When_detecting_Then_the_h1_names_it_else_HTML()
    {
        // Given
        var withH1 = "<html><body><h1>Big <b>News</b></h1>" + new string('x', 200) + "</body></html>";
        var bare = "<html><body>" + new string('x', 200) + "</body></html>";

        // When
        var named = ChatItemArtifacts.Detect("html", withH1);
        var unnamed = ChatItemArtifacts.Detect("html", bare);

        // Then
        Assert.Equal("Big News", named?.Title);
        Assert.Equal("HTML", unnamed?.Title);
    }

    [Fact]
    public void Given_a_short_html_document_When_detecting_Then_it_is_not_an_artifact()
    {
        // Given
        var code = "<html><body>hi</body></html>";

        // When
        var found = ChatItemArtifacts.Detect("html", code);

        // Then
        Assert.Null(found);
    }

    [Fact]
    public void Given_an_html_fragment_When_it_is_long_enough_Then_it_is_a_page_only_from_1200_chars()
    {
        // Given
        var shortFragment = "<div>" + new string('a', 1000) + "</div>";
        var longFragment = "<div>" + new string('a', 1200) + "</div>";

        // When
        var shortFound = ChatItemArtifacts.Detect("html", shortFragment);
        var longFound = ChatItemArtifacts.Detect("html", longFragment);

        // Then
        Assert.Null(shortFound);
        Assert.Equal(ChatArtifactKind.Html, longFound?.Kind);
    }

    [Fact]
    public void Given_an_svg_When_it_is_large_Then_it_is_a_graphic_else_it_stays_inline()
    {
        // Given
        var small = "<svg><title>Logo</title><rect/></svg>";
        var large = "<svg><title>Big chart</title>" + new string(' ', 2000) + "<rect/></svg>";

        // When
        var smallFound = ChatItemArtifacts.Detect("svg", small);
        var largeFound = ChatItemArtifacts.Detect("svg", large);

        // Then
        Assert.Null(smallFound);
        Assert.Equal(new ArtifactDetection(ChatArtifactKind.Svg, "svg", "Big chart"), largeFound);
    }

    [Fact]
    public void Given_long_code_When_detecting_Then_it_is_named_by_its_file_comment_or_first_declaration()
    {
        // Given
        var lines = string.Join('\n', Enumerable.Range(0, 60).Select(i => $"    int v{i} = {i};"));
        var withFile = "// server.ts\n" + lines;
        var withDecl = "class Widget {\n" + lines + "\n}";

        // When
        var byFile = ChatItemArtifacts.Detect("ts", withFile);
        var byDecl = ChatItemArtifacts.Detect("csharp", withDecl);
        var byLanguage = ChatItemArtifacts.Detect("csharp", lines);

        // Then
        Assert.Equal("server.ts", byFile?.Title);
        Assert.Equal("Widget", byDecl?.Title);
        Assert.Equal("csharp", byLanguage?.Title);
    }

    [Fact]
    public void Given_code_just_under_both_thresholds_When_detecting_Then_it_stays_inline()
    {
        // Given
        var lines = string.Join('\n', Enumerable.Range(0, 47).Select(i => $"x{i};"));

        // When
        var found = ChatItemArtifacts.Detect("js", lines);

        // Then
        Assert.Null(found);
    }

    [Fact]
    public void Given_code_over_the_character_threshold_in_few_lines_When_detecting_Then_it_is_an_artifact()
    {
        // Given
        var code = "const a = '" + new string('z', 3000) + "';";

        // When
        var found = ChatItemArtifacts.Detect("js", code);

        // Then
        Assert.Equal(ChatArtifactKind.Code, found?.Kind);
    }

    [Theory]
    [InlineData("")]
    [InlineData("text")]
    [InlineData("mermaid")]
    [InlineData("diff")]
    [InlineData("log")]
    public void Given_a_language_with_its_own_renderer_When_the_block_is_long_Then_it_is_never_an_artifact(string language)
    {
        // Given
        var code = string.Join('\n', Enumerable.Range(0, 80).Select(i => $"const line{i} = {i};"));

        // When
        var found = ChatItemArtifacts.Detect(language, code);

        // Then
        Assert.Null(found);
    }

    [Fact]
    public void Given_a_long_block_of_wrapped_prose_in_an_odd_fence_When_detecting_Then_it_is_not_code()
    {
        // Given
        var prose = string.Join('\n', Enumerable.Range(0, 60).Select(i => $"This is sentence number {i} of a long essay about nothing"));

        // When
        var found = ChatItemArtifacts.Detect("essay", prose);

        // Then
        Assert.Null(found);
    }

    [Fact]
    public void Given_an_indented_config_listing_When_checking_Then_it_is_structured_text_not_prose()
    {
        // Given
        var config = "Host example\n    HostName 10.0.0.1\n    User me";
        var prose = "the quick brown fox\njumps over the lazy dog today";

        // When
        var configIs = ChatItemArtifacts.IsLikelyStructuredText(config);
        var proseIs = ChatItemArtifacts.IsLikelyStructuredText(prose);

        // Then
        Assert.True(configIs);
        Assert.False(proseIs);
    }

    [Fact]
    public void Given_key_value_lines_without_sentences_When_checking_Then_they_are_structured()
    {
        // Given
        var env = "HOST=localhost\nPORT=22\nUSER=me";

        // When
        var result = ChatItemArtifacts.IsLikelyStructuredText(env);

        // Then
        Assert.True(result);
    }

    [Fact]
    public void Given_a_bullet_list_with_emphasis_When_checking_Then_it_is_prose()
    {
        // Given
        var list = "- **First** thing to do\n- second thing to do";

        // When
        var result = ChatItemArtifacts.IsLikelyProseCodeBlock("txt", list);

        // Then
        Assert.True(result);
    }

    [Fact]
    public void Given_a_title_with_symbols_When_making_a_slug_Then_it_is_lowercase_dashed_and_capped()
    {
        // Given
        var detection = new ArtifactDetection(ChatArtifactKind.Html, "html", "  Sales -- Dashboard (Q4)!  " + new string('z', 80));

        // When
        var slug = ChatItemArtifacts.Slug(detection);

        // Then
        Assert.StartsWith("html:html:sales-dashboard-q4-zzz", slug);
        Assert.Equal("html:html:".Length + 48, slug.Length);
        Assert.Equal("code:py:untitled", ChatItemArtifacts.Slug(new(ChatArtifactKind.Code, "py", "!!!")));
    }

    [Fact]
    public void Given_a_text_with_two_fences_and_an_unclosed_one_When_finding_fences_Then_each_comes_with_its_language()
    {
        // Given
        var text = "intro\n```python title\nprint(1)\n```\nmiddle\n~~~js\nlet a\n~~~\n```html\n<p>open";

        // When
        var fences = ChatItemArtifacts.Fences(text);

        // Then
        Assert.Equal([("python title", "print(1)"), ("js", "let a"), ("html", "<p>open")], fences);
    }

    [Fact]
    public void Given_a_longer_fence_When_a_shorter_marker_appears_inside_Then_it_does_not_close_it()
    {
        // Given
        var text = "````md\n```\ninner\n```\n````";

        // When
        var fences = ChatItemArtifacts.Fences(text);

        // Then
        Assert.Equal("```\ninner\n```", Assert.Single(fences).Body);
    }

    [Fact]
    public void Given_the_same_page_twice_When_collecting_Then_it_is_one_artifact_with_one_version()
    {
        // Given
        var text = Fence("html", Page("Report"));

        // When
        var found = ChatItemArtifacts.Collect([(text, s_now), (text, s_now.AddMinutes(1))]);

        // Then
        var artifact = Assert.Single(found);
        Assert.Single(artifact.Versions);
    }

    [Fact]
    public void Given_a_page_rewritten_When_collecting_Then_the_new_content_is_a_second_version_of_the_same_artifact()
    {
        // Given
        var first = Fence("html", Page("Report", 0));
        var second = Fence("html", Page("Report", 5));

        // When
        var found = ChatItemArtifacts.Collect([(first, s_now), (second, s_now.AddMinutes(3))]);

        // Then
        var artifact = Assert.Single(found);
        Assert.Equal(2, artifact.Versions.Count);
        Assert.Equal(s_now.AddMinutes(3), artifact.Time);
        Assert.Contains("xxxxx", artifact.Versions[1]);
    }

    [Fact]
    public void Given_more_than_twenty_versions_When_collecting_Then_the_oldest_are_dropped()
    {
        // Given
        var texts = Enumerable.Range(0, 25).Select(i => (Fence("html", Page("Report", i)), s_now.AddMinutes(i))).ToArray();

        // When
        var artifact = Assert.Single(ChatItemArtifacts.Collect(texts));

        // Then
        Assert.Equal(20, artifact.Versions.Count);
        Assert.Contains(new string('x', 24), artifact.Versions[^1]);
    }

    [Fact]
    public void Given_more_than_24_artifacts_When_collecting_Then_the_newest_24_are_kept_newest_first()
    {
        // Given
        var texts = Enumerable.Range(0, 30).Select(i => (Fence("html", Page($"Page {i}")), s_now.AddMinutes(i))).ToArray();

        // When
        var found = ChatItemArtifacts.Collect(texts);

        // Then
        Assert.Equal(24, found.Count);
        Assert.Equal("Page 29", found[0].Title);
        Assert.Equal("Page 6", found[^1].Title);
    }

    [Fact]
    public void Given_a_text_without_fences_When_collecting_Then_there_is_nothing()
    {
        // Given
        var texts = new[] { ("just words " + new string('a', 5000), s_now) };

        // When
        var found = ChatItemArtifacts.Collect(texts);

        // Then
        Assert.Empty(found);
    }

    [Theory]
    [InlineData("Python", "python")]
    [InlineData("c++ extra", "c++")]
    [InlineData("-bad", "")]
    [InlineData("averyveryverylonglanguagename", "")]
    public void Given_a_fence_info_string_When_sanitizing_Then_only_a_plain_language_tag_survives(string info, string tag)
    {
        // Given / When
        var result = ChatItemArtifacts.SanitizeLanguage(info);

        // Then
        Assert.Equal(tag, result);
    }
}
