using Mercury.Core.ChatItems;

namespace Mercury.Tests;

public class ChatItemsScannerTests
{
    private static readonly DateTimeOffset s_now = new(2026, 12, 19, 15, 0, 0, TimeSpan.Zero);

    private static ScanRow Said(string text, DateTimeOffset? time = null) => new(ScanRole.Assistant, null, text, time);

    private static ScanRow Tool(string name, string result) => new(ScanRole.Tool, name, result, null);

    private static IReadOnlyList<ChatItem> Scan(params ScanRow[] rows) => ChatItemScanner.Collect(rows, s_now);

    [Fact]
    public void Given_a_media_tag_with_an_unknown_extension_When_scanning_Then_it_is_listed_as_a_file()
    {
        // Given
        var row = Said("Here you go\nMEDIA:/Users/me/out/data.xyz");

        // When
        var items = Scan(row);

        // Then
        var item = Assert.Single(items);
        Assert.Equal(ChatItemKind.File, item.Kind);
        Assert.Equal("/Users/me/out/data.xyz", item.Value);
        Assert.Equal("data.xyz", item.Label);
    }

    [Fact]
    public void Given_a_media_tag_in_a_sentence_When_scanning_Then_trailing_punctuation_is_dropped()
    {
        // Given
        var row = Said("It is saved: MEDIA:/Users/me/report.pdf.");

        // When
        var items = Scan(row);

        // Then
        Assert.Equal("/Users/me/report.pdf", Assert.Single(items).Value);
    }

    [Fact]
    public void Given_a_media_path_with_spaces_When_scanning_Then_the_whole_path_is_one_item()
    {
        // Given
        var row = Said("MEDIA:/Users/me/mock ups/Scroll Indicators.html");

        // When
        var items = Scan(row);

        // Then
        Assert.Equal("/Users/me/mock ups/Scroll Indicators.html", Assert.Single(items).Value);
    }

    [Fact]
    public void Given_a_media_value_that_is_not_a_path_When_scanning_Then_nothing_is_listed()
    {
        // Given
        var row = Said("MEDIA: nothing");

        // When
        var items = Scan(row);

        // Then
        Assert.Empty(items);
    }

    [Fact]
    public void Given_an_image_and_a_web_link_When_scanning_Then_they_get_their_kinds()
    {
        // Given
        var row = Said("![chart](/Users/me/chart.png) and https://example.com/guide/getting-started");

        // When
        var items = Scan(row);

        // Then
        Assert.Equal(2, items.Count);
        Assert.Contains(items, i => i.Kind == ChatItemKind.Image && i.Value == "/Users/me/chart.png");
        Assert.Contains(items, i => i.Kind == ChatItemKind.Link && i.Value == "https://example.com/guide/getting-started");
    }

    [Fact]
    public void Given_a_data_image_When_scanning_Then_it_is_an_image()
    {
        // Given
        var row = Said("![x](data:image/png;base64,AAAA)");

        // When
        var items = Scan(row);

        // Then
        Assert.Equal(ChatItemKind.Image, Assert.Single(items).Kind);
    }

    [Fact]
    public void Given_a_bare_path_read_but_not_made_When_scanning_Then_it_is_not_listed()
    {
        // Given
        var row = Said("I read /Users/me/notes.md and it was fine.");

        // When
        var items = Scan(row);

        // Then
        Assert.Empty(items);
    }

    [Theory]
    [InlineData("Saved to /Users/me/out.pdf")]
    [InlineData("I wrote /Users/me/out.pdf")]
    [InlineData("Generated /Users/me/out.pdf")]
    [InlineData("Exported /Users/me/out.pdf")]
    [InlineData("Rendered /Users/me/out.pdf")]
    [InlineData("It created /Users/me/out.pdf")]
    [InlineData("It produced /Users/me/out.pdf")]
    public void Given_a_bare_path_after_a_creation_word_When_scanning_Then_it_is_listed(string text)
    {
        // Given
        var row = Said(text);

        // When
        var items = Scan(row);

        // Then
        Assert.Equal("/Users/me/out.pdf", Assert.Single(items).Value);
    }

    [Fact]
    public void Given_a_creation_word_on_the_line_above_When_scanning_Then_the_next_line_s_path_is_not_listed()
    {
        // Given
        var row = Said("I created a plan.\n/Users/me/other.pdf is what I read");

        // When
        var items = Scan(row);

        // Then
        Assert.Empty(items);
    }

    [Fact]
    public void Given_a_local_markdown_link_When_it_is_not_said_to_be_made_Then_it_is_skipped_but_a_made_one_counts()
    {
        // Given
        var read = Said("See [notes](/Users/me/notes.md) for details.");
        var made = Said("I saved [the report](/Users/me/report.pdf).");

        // When
        var readItems = Scan(read);
        var madeItems = Scan(made);

        // Then
        Assert.Empty(readItems);
        Assert.Equal("/Users/me/report.pdf", Assert.Single(madeItems).Value);
    }

