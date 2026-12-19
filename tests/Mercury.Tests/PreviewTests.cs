using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;
using Mercury.Core.Preview;

namespace Mercury.Tests;

public class PreviewDirectivesTests
{
    [Fact]
    public void Given_a_directive_with_a_file_When_split_Then_the_prose_around_it_is_kept_in_order()
    {
        // Given
        var text = "Here it is: ::preview{file=\"/tmp/demo.html\" height=\"400\"} enjoy";

        // When
        var segments = PreviewDirectives.Split(text)!;

        // Then
        Assert.Equal(["Here it is: ", null, " enjoy"], segments.Select(s => s.Prose));
        var directive = segments[1].Directive!;
        Assert.Equal("preview", directive.Name);
        Assert.Equal("/tmp/demo.html", directive.File);
        Assert.Equal(400, directive.Height);
        Assert.Equal("::preview{file=\"/tmp/demo.html\" height=\"400\"}", directive.Source);
    }

    [Fact]
    public void Given_a_paragraph_past_the_length_cap_When_split_Then_it_is_not_scanned()
    {
        // Given
        var text = new string('x', 4790) + " ::preview{file=\"/a.html\"}";

        // When / Then
        Assert.Null(PreviewDirectives.Split(text));
        Assert.NotNull(PreviewDirectives.Split(new string('x', 4700) + " ::preview{file=\"/a.html\"}"));
    }

    [Theory]
    [InlineData("std::vector<int> v")]
    [InlineData("no directive here")]
    [InlineData("::preview{file=\"/a.html\"")]
    public void Given_text_without_a_whole_directive_When_split_Then_it_is_left_alone(string text)
    {
        // Given / When / Then
        Assert.Null(PreviewDirectives.Split(text));
    }

    [Fact]
    public void Given_a_brace_body_past_the_cap_When_split_Then_the_directive_is_not_taken()
    {
        // Given
        var text = "::preview{file=\"/" + new string('a', PreviewDirectives.BodyMax) + ".html\"}";

        // When / Then
        Assert.Null(PreviewDirectives.Split(text));
    }

    [Fact]
    public void Given_single_quotes_an_autolink_wrapped_address_and_escaped_underscores_When_parsed_Then_the_values_are_clean()
    {
        // Given
        var text = "::preview{url='<https://example.com/a\\_b>' file='/tmp/a\\_b.html'}";

        // When
        var directive = PreviewDirectives.Split(text)!.Single().Directive!;

        // Then
        Assert.Equal("https://example.com/a_b", directive.Url);
        Assert.Equal("/tmp/a_b.html", directive.File);
    }

    [Fact]
    public void Given_a_plain_http_address_When_read_Then_it_is_a_url_as_well()
    {
        // Given
        var directive = PreviewDirectives.Split("::preview{url=\"http://127.0.0.1:8080/x\"}")!.Single().Directive!;

        // When / Then
        Assert.Equal("http://127.0.0.1:8080/x", directive.Url);
    }

    [Fact]
    public void Given_a_directive_of_another_name_next_to_a_preview_one_When_extracted_Then_only_the_preview_one_is_lifted()
    {
        // Given
        var extraction = PreviewDirectives.Extract("::other{file=\"/a.html\"} then ::preview{file=\"/b.html\"}");

        // When / Then
        Assert.Equal("/b.html", Assert.Single(extraction.Directives).File);
        Assert.StartsWith("::other{file=\"/a.html\"} then ", extraction.Text);
    }

