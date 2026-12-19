using System.Globalization;
using Mercury.Core.Chat;
using Mercury.Core.ChatItems;

namespace Mercury.Tests;

public class ChatItemsViewTests
{
    private static readonly DateTimeOffset s_now = new(2026, 12, 19, 15, 0, 0, TimeSpan.Zero);

    private static ChatMessage Assistant(DateTimeOffset? time, params ChatPart[] parts)
    {
        var m = new ChatMessage { Id = Guid.NewGuid().ToString(), Role = ChatRole.Assistant, Timestamp = time };
        m.Parts.AddRange(parts);
        return m;
    }

    private static ChatMessage User(string text)
    {
        var m = new ChatMessage { Id = Guid.NewGuid().ToString(), Role = ChatRole.User };
        m.Parts.Add(new TextPart { Text = text });
        return m;
    }

    private static ToolPart ToolCall(string name, string result) => new() { ToolId = Guid.NewGuid().ToString(), Name = name, Result = result };

    [Fact]
    public void Given_a_transcript_When_building_a_snapshot_Then_files_and_links_come_from_assistant_text_and_tool_results()
    {
        // Given
        var messages = new[]
        {
            User("please make MEDIA:/Users/me/from-user.png"),
            Assistant(s_now, new TextPart { Text = "Done: MEDIA:/Users/me/made.png and https://example.com/docs/guide" }, ToolCall("write_file", "Wrote /Users/me/notes.md")),
        };

        // When
        var snapshot = ChatItemsSnapshot.From(messages, s_now);

        // Then
        Assert.Equal(["made.png", "notes.md"], snapshot.Files.Select(f => f.Label).Order());
        Assert.Equal("https://example.com/docs/guide", Assert.Single(snapshot.Links).Value);
        Assert.Empty(snapshot.Artifacts);
        Assert.Equal(3, snapshot.Total);
    }

    [Fact]
    public void Given_a_notice_and_a_command_note_When_building_a_snapshot_Then_neither_is_read()
    {
        // Given
        var notice = Assistant(s_now, new TextPart { Text = "MEDIA:/Users/me/notice.png" });
        notice.Notice = "A subagent finished";
        var note = Assistant(s_now, new TextPart { Text = "MEDIA:/Users/me/note.png" });
        note.Command = "/usage";

        // When
        var snapshot = ChatItemsSnapshot.From([notice, note], s_now);

        // Then
        Assert.Equal(0, snapshot.Total);
    }

    [Fact]
    public void Given_a_page_in_a_reply_When_building_a_snapshot_Then_it_is_a_library_item()
    {
        // Given
        var page = "<!doctype html><html><head><title>Plan</title></head><body>" + new string('x', 200) + "</body></html>";
        var message = Assistant(s_now, new TextPart { Text = "Here:\n```html\n" + page + "\n```" });

        // When
        var snapshot = ChatItemsSnapshot.From([message], s_now);

        // Then
        Assert.Equal("Plan", Assert.Single(snapshot.Artifacts).Title);
    }

    [Fact]
    public void Given_a_tool_without_a_result_When_building_a_snapshot_Then_it_adds_nothing()
    {
        // Given
        var message = Assistant(s_now, new ToolPart { ToolId = "t1", Name = "write_file" });

        // When
        var snapshot = ChatItemsSnapshot.From([message], s_now);

        // Then
        Assert.Equal(0, snapshot.Total);
    }

    private static ChatItemsSnapshot Many(int artifacts, int files, int links) => new(
        [.. Enumerable.Range(0, artifacts).Select(i => new ChatArtifact($"a{i}", ChatArtifactKind.Code, "py", $"A{i}", s_now, ["x"]))],
        [.. Enumerable.Range(0, files).Select(i => new ChatItem($"/f{i}", ChatItemKind.File, $"/f{i}", $"f{i}", s_now))],
        [.. Enumerable.Range(0, links).Select(i => new ChatItem($"https://e/{i}", ChatItemKind.Link, $"https://e/{i}", $"{i}", s_now))]);

    [Fact]
    public void Given_a_snapshot_When_counting_tabs_Then_each_tab_counts_its_own_kind_and_All_counts_everything()
    {
        // Given
        var snapshot = Many(1, 2, 3);

        // When / Then
        Assert.Equal(1, snapshot.Count(ChatItemsTab.Artifacts));
        Assert.Equal(2, snapshot.Count(ChatItemsTab.Files));
        Assert.Equal(3, snapshot.Count(ChatItemsTab.Web));
        Assert.Equal(6, snapshot.Count(ChatItemsTab.All));
    }

    [Fact]
    public void Given_long_lists_When_planning_All_Then_each_section_shows_three_rows_and_offers_See_all()
    {
        // Given
        var snapshot = Many(5, 3, 1);

        // When
        var sections = ChatItemsPlan.Sections(snapshot, ChatItemsTab.All);

        // Then
        Assert.Equal([ChatItemsTab.Artifacts, ChatItemsTab.Files, ChatItemsTab.Web], sections.Select(s => s.Tab));
        Assert.Equal([3, 3, 1], sections.Select(s => s.Shown));
        Assert.Equal([true, false, false], sections.Select(s => s.SeeAll));
        Assert.Equal(["Library", "Files", "Web"], sections.Select(s => s.Label));
    }

