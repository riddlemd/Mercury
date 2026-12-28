using Mercury.Core.ChatItems;
using Mercury.Core.Library;

namespace Mercury.Tests;

public class LibraryViewTests
{
    private static readonly DateTimeOffset s_t0 = new(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);

    private static LibraryItem Item(LibraryKind kind, string value, string title, string chatTitle = "Chat", string machine = "studio", string profile = "coder") =>
        new(new LibraryChatKey(machine, profile, "s"), chatTitle, kind, value, title, value, s_t0, null, null);

    private static readonly LibraryItem[] s_items =
    [
        Item(LibraryKind.Artifact, "art1", "Sales dashboard", "Quarterly numbers"),
        Item(LibraryKind.File, "/home/sam/out/report.pdf", "report.pdf", "Quarterly numbers"),
        Item(LibraryKind.File, "/home/sam/out/logo.png", "logo.png", "Brand work", machine: "laptop", profile: "designer"),
        Item(LibraryKind.Link, "https://docs.example.com/guide/setup", "Setup", "Brand work", machine: "laptop", profile: "designer"),
    ];

    [Fact]
    public void Given_items_When_counting_tabs_Then_each_tab_counts_its_kind_and_All_counts_everything()
    {
        // Given / When
        var view = LibraryView.Of(s_items, "", null);

        // Then
        Assert.Equal(4, view.Count(ChatItemsTab.All));
        Assert.Equal(1, view.Count(ChatItemsTab.Artifacts));
        Assert.Equal(2, view.Count(ChatItemsTab.Files));
        Assert.Equal(1, view.Count(ChatItemsTab.Web));
    }

    [Fact]
    public void Given_a_tab_When_listing_Then_only_that_kind_shows_in_order()
    {
        // Given
        var view = LibraryView.Of(s_items, "", null);

        // When
        var files = view.Rows(ChatItemsTab.Files);

        // Then
        Assert.Equal(["report.pdf", "logo.png"], files.Select(i => i.Title));
        Assert.Equal(4, view.Rows(ChatItemsTab.All).Count);
    }

    [Theory]
    [InlineData("dashboard", 1)]
    [InlineData("REPORT", 1)]
    [InlineData("brand", 2)]
    [InlineData("docs.example", 1)]
    [InlineData("out/logo", 1)]
    [InlineData("brand png", 1)]
    [InlineData("  brand   ", 2)]
    [InlineData("nothing like this", 0)]
    public void Given_a_search_When_filtering_Then_every_word_must_match_a_title_path_address_or_chat_title(string query, int expected)
    {
        // Given / When
        var view = LibraryView.Of(s_items, query, null);

        // Then
        Assert.Equal(expected, view.Count(ChatItemsTab.All));
    }

    [Fact]
    public void Given_an_agent_When_filtering_Then_only_its_machines_items_remain_and_counts_follow()
    {
        // Given / When
        var view = LibraryView.Of(s_items, "", new LibraryAgentKey("laptop", "designer"));

        // Then
        Assert.Equal(2, view.Count(ChatItemsTab.All));
        Assert.Equal(1, view.Count(ChatItemsTab.Files));
        Assert.Equal(0, view.Count(ChatItemsTab.Artifacts));
    }

    [Fact]
    public void Given_the_same_profile_on_two_machines_When_filtering_by_one_Then_the_other_is_left_out()
    {
        // Given
        var items = new[] { Item(LibraryKind.File, "/a/x.txt", "x.txt", machine: "studio", profile: "coder"), Item(LibraryKind.File, "/a/y.txt", "y.txt", machine: "laptop", profile: "coder") };

        // When
        var view = LibraryView.Of(items, "", new LibraryAgentKey("laptop", "coder"));

        // Then
        Assert.Equal(["y.txt"], view.Rows(ChatItemsTab.All).Select(i => i.Title));
    }

    [Fact]
    public void Given_a_search_and_an_agent_When_filtering_Then_both_narrow_the_list()
    {
        // Given / When
        var view = LibraryView.Of(s_items, "quarterly", new LibraryAgentKey("laptop", "designer"));

        // Then
        Assert.Equal(0, view.Count(ChatItemsTab.All));
    }

    [Fact]
    public void Given_a_null_query_When_filtering_Then_nothing_is_narrowed()
    {
        // Given / When
        var view = LibraryView.Of(s_items, null, null);

        // Then
        Assert.Equal(4, view.Count(ChatItemsTab.All));
    }

    [Fact]
    public void Given_a_link_When_searching_by_its_host_Then_it_matches_even_with_a_different_slug_title()
    {
        // Given
        var items = new[] { Item(LibraryKind.Link, "https://www.example.org/a/long-article-name", "Long Article Name") };

        // When
        var view = LibraryView.Of(items, "example.org", null);

        // Then
        Assert.Equal(1, view.Count(ChatItemsTab.Web));
    }

    [Fact]
    public void Given_two_agents_on_one_machine_When_filtering_by_one_Then_the_other_is_left_out()
    {
        // Given
        var items = new[] { Item(LibraryKind.File, "/a/x.txt", "x.txt", machine: "studio", profile: "coder"), Item(LibraryKind.File, "/a/y.txt", "y.txt", machine: "studio", profile: "writer") };

        // When
        var view = LibraryView.Of(items, "", new LibraryAgentKey("studio", "writer"));

        // Then
        Assert.Equal(["y.txt"], view.Rows(ChatItemsTab.All).Select(i => i.Title));
    }
}