    [Fact]
    public void Given_a_directive_written_inside_inline_code_after_a_space_When_extracted_Then_it_stays_code()
    {
        // Given
        var extraction = PreviewDirectives.Extract("Write `run ::preview{file=\"/a.html\"} now` to show it.");

        // When / Then
        Assert.Empty(extraction.Directives);
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///etc/passwd")]
    [InlineData("/tmp/a.html")]
    public void Given_an_address_that_is_not_a_web_address_When_read_Then_it_is_no_url(string url)
    {
        // Given
        var directive = PreviewDirectives.Split($"::preview{{url=\"{url}\"}}")!.Single().Directive!;

        // When / Then
        Assert.Null(directive.Url);
    }

    [Theory]
    [InlineData("10", 120)]
    [InlineData("480", 480)]
    [InlineData("99999", 1200)]
    [InlineData("tall", null)]
    [InlineData("-5", null)]
    [InlineData("3.5", null)]
    public void Given_a_height_attribute_When_read_Then_it_is_a_clamped_whole_number_or_nothing(string raw, int? expected)
    {
        // Given
        var directive = PreviewDirectives.Split($"::preview{{file=\"/a.html\" height=\"{raw}\"}}")!.Single().Directive!;

        // When / Then
        Assert.Equal(expected, directive.Height);
    }

    [Fact]
    public void Given_a_reply_with_a_directive_a_code_fence_and_inline_code_When_extracted_Then_only_the_real_directive_is_lifted()
    {
        // Given
        var markdown = "Look ::preview{file=\"/tmp/a_b.html\"}\n\n```\n::preview{file=\"/tmp/fenced.html\"}\n```\n\nAnd `::preview{file=\"/tmp/inline.html\"}` too.";

        // When
        var extraction = PreviewDirectives.Extract(markdown);

        // Then
        Assert.Equal("/tmp/a_b.html", Assert.Single(extraction.Directives).File);
        Assert.Contains($"Look {extraction.Prefix}0z", extraction.Text);
        Assert.Contains("::preview{file=\"/tmp/fenced.html\"}", extraction.Text);
        Assert.Contains("`::preview{file=\"/tmp/inline.html\"}`", extraction.Text);
    }

    [Theory]
    [InlineData("::preview{height=\"200\"}")]
    [InlineData("::preview")]
    [InlineData("::other{file=\"/a.html\"}")]
    [InlineData("::preview{file=\"\"}")]
    public void Given_a_directive_with_nothing_to_show_or_another_name_When_extracted_Then_it_stays_the_text_it_was(string text)
    {
        // Given / When
        var extraction = PreviewDirectives.Extract(text);

        // Then
        Assert.Empty(extraction.Directives);
        Assert.Equal(text, extraction.Text);
    }

    [Fact]
    public void Given_a_reply_that_already_contains_the_token_prefix_When_extracted_Then_the_prefix_moves_so_nothing_is_confused()
    {
        // Given / When
        var extraction = PreviewDirectives.Extract("mercurypreview0z ::preview{file=\"/a.html\"}");

        // Then
        Assert.NotEqual("mercurypreview", extraction.Prefix);
        Assert.StartsWith("mercurypreview0z ", extraction.Text);
    }

    [Fact]
    public void Given_rendered_html_with_tokens_When_restored_Then_each_gets_its_own_widget_and_an_unknown_token_stays()
    {
        // Given
        var extraction = PreviewDirectives.Extract("::preview{file=\"/a.html\"} and ::preview{url=\"https://x.dev\"}");
        var html = $"<p>{extraction.Prefix}0z and {extraction.Prefix}1z {extraction.Prefix}2z {extraction.Prefix}7z</p>";

        // When
        var restored = PreviewDirectives.Restore(html, extraction, d => $"[{d.File ?? d.Url}]");

        // Then
        Assert.Equal($"<p>[/a.html] and [https://x.dev] {extraction.Prefix}2z {extraction.Prefix}7z</p>", restored);
    }

    [Fact]
    public void Given_a_page_directive_When_drawn_Then_it_has_a_frame_slot_a_name_and_a_button_for_the_pane()
    {
        // Given
        var directive = PreviewDirectives.Split("::preview{file=\"/tmp/a&b.html\" height=\"300\"}")!.Single().Directive!;

        // When
        var html = PreviewDirectives.WidgetHtml(directive);

        // Then
        Assert.Contains("data-kind=\"frame\"", html);
        Assert.Contains("data-target=\"/tmp/a&amp;b.html\"", html);
        Assert.Contains("data-height=\"300\"", html);
        Assert.Contains("class=\"pd-frame\"", html);
        Assert.Contains("class=\"pd-pane\"", html);
        Assert.Contains(">a&amp;b.html</span>", html);
    }

    [Fact]
    public void Given_an_image_or_pdf_directive_When_drawn_Then_it_is_a_card_with_an_open_in_pane_button_and_no_frame()
    {
        // Given
        var directive = PreviewDirectives.Split("::preview{file=\"/tmp/shot.png\"}")!.Single().Directive!;

        // When
        var html = PreviewDirectives.WidgetHtml(directive);

        // Then
        Assert.Contains("data-kind=\"file\"", html);
        Assert.Contains("class=\"pd-pane\"", html);
        Assert.DoesNotContain("pd-frame", html);
    }

    [Fact]
    public void Given_a_file_the_pane_does_not_show_When_drawn_Then_the_card_offers_only_Finder()
    {
        // Given
        var directive = PreviewDirectives.Split("::preview{file=\"/tmp/notes.md\"}")!.Single().Directive!;

        // When
        var html = PreviewDirectives.WidgetHtml(directive);

        // Then
        Assert.DoesNotContain("pd-pane", html);
        Assert.Contains("Show in Finder", html);
    }

    [Fact]
    public void Given_an_address_directive_When_drawn_Then_it_is_a_url_card_that_can_open_in_the_pane_or_the_browser()
    {
        // Given
        var directive = PreviewDirectives.Split("::preview{url=\"https://example.com/p\"}")!.Single().Directive!;

        // When
        var html = PreviewDirectives.WidgetHtml(directive);

        // Then
        Assert.Contains("data-kind=\"url\"", html);
        Assert.Contains("data-target=\"https://example.com/p\"", html);
        Assert.Contains("pd-pane", html);
        Assert.Contains("Open in browser", html);
    }

    [Fact]
    public void Given_a_reply_with_a_directive_When_rendered_as_markdown_Then_the_widget_replaces_it_whole_even_with_underscores_and_an_address()
    {
        // Given
        var markdown = "Done:\n\n::preview{file=\"/tmp/my_demo_page.html\" height=\"320\"}\n\nSee also ::preview{url=\"https://example.com/a_b_c\"}.";

        // When
        var html = MarkdownRenderer.ToHtml(markdown);

        // Then
        Assert.Contains("data-target=\"/tmp/my_demo_page.html\"", html);
        Assert.Contains("data-target=\"https://example.com/a_b_c\"", html);
        Assert.DoesNotContain("::preview", html);
        Assert.DoesNotContain("mercurypreview", html);
    }

    [Fact]
    public void Given_a_directive_in_a_code_fence_When_rendered_Then_it_shows_as_code()
    {
        // Given
        var html = MarkdownRenderer.ToHtml("```\n::preview{file=\"/a.html\"}\n```");

        // When / Then
        Assert.Contains("::preview{file=", html);
        Assert.DoesNotContain("preview-directive", html);
    }
}

public class PreviewFrameTests
{
    private static PreviewTarget Of(PreviewKind kind, string location = "/a/x.html") => new(kind, location, "x", location);