    [Fact]
    public void Given_a_kind_tab_When_planning_Then_only_that_section_shows_all_its_rows()
    {
        // Given
        var snapshot = Many(2, 9, 4);

        // When
        var sections = ChatItemsPlan.Sections(snapshot, ChatItemsTab.Files);

        // Then
        var section = Assert.Single(sections);
        Assert.Equal(9, section.Shown);
        Assert.False(section.SeeAll);
    }

    [Fact]
    public void Given_an_empty_section_When_planning_All_Then_it_is_left_out()
    {
        // Given
        var snapshot = Many(0, 2, 0);

        // When
        var sections = ChatItemsPlan.Sections(snapshot, ChatItemsTab.All);

        // Then
        Assert.Equal(ChatItemsTab.Files, Assert.Single(sections).Tab);
    }

    [Fact]
    public void Given_the_wording_When_reading_it_Then_it_matches_Hermes_desktop()
    {
        // Given / When / Then
        Assert.Equal("Nothing here yet", ChatItemsCopy.EmptyTitle);
        Assert.Equal("Pages, files and links the agent makes or finds in this chat show up here.", ChatItemsCopy.EmptyDescription);
        Assert.Equal("Open a chat to see what it made.", ChatItemsCopy.NoChat);
        Assert.Equal("See all Files", ChatItemsCopy.SeeAll("Files"));
        Assert.Equal("v3", ChatItemsCopy.Version(3));
        Assert.Equal(["Interactive page", "Graphic", "Code"], new[] { ChatArtifactKind.Html, ChatArtifactKind.Svg, ChatArtifactKind.Code }.Select(ChatItemsCopy.Kind));
        Assert.Equal(["All", "Library", "Files", "Web"], new[] { ChatItemsTab.All, ChatItemsTab.Artifacts, ChatItemsTab.Files, ChatItemsTab.Web }.Select(ChatItemsCopy.Tab));
    }

    [Theory]
    [InlineData("/Users/me/a.PNG", ChatItemKind.Image, "PNG")]
    [InlineData("/Users/me/archive.tar.gz", ChatItemKind.File, "gz")]
    [InlineData("/Users/me/Makefile", ChatItemKind.File, "file")]
    [InlineData("https://example.com/x", ChatItemKind.Link, "link")]
    [InlineData("data:image/png;base64,AAAA", ChatItemKind.Image, "png")]
    [InlineData("/Users/me/noext", ChatItemKind.Image, "image")]
    public void Given_an_item_When_tagging_Then_the_tag_is_its_extension_else_its_kind(string value, ChatItemKind kind, string tag)
    {
        // Given
        var item = new ChatItem(value, kind, value, "x", s_now);

        // When
        var result = ChatItemLabels.TypeTag(item);

        // Then
        Assert.Equal(tag, result);
    }

    [Fact]
    public void Given_a_time_When_formatting_Then_it_is_a_day_and_a_clock_without_year()
    {
        // Given
        var time = new DateTimeOffset(new DateTime(2026, 12, 19, 15, 45, 0, DateTimeKind.Local));

        // When
        var text = ChatItemLabels.Time(time, CultureInfo.GetCultureInfo("en-US"));

        // Then
        Assert.Equal("Dec 19, 3:45 PM", text.Replace('\u202f', ' '));
    }

    [Theory]
    [InlineData("https://www.example.com/docs/guide/", "example.com/docs/guide")]
    [InlineData("https://example.com/", "example.com")]
    [InlineData("https://example.com", "example.com")]
    public void Given_an_address_When_shortening_Then_host_and_path_remain(string address, string expected)
    {
        // Given / When
        var result = ChatItemLabels.HostPath(address);

        // Then
        Assert.Equal(expected, result);
    }

    [Theory]
    [InlineData("https://example.com/blog/getting-started-guide", "Getting Started Guide")]
    [InlineData("https://example.com/blog/getting-started-guide.html", "Getting Started Guide")]
    [InlineData("https://example.com/releases/v1.0.1", "v1.0.1")]
    [InlineData("https://github.com/org/README.md", "README.md")]
    [InlineData("https://example.com/post/12345", "Post")]
    [InlineData("https://example.com/", "example.com")]
    [InlineData("https://example.com/a-b", "example.com/a-b")]
    [InlineData("https://example.com/news/quantumcomputing", "Quantumcomputing")]
    [InlineData("https://example.com/story/some-story.a123.html", "Some Story")]
    [InlineData("https://example.com/story/some-story-p1234", "Some Story")]
    [InlineData("https://example.com/pricing-plans/ab1234", "Pricing Plans")]
    [InlineData("https://example.com/guide-page/%E2%9C%93%E2%9C%93%E2%9C%93%E2%9C%93", "Guide Page")]
    public void Given_an_address_When_titling_it_from_its_path_Then_the_last_meaningful_segment_reads_as_a_title(string address, string title)
    {
        // Given / When
        var result = ChatItemLabels.SlugTitle(address);

        // Then
        Assert.Equal(title, result);
    }

    [Fact]
    public void Given_the_pane_state_When_toggled_Then_it_reports_each_change_once()
    {
        // Given
        var state = new ChatItemsPaneState();
        var changes = 0;
        state.Changed += () => changes++;

        // When
        state.Toggle();
        state.SetOpen(true);
        state.Toggle();

        // Then
        Assert.False(state.Open);
        Assert.Equal(2, changes);
    }
}
