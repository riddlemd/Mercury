using Mercury.Core.Preview;

namespace Mercury.Tests;

public class OverviewTabStateTests
{
    private static PreviewTarget Page(string name) => new(PreviewKind.Html, $"/w/{name}.html", $"{name}.html", $"/w/{name}.html");

    private static readonly Guid ChatA = Guid.NewGuid(), ChatB = Guid.NewGuid();

    [Fact]
    public void Given_a_new_chat_When_asked_Then_its_overview_starts_closed()
    {
        // Given
        var pane = new PreviewPaneState();

        // When / Then
        Assert.False(pane.OverviewOpen(ChatA));
        Assert.Empty(pane.StripFor(ChatA));
    }

    [Fact]
    public void Given_a_collapsed_pane_When_the_overview_button_is_pressed_Then_the_pane_opens_with_overview_in_front_and_the_items_are_asked_for()
    {
        // Given
        var pane = new PreviewPaneState();
        var reveals = pane.ItemsRevealCount;

        // When
        var result = pane.ToggleOverview(ChatA);

        // Then
        Assert.Equal(OverviewToggle.Opened, result);
        Assert.False(pane.Collapsed);
        Assert.True(pane.OverviewFront(ChatA));
        Assert.Equal([PreviewPaneState.OverviewId], pane.StripFor(ChatA));
        Assert.Equal(reveals + 1, pane.ItemsRevealCount);
    }

    [Fact]
    public void Given_preview_tabs_When_overview_opens_Then_it_sits_first_in_the_strip_whatever_opened_first()
    {
        // Given
        var pane = new PreviewPaneState();
        var a = pane.Open(Page("a"), ChatA);
        var b = pane.Open(Page("b"), ChatA);

        // When
        pane.ToggleOverview(ChatA);

        // Then
        Assert.Equal([PreviewPaneState.OverviewId, a.Id, b.Id], pane.StripFor(ChatA));
        Assert.Null(pane.SelectedFor(ChatA));
    }

    [Fact]
    public void Given_overview_in_front_When_a_file_is_opened_Then_it_opens_beside_overview_and_comes_to_the_front()
    {
        // Given
        var pane = new PreviewPaneState();
        pane.ToggleOverview(ChatA);

        // When
        var tab = pane.Open(Page("a"), ChatA);

        // Then
        Assert.Equal([PreviewPaneState.OverviewId, tab.Id], pane.StripFor(ChatA));
        Assert.False(pane.OverviewFront(ChatA));
        Assert.Equal(tab.Id, pane.SelectedFor(ChatA)!.Id);
    }

    [Fact]
    public void Given_overview_open_behind_a_tab_When_the_button_is_pressed_Then_overview_is_fronted_and_stays_open()
    {
        // Given
        var pane = new PreviewPaneState();
        pane.ToggleOverview(ChatA);
        pane.Open(Page("a"), ChatA);
        var reveals = pane.ItemsRevealCount;

        // When
        var result = pane.ToggleOverview(ChatA);

        // Then
        Assert.Equal(OverviewToggle.Fronted, result);
        Assert.True(pane.OverviewFront(ChatA));
        Assert.Equal(reveals + 1, pane.ItemsRevealCount);
    }

    [Fact]
    public void Given_overview_in_front_with_other_tabs_When_the_button_is_pressed_Then_overview_closes_and_the_tabs_stay()
    {
        // Given
        var pane = new PreviewPaneState();
        var tab = pane.Open(Page("a"), ChatA);
        pane.ToggleOverview(ChatA);

        // When
        var result = pane.ToggleOverview(ChatA);

        // Then
        Assert.Equal(OverviewToggle.Closed, result);
        Assert.False(pane.OverviewOpen(ChatA));
        Assert.False(pane.Collapsed);
        Assert.Equal(tab.Id, pane.SelectedFor(ChatA)!.Id);
    }

    [Fact]
    public void Given_overview_as_the_only_tab_When_the_button_is_pressed_again_Then_the_pane_hides()
    {
        // Given
        var pane = new PreviewPaneState();
        pane.ToggleOverview(ChatA);

        // When
        pane.ToggleOverview(ChatA);

        // Then
        Assert.True(pane.Collapsed);
        Assert.Empty(pane.StripFor(ChatA));
    }