    [Fact]
    public void Given_a_local_page_When_framed_Then_scripts_run_but_without_the_app_s_origin()
    {
        // Given / When
        var sandbox = PreviewFrame.Sandbox(Of(PreviewKind.Html), remote: false, "http://localhost");

        // Then
        Assert.Equal("allow-scripts", sandbox);
        Assert.DoesNotContain("allow-same-origin", sandbox);
    }

    [Fact]
    public void Given_a_page_from_another_machine_When_framed_Then_it_gets_no_permissions_at_all()
    {
        // Given / When / Then
        Assert.Equal("", PreviewFrame.Sandbox(Of(PreviewKind.Html), remote: true, "http://localhost"));
    }

    [Fact]
    public void Given_a_web_address_on_another_origin_When_framed_Then_it_keeps_its_own_origin_for_its_storage()
    {
        // Given / When
        var sandbox = PreviewFrame.Sandbox(Of(PreviewKind.Url, "http://localhost:5173/"), remote: false, "http://localhost");

        // Then
        Assert.Contains("allow-same-origin", sandbox);
    }

    [Theory]
    [InlineData("http://localhost/page", "http://localhost")]
    [InlineData("http://LOCALHOST:80/page", "http://localhost")]
    [InlineData("http://localhost/page", null)]
    public void Given_an_address_on_the_app_s_own_origin_or_one_nobody_knows_When_framed_Then_same_origin_is_withheld(string url, string? app)
    {
        // Given / When
        var sandbox = PreviewFrame.Sandbox(Of(PreviewKind.Url, url), remote: false, app);

        // Then
        Assert.DoesNotContain("allow-same-origin", sandbox);
        Assert.Contains("allow-scripts", sandbox);
    }

    [Theory]
    [InlineData(PreviewKind.Image)]
    [InlineData(PreviewKind.Pdf)]
    public void Given_an_image_or_a_pdf_When_framed_Then_there_is_no_sandbox_to_set(PreviewKind kind)
    {
        // Given / When / Then
        Assert.Null(PreviewFrame.Sandbox(Of(kind), remote: false, "http://localhost"));
    }