    [Fact]
    public void Given_a_media_href_link_When_scanning_Then_the_decoded_path_is_listed()
    {
        // Given
        var row = Said("[the file](#media:%2FUsers%2Fme%2Fmy%20file.pdf)");

        // When
        var items = Scan(row);

        // Then
        Assert.Equal("/Users/me/my file.pdf", Assert.Single(items).Value);
    }

    [Fact]
    public void Given_a_markdown_image_When_scanning_Then_it_is_listed_once()
    {
        // Given
        var row = Said("![alt](/Users/me/a.png)");

        // When
        var items = Scan(row);

        // Then
        Assert.Single(items);
    }

    [Fact]
    public void Given_a_pip_download_in_a_tool_result_When_scanning_Then_it_is_ignored_unless_explicit()
    {
        // Given
        var noise = Tool("terminal", "Downloading https://files.pythonhosted.org/packages/ab/cd/pkg-1.0-py3-none-any.whl");
        var wheel = Said("Saved to /Users/me/.cache/pip/wheels/pkg-1.0.zip");
        var explicitWheel = Said("MEDIA:/Users/me/dist/pkg-1.0.whl");

        // When
        var noiseItems = Scan(noise);
        var wheelItems = Scan(wheel);
        var explicitItems = Scan(explicitWheel);

        // Then
        Assert.Empty(noiseItems);
        Assert.Empty(wheelItems);
        Assert.Single(explicitItems);
    }

    [Fact]
    public void Given_a_producer_tool_When_its_result_names_paths_Then_every_path_counts()
    {
        // Given
        var row = Tool("write_file", "{\"bytes_written\": 12, \"message\": \"ok\"}\nWrote /Users/me/a.md and /Users/me/b.md");

        // When
        var items = Scan(row);

        // Then
        Assert.Equal(["/Users/me/a.md", "/Users/me/b.md"], items.Select(i => i.Value).Order());
    }

    [Fact]
    public void Given_a_terminal_json_result_When_its_output_says_where_a_file_was_made_Then_only_that_line_counts()
    {
        // Given
        var row = Tool("terminal", "{\"output\": \"ls\\n/Users/me/listing.txt\\nwrote /Users/me/made.png\", \"exit_code\": 0}");

        // When
        var items = Scan(row);

        // Then
        Assert.Equal("/Users/me/made.png", Assert.Single(items).Value);
    }

    [Fact]
    public void Given_a_terminal_result_that_is_one_path_field_When_scanning_Then_it_is_listed()
    {
        // Given
        var row = Tool("terminal", "{\"path\": \"/Users/me/out/report.csv\"}");

        // When
        var items = Scan(row);

        // Then
        Assert.Equal("/Users/me/out/report.csv", Assert.Single(items).Value);
    }

    [Fact]
    public void Given_a_plain_terminal_result_When_it_has_a_created_path_Then_it_is_read_as_prose()
    {
        // Given
        var row = Tool("terminal", "Saved /Users/me/shot.png\nlisting /Users/me/other.png");

        // When
        var items = Scan(row);

        // Then
        Assert.Equal("/Users/me/shot.png", Assert.Single(items).Value);
    }

    [Fact]
    public void Given_a_strong_key_in_any_tool_result_When_scanning_Then_its_value_is_listed()
    {
        // Given
        var row = Tool("custom_tool", "{\"result\": {\"saved_to\": \"/Users/me/x.json\", \"note\": \"/Users/me/ignored.json\"}}");

        // When
        var items = Scan(row);

        // Then
        Assert.Equal("/Users/me/x.json", Assert.Single(items).Value);
    }

    [Fact]
    public void Given_a_producer_key_on_a_non_producer_tool_When_scanning_Then_it_is_not_listed()
    {
        // Given
        var row = Tool("read_file", "{\"path\": \"/Users/me/read.md\", \"file_path\": \"/Users/me/read2.md\"}");

        // When
        var items = Scan(row);

        // Then
        Assert.Empty(items);
    }

    [Fact]
    public void Given_a_producer_key_on_a_producer_tool_When_scanning_Then_it_is_listed()
    {
        // Given
        var row = Tool("image_generate", "{\"image\": \"/Users/me/pic.png\"}");

        // When
        var items = Scan(row);

        // Then
        Assert.Equal("/Users/me/pic.png", Assert.Single(items).Value);
    }

    [Fact]
    public void Given_an_untrusted_wrapper_When_the_payload_is_json_Then_it_is_read()
    {
        // Given
        var row = Tool("custom_tool", "<untrusted_tool_result source=\"x\">\nnote\n\n{\"saved_to\": \"/Users/me/w.json\"}\n</untrusted_tool_result>");

        // When
        var items = Scan(row);

        // Then
        Assert.Equal("/Users/me/w.json", Assert.Single(items).Value);
    }

    [Fact]
    public void Given_a_browser_vision_result_When_it_names_a_screenshot_Then_it_is_listed()
    {
        // Given
        var row = Tool("browser_vision", "Looked at it. Screenshot path: /Users/me/shots/s1.png\n");

        // When
        var items = Scan(row);

        // Then
        Assert.Equal("/Users/me/shots/s1.png", Assert.Single(items).Value);
    }

