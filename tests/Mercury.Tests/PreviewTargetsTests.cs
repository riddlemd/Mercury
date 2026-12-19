using Mercury.Core.Preview;

namespace Mercury.Tests;

public class PreviewTargetsTests
{
    private const string Home = "/home/me";

    private static PreviewResolution Resolve(string raw, string? cwd = "/work/app", Func<string, bool>? exists = null, Func<string, bool>? dir = null) =>
        PreviewTargets.Resolve(raw, cwd, Home, exists ?? (_ => false), dir ?? (_ => false));

    [Theory]
    [InlineData("/a/page.html", PreviewKind.Html)]
    [InlineData("/a/page.HTM", PreviewKind.Html)]
    [InlineData("/a/page.xhtml", PreviewKind.Html)]
    [InlineData("/a/shot.png", PreviewKind.Image)]
    [InlineData("/a/logo.svg", PreviewKind.Image)]
    [InlineData("/a/paper.pdf", PreviewKind.Pdf)]
    public void Given_a_file_the_pane_shows_When_classified_Then_it_opens_as_that_kind(string path, PreviewKind kind)
    {
        // Given / When
        var result = PreviewTargets.Classify(path);

        // Then
        Assert.Equal(kind, result);
        Assert.True(PreviewTargets.OpensInPane(path));
    }

    [Theory]
    [InlineData("/a/notes.md")]
    [InlineData("/a/Program.cs")]
    [InlineData("/a/archive.zip")]
    [InlineData("/a/noextension")]
    public void Given_a_file_the_pane_does_not_show_When_classified_Then_a_click_opens_it_in_its_app(string path)
    {
        // Given / When
        var result = PreviewTargets.Classify(path);

        // Then
        Assert.Null(result);
        Assert.False(PreviewTargets.OpensInPane(path));
    }

    [Theory]
    [InlineData("www.cnn.com", "https://www.cnn.com/")]
    [InlineData("example.org/docs/a", "https://example.org/docs/a")]
    [InlineData("localhost:3000", "http://localhost:3000/")]
    [InlineData("127.0.0.1:8080/x", "http://127.0.0.1:8080/x")]
    [InlineData("https://a.dev/p?q=1", "https://a.dev/p?q=1")]
    [InlineData(" `http://a.dev/` ", "http://a.dev/")]
    public void Given_an_address_the_agent_named_When_resolved_Then_a_bare_domain_gets_https_and_localhost_gets_http(string raw, string expected)
    {
        // Given / When
        var result = Resolve(raw);

        // Then
        Assert.Equal(PreviewKind.Url, result.Target!.Kind);
        Assert.Equal(expected, result.Target.Location);
    }

    [Fact]
    public void Given_a_web_address_When_resolved_Then_its_tab_is_named_by_host_and_path_and_keeps_the_text_asked_for()
    {
        // Given / When
        var target = Resolve("https://www.example.com:8443/docs/").Target!;

        // Then
        Assert.Equal("example.com:8443/docs", target.Label);
        Assert.Equal("https://www.example.com:8443/docs/", target.Source);
    }

    [Fact]
    public void Given_a_name_that_looks_like_a_domain_but_is_a_file_in_the_chat_folder_When_resolved_Then_the_file_wins()
    {
        // Given
        bool Exists(string p) => p == "/work/app/report.html";

        // When
        var result = Resolve("report.html", exists: Exists);

        // Then
        Assert.Equal(PreviewKind.Html, result.Target!.Kind);
        Assert.Equal("/work/app/report.html", result.Target.Location);
    }

    [Fact]
    public void Given_a_bare_page_name_no_file_here_answers_for_When_resolved_Then_it_is_still_a_file_in_the_chat_folder_not_a_site()
    {
        // Given / When
        var result = Resolve("report.html");

        // Then
        Assert.Equal("/work/app/report.html", result.Target!.Location);
    }

    [Fact]
    public void Given_a_bare_name_that_is_neither_a_file_kind_nor_found_When_resolved_Then_it_is_taken_as_a_domain()
    {
        // Given / When
        var result = Resolve("example.dev");

        // Then
        Assert.Equal("https://example.dev/", result.Target!.Location);
    }