    [Fact]
    public void Given_a_remote_page_When_made_safe_Then_the_policy_comes_first_and_allows_no_script_or_network()
    {
        // Given / When
        var doc = PreviewFrame.WithRemoteCsp("<script>steal()</script><p>hi</p>");

        // Then
        Assert.StartsWith("<meta http-equiv=\"Content-Security-Policy\"", doc);
        Assert.Contains("default-src 'none'", doc);
        Assert.DoesNotContain("script-src", PreviewFrame.RemoteCsp());
        Assert.EndsWith("<script>steal()</script><p>hi</p>", doc);
    }

    [Fact]
    public void Given_a_nonce_When_a_remote_page_is_framed_Then_only_scripts_carrying_it_may_run()
    {
        // Given / When
        var doc = PreviewFrame.WithRemoteCsp(PreviewFrame.InlineChrome("<body><script>page()</script></body>", "t", "", "N0NCE"), "N0NCE");

        // Then
        Assert.Contains("script-src 'nonce-N0NCE'", doc);
        Assert.Contains("<script nonce=\"N0NCE\">", doc);
        Assert.Equal(2, System.Text.RegularExpressions.Regex.Matches(doc, "<script nonce=\"N0NCE\">").Count);
        Assert.Contains("<script>page()</script>", doc);
    }

    [Fact]
    public void Given_theme_values_with_markup_When_the_prelude_is_built_Then_nothing_can_close_the_style_block()
    {
        // Given
        var vars = new Dictionary<string, string> { ["--foreground"] = "#fff</style><script>x()</script>", ["bad name"] = "red", ["--card"] = "#000" };

        // When
        var prelude = PreviewFrame.ThemePrelude(vars, "Inter, \"SF Pro\"; evil", "light");

        // Then
        Assert.DoesNotContain("</style><script", prelude);
        Assert.DoesNotContain("bad name", prelude);
        Assert.Contains("--card:#000", prelude);
        Assert.Contains("color-scheme:light", prelude);
        Assert.Contains("background:transparent", prelude);
        Assert.Contains("font-family:Inter, \"SF Pro\" evil;", prelude);
    }

    [Fact]
    public void Given_an_unknown_scheme_When_the_prelude_is_built_Then_it_is_dark()
    {
        // Given / When
        var prelude = PreviewFrame.ThemePrelude(new Dictionary<string, string>(), "", "sepia");

        // Then
        Assert.Contains("color-scheme:dark", prelude);
        Assert.DoesNotContain("font-family", prelude);
    }

    [Fact]
    public void Given_a_page_with_a_body_When_chromed_Then_the_scripts_go_before_the_last_close_and_the_theme_leads()
    {
        // Given
        var html = "<html><body><p>hi</p></BODY ></html>";

        // When
        var doc = PreviewFrame.InlineChrome(html, "tok123", "<style>P</style>");

        // Then
        Assert.StartsWith("<style>P</style><html>", doc);
        Assert.True(doc.IndexOf("tok123", StringComparison.Ordinal) < doc.IndexOf("</BODY >", StringComparison.Ordinal));
        Assert.Contains("window.hermes=", doc);
        Assert.EndsWith("</BODY ></html>", doc);
    }

    [Fact]
    public void Given_a_page_that_mentions_the_closing_tag_in_a_string_When_chromed_Then_the_scripts_go_before_the_last_one()
    {
        // Given
        var html = "<body><script>var s='</body>';</script><p>x</p></body>";

        // When
        var doc = PreviewFrame.InlineChrome(html, "tok", "");

        // Then
        Assert.StartsWith("<body><script>var s='</body>';</script><p>x</p><script>", doc);
        Assert.EndsWith("</body>", doc);
    }

    [Fact]
    public void Given_a_fragment_without_a_body_When_chromed_Then_the_scripts_are_appended()
    {
        // Given / When
        var doc = PreviewFrame.InlineChrome("<p>hi</p>", "tok", "");

        // Then
        Assert.StartsWith("<p>hi</p><script>", doc);
    }

    [Fact]
    public void Given_a_token_with_quotes_When_the_measuring_script_is_built_Then_it_is_encoded_as_a_string()
    {
        // Given / When
        var script = PreviewFrame.MeasureScript("a\"b");

        // Then
        Assert.Contains("var t=\"a\\u0022b\"", script);
        Assert.Contains("mercury-preview-size", script);
    }