    [Fact]
    public void Given_one_file_spelled_two_ways_When_scanning_Then_it_is_listed_once_at_its_first_sighting()
    {
        // Given
        var first = Said("MEDIA:/Users/me/out/a.png", s_now.AddMinutes(-5));
        var again = Said("MEDIA:file:///Users/me/out/../out/a.png", s_now);

        // When
        var items = Scan(first, again);

        // Then
        var item = Assert.Single(items);
        Assert.Equal("/Users/me/out/a.png", item.Value);
        Assert.Equal(s_now.AddMinutes(-5), item.Time);
    }

    [Fact]
    public void Given_items_at_different_times_When_scanning_Then_the_newest_comes_first()
    {
        // Given
        var older = Said("MEDIA:/Users/me/old.png", s_now.AddHours(-2));
        var newer = Said("MEDIA:/Users/me/new.png", s_now);

        // When
        var items = Scan(older, newer);

        // Then
        Assert.Equal(["new.png", "old.png"], items.Select(i => i.Label));
    }

    [Fact]
    public void Given_a_row_with_no_time_When_scanning_Then_the_fallback_time_is_used()
    {
        // Given
        var row = Said("MEDIA:/Users/me/a.png");

        // When
        var items = Scan(row);

        // Then
        Assert.Equal(s_now, Assert.Single(items).Time);
    }

    [Fact]
    public void Given_more_items_than_the_cap_When_scanning_Then_only_the_newest_are_kept()
    {
        // Given
        var rows = Enumerable.Range(0, 5).Select(i => Said($"MEDIA:/Users/me/f{i}.png", s_now.AddMinutes(i))).ToArray();

        // When
        var items = ChatItemScanner.Collect(rows, s_now, max: 2);

        // Then
        Assert.Equal(["f4.png", "f3.png"], items.Select(i => i.Label));
    }

    [Theory]
    [InlineData("/Users/me/a/../b//c.txt", "/Users/me/b/c.txt")]
    [InlineData("/Users/me/./x.txt", "/Users/me/x.txt")]
    [InlineData("file:///Users/me/a%20b.txt", "/Users/me/a b.txt")]
    [InlineData("~/notes.md", "~/notes.md")]
    [InlineData("https://example.com/a/../b", "https://example.com/a/../b")]
    [InlineData("C:\\Users\\Me\\A.TXT", "c:/users/me/a.txt")]
    public void Given_a_value_When_asking_for_its_identity_Then_equal_files_share_one(string value, string identity)
    {
        // Given / When
        var result = ChatItemScanner.Identity(value);

        // Then
        Assert.Equal(identity, result);
    }

    [Theory]
    [InlineData("\"/Users/me/a.png\"", "/Users/me/a.png")]
    [InlineData("`/Users/me/a.png`", "/Users/me/a.png")]
    [InlineData("/Users/me/a.png).", "/Users/me/a.png")]
    [InlineData("/Users/me/a.png**", "/Users/me/a.png")]
    public void Given_a_wrapped_value_When_normalizing_Then_the_wrapping_goes(string raw, string clean)
    {
        // Given / When
        var result = ChatItemScanner.NormalizeValue(raw);

        // Then
        Assert.Equal(clean, result);
    }

    [Theory]
    [InlineData("https://example.com/x/y.png", ChatItemKind.Image)]
    [InlineData("/Users/me/a.PNG", ChatItemKind.Image)]
    [InlineData("/Users/me/a.pdf", ChatItemKind.File)]
    [InlineData("~/a.pdf", ChatItemKind.File)]
    [InlineData("https://example.com/page", ChatItemKind.Link)]
    public void Given_a_value_When_classifying_Then_it_is_an_image_file_or_link(string value, ChatItemKind kind)
    {
        // Given / When
        var result = ChatItemScanner.KindOf(value);

        // Then
        Assert.Equal(kind, result);
    }

    [Theory]
    [InlineData("/Users/me/a.pdf", "a.pdf")]
    [InlineData("https://example.com/files/b.zip?x=1", "b.zip")]
    [InlineData("https://example.com/", "https://example.com/")]
    [InlineData("C:\\Users\\me\\c.txt", "c.txt")]
    public void Given_a_value_When_labelling_Then_the_last_segment_names_it(string value, string label)
    {
        // Given / When
        var result = ChatItemScanner.LabelOf(value);

        // Then
        Assert.Equal(label, result);
    }

    [Fact]
    public void Given_an_extensionless_path_When_scanning_prose_Then_it_is_not_a_file_unless_explicit()
    {
        // Given
        var prose = Said("I created /Users/me/Makefile today");
        var explicitly = Said("MEDIA:/Users/me/Makefile");

        // When
        var proseItems = Scan(prose);
        var explicitItems = Scan(explicitly);

        // Then
        Assert.Empty(proseItems);
        Assert.Single(explicitItems);
    }
}