    [Theory]
    [InlineData("~/site/index.html", "/home/me/site/index.html")]
    [InlineData("/tmp/a b/c.png", "/tmp/a b/c.png")]
    [InlineData("./out/page.html", "/work/app/out/page.html")]
    [InlineData("../shared/doc.pdf", "/work/shared/doc.pdf")]
    [InlineData("file:///tmp/x%20y/z.html", "/tmp/x y/z.html")]
    public void Given_a_file_path_When_resolved_Then_it_is_absolute_against_home_the_chat_folder_or_the_file_address(string raw, string expected)
    {
        // Given / When
        var result = Resolve(raw);

        // Then
        Assert.Equal(expected, result.Target!.Location);
        Assert.Equal(System.IO.Path.GetFileName(expected), result.Target.Label);
    }

    [Fact]
    public void Given_the_home_folder_itself_When_resolved_Then_it_is_read_as_home_not_as_a_file_called_tilde()
    {
        // Given / When
        var result = Resolve("~");

        // Then
        Assert.Null(result.Target);
        Assert.StartsWith("me ", result.Problem);
    }

    [Fact]
    public void Given_a_relative_path_and_a_chat_without_a_folder_When_resolved_Then_it_says_so_instead_of_guessing()
    {
        // Given / When
        var result = Resolve("./a.html", cwd: null);

        // Then
        Assert.Null(result.Target);
        Assert.Contains("no folder", result.Problem);
    }

    [Fact]
    public void Given_a_folder_When_resolved_Then_it_is_refused()
    {
        // Given / When
        var result = Resolve("/tmp/site", dir: _ => true);

        // Then
        Assert.Null(result.Target);
        Assert.Contains("folder", result.Problem);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("javascript://x")]
    [InlineData("ftp://host/file")]
    [InlineData("ftp://host/shot.png")]
    [InlineData("/tmp/notes.md")]
    public void Given_something_the_pane_can_not_show_When_resolved_Then_there_is_no_target_and_a_reason(string raw)
    {
        // Given / When
        var result = Resolve(raw);

        // Then
        Assert.Null(result.Target);
        Assert.False(string.IsNullOrEmpty(result.Problem));
    }

    [Theory]
    [InlineData("http://localhost:5173", true)]
    [InlineData("http://127.0.0.1:3000/a", true)]
    [InlineData("http://0.0.0.0:80", true)]
    [InlineData("https://example.com", false)]
    [InlineData("/tmp/a.html", false)]
    public void Given_an_address_When_asked_if_it_is_loopback_Then_only_this_computer_s_own_names_are(string url, bool expected)
    {
        // Given / When / Then
        Assert.Equal(expected, PreviewTargets.IsLoopback(url));
    }

    [Fact]
    public void Given_a_page_on_this_Mac_s_own_network_When_framed_Then_the_hint_warns_it_may_stay_blank_otherwise_it_names_framing_refusals()
    {
        // Given
        var local = Resolve("localhost:5173").Target!;
        var site = Resolve("https://example.com").Target!;

        // When / Then
        Assert.Contains("own network", PreviewTargets.FrameHint(local));
        Assert.Contains("refused", PreviewTargets.FrameHint(local));
        Assert.StartsWith("Some sites won't show", PreviewTargets.FrameHint(site));
    }

    [Fact]
    public void Given_a_remote_chat_and_a_localhost_page_When_checked_Then_it_names_the_machine_it_is_on()
    {
        // Given
        var target = Resolve("localhost:5173").Target!;
        var remote = new PreviewOrigin("studio", "default", "s1", null);

        // When
        var problem = PreviewTargets.ReachProblem(target, remote, "Studio");

        // Then
        Assert.Contains("Studio", problem);
        Assert.Null(PreviewTargets.ReachProblem(target, PreviewOrigin.Local, "This Mac"));
        Assert.Null(PreviewTargets.ReachProblem(Resolve("https://example.com").Target!, remote, "Studio"));
    }

    [Fact]
    public void Given_a_remote_chat_When_a_page_or_image_link_is_checked_Then_it_loads_through_the_gateway_but_other_files_stay_refused()
    {
        // Given / When
        var page = PreviewTargets.FileProblem("/srv/site/index.html", "studio", Home, _ => false);
        var image = PreviewTargets.FileProblem("/srv/shot.png", "studio", Home, _ => false);
        var doc = PreviewTargets.FileProblem("/srv/notes.md", "studio", Home, _ => false);
        var local = PreviewTargets.FileProblem("/srv/site/index.html", null, Home, _ => false);

        // Then
        Assert.Null(page);
        Assert.Null(image);
        Assert.Contains("studio", doc);
        Assert.Contains("any more", local);
    }
}