    [Theory]
    [InlineData("mercury-preview-size", "t", "t", 500.4, 500)]
    [InlineData("mercury-preview-size", "t", "t", 5, 120)]
    [InlineData("mercury-preview-size", "t", "t", 99999, 1200)]
    [InlineData("mercury-preview-size", "other", "t", 500, null)]
    [InlineData("something-else", "t", "t", 500, null)]
    [InlineData("mercury-preview-size", "t", "t", -1, null)]
    [InlineData("mercury-preview-size", "t", "t", double.NaN, null)]
    [InlineData("mercury-preview-size", "t", "t", double.PositiveInfinity, null)]
    public void Given_a_message_from_a_frame_When_read_Then_only_ours_with_our_token_and_a_sane_height_moves_the_layout(string type, string token, string expected, double height, int? result)
    {
        // Given / When / Then
        Assert.Equal(result, PreviewFrame.HeightFromReport(type, token, expected, height));
    }
}

public class PreviewContentTests
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0];

    private static string TempFile(string name, byte[] bytes)
    {
        var dir = Path.Combine(Path.GetTempPath(), "mercury-preview-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Fact]
    public void Given_a_page_on_disk_When_loaded_Then_its_text_is_the_content()
    {
        // Given
        var path = TempFile("a.html", System.Text.Encoding.UTF8.GetBytes("<p>héllo</p>"));

        // When
        var content = PreviewContent.FromFile(PreviewKind.Html, path);

        // Then
        Assert.Equal("<p>héllo</p>", content.Html);
        Assert.Null(content.Problem);
    }

    [Fact]
    public void Given_an_image_on_disk_When_loaded_Then_it_is_a_data_url_of_its_real_type()
    {
        // Given
        var path = TempFile("a.png", Png);

        // When
        var content = PreviewContent.FromFile(PreviewKind.Image, path);

        // Then
        Assert.StartsWith("data:image/png;base64,", content.DataUrl);
    }

    [Fact]
    public void Given_an_svg_When_loaded_Then_it_is_an_svg_image_but_a_text_file_named_svg_is_refused()
    {
        // Given
        var svg = TempFile("a.svg", System.Text.Encoding.UTF8.GetBytes("<?xml version=\"1.0\"?><svg xmlns=\"http://www.w3.org/2000/svg\"/>"));
        var fake = TempFile("b.svg", System.Text.Encoding.UTF8.GetBytes("just words"));

        // When / Then
        Assert.StartsWith("data:image/svg+xml;base64,", PreviewContent.FromFile(PreviewKind.Image, svg).DataUrl);
        Assert.NotNull(PreviewContent.FromFile(PreviewKind.Image, fake).Problem);
    }

    [Fact]
    public void Given_a_pdf_and_something_that_is_not_one_When_loaded_Then_only_the_real_one_is_content()
    {
        // Given
        var pdf = TempFile("a.pdf", System.Text.Encoding.ASCII.GetBytes("%PDF-1.7 body"));
        var fake = TempFile("b.pdf", System.Text.Encoding.ASCII.GetBytes("PDF-1"));
        var tiny = TempFile("c.pdf", System.Text.Encoding.ASCII.GetBytes("%PDF"));

        // When / Then
        Assert.StartsWith("data:application/pdf;base64,", PreviewContent.FromFile(PreviewKind.Pdf, pdf).DataUrl);
        Assert.Equal("Not a PDF", PreviewContent.FromFile(PreviewKind.Pdf, fake).Problem);
        Assert.Equal("Not a PDF", PreviewContent.FromFile(PreviewKind.Pdf, tiny).Problem);
    }

    [Fact]
    public void Given_a_file_of_exactly_the_limit_When_loaded_Then_it_is_taken()
    {
        // Given
        var path = TempFile("edge.html", new byte[PreviewContent.MaxBytes]);

        // When / Then
        Assert.Null(PreviewContent.FromFile(PreviewKind.Html, path).Problem);
    }

    [Fact]
    public void Given_a_file_that_is_gone_When_loaded_Then_the_problem_says_so()
    {
        // Given / When
        var content = PreviewContent.FromFile(PreviewKind.Html, "/nonexistent-dir-xyz/a.html");

        // Then
        Assert.Contains("any more", content.Problem);
    }

    [Fact]
    public void Given_a_file_over_the_limit_When_loaded_Then_it_is_refused_with_sizes()
    {
        // Given
        var path = TempFile("big.html", new byte[PreviewContent.MaxBytes + 1]);

        // When
        var content = PreviewContent.FromFile(PreviewKind.Html, path);

        // Then
        Assert.StartsWith("Too big to preview (8 MB; the limit is 8 MB)", content.Problem);
    }

    [Fact]
    public void Given_a_remote_answer_When_decoded_Then_the_same_content_as_a_local_file_comes_out()
    {
        // Given
        var url = "data:text/html;base64," + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("<b>x</b>"));
        var image = "data:image/png;base64," + Convert.ToBase64String(Png);

        // When / Then
        Assert.Equal("<b>x</b>", PreviewContent.FromDataUrl(PreviewKind.Html, "/r/a.html", url).Html);
        Assert.StartsWith("data:image/png;base64,", PreviewContent.FromDataUrl(PreviewKind.Image, "/r/a.png", image).DataUrl);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("http://x/y")]
    [InlineData("data:text/html,<p>plain</p>")]
    [InlineData("data:text/html;base64,@@@@")]
    public void Given_a_remote_answer_that_is_not_a_base64_data_url_When_decoded_Then_it_is_a_problem_not_a_crash(string? answer)
    {
        // Given / When
        var content = PreviewContent.FromDataUrl(PreviewKind.Html, "/r/a.html", answer);

        // Then
        Assert.NotNull(content.Problem);
        Assert.Null(content.Html);
    }

    [Fact]
    public void Given_a_remote_answer_over_the_limit_When_decoded_Then_it_is_refused()
    {
        // Given
        var url = "data:text/html;base64," + Convert.ToBase64String(new byte[PreviewContent.MaxBytes + 1]);

        // When / Then
        Assert.StartsWith("Too big", PreviewContent.FromDataUrl(PreviewKind.Html, "/r/a.html", url).Problem);
    }

    [Theory]
    [InlineData("\"data:text/html;base64,AAAA\"", "data:text/html;base64,AAAA")]
    [InlineData("{\"dataUrl\":\"data:image/png;base64,AAAA\"}", "data:image/png;base64,AAAA")]
    [InlineData("{\"other\":1}", null)]
    [InlineData("42", null)]
    [InlineData("null", null)]
    public void Given_a_gateway_answer_When_the_data_url_is_read_Then_a_bare_string_or_a_dataUrl_field_both_work(string json, string? expected)
    {
        // Given
        var body = System.Text.Json.Nodes.JsonNode.Parse(json);

        // When / Then
        Assert.Equal(expected, PreviewContent.DataUrlOf(body));
    }

    [Fact]
    public void Given_an_address_kind_When_asked_for_file_content_Then_there_is_nothing_to_draw()
    {
        // Given / When / Then
        Assert.Equal("Nothing to draw", PreviewContent.FromBytes(PreviewKind.Url, "x", []).Problem);
    }
}