    [Fact]
    public void Given_overview_and_one_page_When_the_page_closes_Then_overview_comes_to_the_front_and_the_pane_stays()
    {
        // Given
        var pane = new PreviewPaneState();
        pane.ToggleOverview(ChatA);
        var tab = pane.Open(Page("a"), ChatA);

        // When
        pane.Close(tab.Id);

        // Then
        Assert.True(pane.OverviewFront(ChatA));
        Assert.False(pane.Collapsed);
    }

    [Fact]
    public void Given_a_chat_whose_overview_is_open_When_another_chat_is_in_front_Then_the_other_chat_has_none()
    {
        // Given
        var pane = new PreviewPaneState();
        pane.ToggleOverview(ChatA);

        // When / Then
        Assert.False(pane.OverviewOpen(ChatB));
        Assert.Empty(pane.StripFor(ChatB));
        Assert.True(pane.OverviewOpen(ChatA));
    }

    [Fact]
    public void Given_overview_open_for_a_chat_When_the_chat_closes_Then_its_overview_is_forgotten()
    {
        // Given
        var pane = new PreviewPaneState();
        pane.ToggleOverview(ChatA);

        // When
        pane.OwnerClosed(ChatA);

        // Then
        Assert.False(pane.OverviewOpen(ChatA));
    }

    [Fact]
    public void Given_overview_in_front_When_it_is_picked_from_another_tab_Then_selecting_it_fronts_it_without_a_pointless_change()
    {
        // Given
        var pane = new PreviewPaneState();
        pane.ToggleOverview(ChatA);
        var tab = pane.Open(Page("a"), ChatA);
        var changes = 0;
        pane.Changed += () => changes++;

        // When
        pane.Select(PreviewPaneState.OverviewId, ChatA);
        pane.Select(PreviewPaneState.OverviewId, ChatA);
        pane.Select(tab.Id, ChatA);

        // Then
        Assert.Equal(2, changes);
        Assert.Equal(tab.Id, pane.SelectedFor(ChatA)!.Id);
    }

    [Fact]
    public void Given_no_overview_When_it_is_selected_or_closed_Then_nothing_changes()
    {
        // Given
        var pane = new PreviewPaneState();
        var tab = pane.Open(Page("a"), ChatA);
        var changes = 0;
        pane.Changed += () => changes++;

        // When
        pane.Select(PreviewPaneState.OverviewId, ChatA);
        pane.CloseOverview(ChatA);

        // Then
        Assert.Equal(0, changes);
        Assert.Equal(tab.Id, pane.SelectedFor(ChatA)!.Id);
    }

    [Fact]
    public void Given_an_open_overview_When_the_agent_closes_every_preview_Then_overview_stays()
    {
        // Given
        var pane = new PreviewPaneState();
        pane.ToggleOverview(ChatA);
        pane.Open(Page("a"), ChatA);

        // When
        pane.CloseAgent(ChatA, []);

        // Then
        Assert.True(pane.OverviewOpen(ChatA));
        Assert.False(pane.Collapsed);
    }

    [Fact]
    public void Given_no_chat_When_overview_is_toggled_Then_it_works_for_the_no_chat_slot()
    {
        // Given
        var pane = new PreviewPaneState();

        // When
        pane.ToggleOverview(null);

        // Then
        Assert.True(pane.OverviewFront(null));
        Assert.False(pane.OverviewOpen(ChatA));
    }

    [Fact]
    public void Given_overview_in_front_but_the_pane_hidden_When_the_button_is_pressed_Then_the_pane_shows_again_and_overview_stays()
    {
        // Given
        var pane = new PreviewPaneState();
        pane.ToggleOverview(ChatA);
        pane.SetCollapsed(true);

        // When
        var result = pane.ToggleOverview(ChatA);

        // Then
        Assert.Equal(OverviewToggle.Fronted, result);
        Assert.False(pane.Collapsed);
        Assert.True(pane.OverviewOpen(ChatA));
    }
}