public class PreviewGatewayEventsTests
{
    private static readonly Guid Chat = Guid.NewGuid();
    private static readonly PreviewOrigin Origin = new(Mercury.Core.Gateway.GatewayRegistry.LocalId, "default", "s1", "/work/app");

    private static GatewayEvent Event(string type, string payload) => new(type, "rt1", JsonNode.Parse(payload));

    private static bool Apply(PreviewPaneState pane, GatewayEvent e, bool onScreen = true, Func<string, bool>? exists = null, Func<string, bool>? dir = null) =>
        PreviewGatewayEvents.Apply(pane, e, Chat, onScreen, Origin, "/home/me", exists ?? (_ => false), dir ?? (_ => false));

    [Fact]
    public void Given_the_agent_opens_a_web_address_for_a_chat_on_screen_When_applied_Then_the_pane_opens_with_it_under_the_agent_s_label()
    {
        // Given
        var pane = new PreviewPaneState();

        // When
        var changed = Apply(pane, Event("preview.open", "{\"url\":\"localhost:3000\",\"label\":\"My app\"}"));

        // Then
        Assert.True(changed);
        Assert.False(pane.Collapsed);
        var tab = pane.SelectedFor(Chat)!;
        Assert.Equal("http://localhost:3000/", tab.Target.Location);
        Assert.Equal("My app", tab.Target.Label);
    }

    [Fact]
    public void Given_the_agent_opens_a_relative_file_When_applied_Then_it_is_read_against_the_chat_s_folder()
    {
        // Given
        var pane = new PreviewPaneState();

        // When
        Apply(pane, Event("preview.open", "{\"url\":\"out/report.html\"}"));

        // Then
        Assert.Equal("/work/app/out/report.html", pane.SelectedFor(Chat)!.Target.Location);
    }

    [Fact]
    public void Given_a_chat_that_is_not_on_screen_When_the_agent_opens_a_preview_Then_nothing_opens()
    {
        // Given
        var pane = new PreviewPaneState();

        // When
        var changed = Apply(pane, Event("preview.open", "{\"url\":\"https://a.dev\"}"), onScreen: false);

        // Then
        Assert.False(changed);
        Assert.Empty(pane.Tabs);
    }

    [Theory]
    [InlineData("{\"url\":\"\"}")]
    [InlineData("{}")]
    [InlineData("{\"url\":\"/work/app/notes.md\"}")]
    [InlineData("{\"url\":\"/work/app\"}")]
    [InlineData("{\"url\":5}")]
    public void Given_an_open_with_nothing_the_pane_can_show_When_applied_Then_it_is_ignored(string payload)
    {
        // Given
        var pane = new PreviewPaneState();

        // When
        var changed = Apply(pane, Event("preview.open", payload), dir: p => p == "/work/app");

        // Then
        Assert.False(changed);
        Assert.Empty(pane.Tabs);
    }

    [Fact]
    public void Given_an_event_without_an_object_payload_When_applied_Then_it_is_ignored()
    {
        // Given
        var pane = new PreviewPaneState();

        // When
        var changed = Apply(pane, new GatewayEvent("preview.open", "rt1", null));

        // Then
        Assert.False(changed);
    }

    [Fact]
    public void Given_the_agent_closes_with_no_address_When_applied_Then_every_tab_of_that_chat_closes()
    {
        // Given
        var pane = new PreviewPaneState();
        Apply(pane, Event("preview.open", "{\"url\":\"https://a.dev\"}"));
        pane.Open(new PreviewTarget(PreviewKind.Html, "/w/a.html", "a.html", "/w/a.html"), Chat);

        // When
        var changed = Apply(pane, Event("preview.close", "{\"url\":\"\"}"));

        // Then
        Assert.True(changed);
        Assert.Empty(pane.Tabs);
    }

    [Fact]
    public void Given_the_agent_closes_one_address_as_it_opened_it_When_applied_Then_only_that_tab_closes()
    {
        // Given
        var pane = new PreviewPaneState();
        Apply(pane, Event("preview.open", "{\"url\":\"docs.example.com\"}"));
        pane.Open(new PreviewTarget(PreviewKind.Html, "/w/a.html", "a.html", "/w/a.html"), Chat);

        // When
        var changed = Apply(pane, Event("preview.close", "{\"url\":\"docs.example.com\"}"));

        // Then
        Assert.True(changed);
        Assert.Equal(["a.html"], pane.Tabs.Select(t => t.Target.Label));
    }

    [Fact]
    public void Given_a_close_for_a_chat_that_is_not_on_screen_When_applied_Then_the_user_s_pane_is_left_alone()
    {
        // Given
        var pane = new PreviewPaneState();
        Apply(pane, Event("preview.open", "{\"url\":\"https://a.dev\"}"));

        // When
        var changed = Apply(pane, Event("preview.close", "{}"), onScreen: false);

        // Then
        Assert.False(changed);
        Assert.Single(pane.Tabs);
    }

    [Fact]
    public void Given_a_close_that_matches_nothing_When_applied_Then_it_reports_no_change()
    {
        // Given
        var pane = new PreviewPaneState();
        Apply(pane, Event("preview.open", "{\"url\":\"https://a.dev\"}"));

        // When / Then
        Assert.False(Apply(pane, Event("preview.close", "{\"url\":\"https://elsewhere.dev\"}")));
        Assert.Single(pane.Tabs);
    }

    [Fact]
    public void Given_other_event_types_When_asked_Then_only_the_two_preview_events_are_preview_events()
    {
        // Given / When / Then
        Assert.True(PreviewGatewayEvents.IsPreviewEvent("preview.open"));
        Assert.True(PreviewGatewayEvents.IsPreviewEvent("preview.close"));
        Assert.False(PreviewGatewayEvents.IsPreviewEvent("preview.restart.complete"));
        Assert.False(PreviewGatewayEvents.IsPreviewEvent("message.complete"));
        Assert.False(Apply(new PreviewPaneState(), Event("preview.restart.complete", "{\"url\":\"https://a.dev\"}")));
    }
}

public class PreviewWatcherTests
{
    private static PreviewTarget Page(string path) => new(PreviewKind.Html, path, Path.GetFileName(path), path);

    private static (string Path, PreviewPaneState Pane, PreviewTab Tab) Setup(PreviewOrigin? origin = null)
    {
        var dir = Path.Combine(Path.GetTempPath(), "mercury-watch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "page.html");
        File.WriteAllText(path, "<p>1</p>");
        var pane = new PreviewPaneState();
        return (path, pane, pane.Open(Page(path), Guid.NewGuid(), origin));
    }

    private static async Task<bool> RevisionMoves(PreviewPaneState pane, Guid tab, int from, Action act, double seconds = 10)
    {
        var moved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void Handler() { if (pane.Find(tab) is { } t && t.Revision > from) moved.TrySetResult(true); }
        pane.Changed += Handler;
        act();
        var finished = await Task.WhenAny(moved.Task, Task.Delay(TimeSpan.FromSeconds(seconds)));
        pane.Changed -= Handler;
        return finished == moved.Task;
    }

    [Fact]
    public async Task Given_a_watched_page_When_it_is_written_in_several_steps_Then_the_tab_waits_out_the_pause_and_reloads_once()
    {
        // Given
        var (path, pane, tab) = Setup();
        using var watcher = new PreviewWatcher(pane, TimeSpan.FromMilliseconds(900));
        var moved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        pane.Changed += () => { if (pane.Find(tab.Id)!.Revision > tab.Revision) moved.TrySetResult(true); };

        // When
        for (var i = 0; i < 3; i++)
        {
            File.AppendAllText(path, $"<p>{i}</p>");
            await Task.Delay(100);
        }
        var earlyRevision = pane.Find(tab.Id)!.Revision;
        var reloaded = await Task.WhenAny(moved.Task, Task.Delay(TimeSpan.FromSeconds(10))) == moved.Task;
        await Task.Delay(1200);

        // Then
        Assert.Equal(tab.Revision, earlyRevision);
        Assert.True(reloaded);
        Assert.Equal(tab.Revision + 1, pane.Find(tab.Id)!.Revision);
    }

    [Fact]
    public async Task Given_a_watched_page_When_it_is_deleted_and_comes_back_Then_the_tab_says_missing_then_loads_again()
    {
        // Given
        var (path, pane, tab) = Setup();
        using var watcher = new PreviewWatcher(pane, TimeSpan.FromMilliseconds(50));

        // When
        var gone = await RevisionMoves(pane, tab.Id, tab.Revision, () => File.Delete(path));
        var missing = pane.Find(tab.Id)!.Missing;
        var back = await RevisionMoves(pane, tab.Id, pane.Find(tab.Id)!.Revision, () => File.WriteAllText(path, "<p>again</p>"));

        // Then
        Assert.True(gone);
        Assert.True(missing);
        Assert.True(back);
        Assert.False(pane.Find(tab.Id)!.Missing);
    }

    [Fact]
    public async Task Given_a_page_from_another_machine_When_a_file_of_the_same_path_changes_here_Then_the_tab_is_not_touched()
    {
        // Given
        var (path, pane, tab) = Setup(new PreviewOrigin("studio", "default", "s1", null));
        using var watcher = new PreviewWatcher(pane, TimeSpan.FromMilliseconds(50));

        // When
        var reloaded = await RevisionMoves(pane, tab.Id, tab.Revision, () => File.AppendAllText(path, "x"), seconds: 1);

        // Then
        Assert.False(reloaded);
    }

    [Fact]
    public async Task Given_a_closed_tab_When_its_file_changes_Then_nothing_fires_and_disposing_stops_every_watch()
    {
        // Given
        var (path, pane, tab) = Setup();
        var watcher = new PreviewWatcher(pane, TimeSpan.FromMilliseconds(50));
        pane.Close(tab.Id);
        var changes = 0;
        pane.Changed += () => changes++;

        // When
        File.AppendAllText(path, "x");
        await Task.Delay(400);
        watcher.Dispose();

        // Then
        Assert.Equal(0, changes);
    }
}
