using Mercury.Core.Preview;

namespace Mercury.Tests;

public class PreviewPaneStateTests
{
    private static PreviewTarget Page(string name) => new(PreviewKind.Html, $"/w/{name}.html", $"{name}.html", $"/w/{name}.html");

    private static PreviewTarget Url(string url) => new(PreviewKind.Url, url, url, url);

    private static readonly Guid ChatA = Guid.NewGuid(), ChatB = Guid.NewGuid();

    [Fact]
    public void Given_a_collapsed_pane_When_something_is_opened_Then_the_pane_opens_with_that_tab_in_front()
    {
        // Given
        var pane = new PreviewPaneState();
        var changes = 0;
        pane.Changed += () => changes++;

        // When
        var tab = pane.Open(Page("a"), ChatA);

        // Then
        Assert.False(pane.Collapsed);
        Assert.Equal(tab.Id, pane.SelectedFor(ChatA)!.Id);
        Assert.Equal(1, changes);
    }

    [Fact]
    public void Given_a_file_open_in_a_chat_When_it_is_opened_again_Then_the_same_tab_is_fronted_and_reloaded()
    {
        // Given
        var pane = new PreviewPaneState();
        var first = pane.Open(Page("a"), ChatA);
        pane.Open(Page("b"), ChatA);

        // When
        var again = pane.Open(Page("a"), ChatA);

        // Then
        Assert.Equal(first.Id, again.Id);
        Assert.Equal(2, pane.Tabs.Count);
        Assert.Equal(first.Id, pane.SelectedFor(ChatA)!.Id);
        Assert.Equal(first.Revision + 1, pane.Find(first.Id)!.Revision);
    }

    [Fact]
    public void Given_the_same_file_in_two_chats_When_each_opens_it_Then_each_has_its_own_tab()
    {
        // Given
        var pane = new PreviewPaneState();

        // When
        var a = pane.Open(Page("a"), ChatA);
        var b = pane.Open(Page("a"), ChatB);

        // Then
        Assert.NotEqual(a.Id, b.Id);
        Assert.Equal([a.Id], pane.VisibleTo(ChatA).Select(t => t.Id));
        Assert.Equal([b.Id], pane.VisibleTo(ChatB).Select(t => t.Id));
    }

    [Fact]
    public void Given_the_same_path_on_two_machines_When_both_are_opened_Then_they_are_two_tabs()
    {
        // Given
        var pane = new PreviewPaneState();

        // When
        var here = pane.Open(Page("a"), ChatA, PreviewOrigin.Local);
        var there = pane.Open(Page("a"), ChatA, new PreviewOrigin("studio", "default", "s1", null));

        // Then
        Assert.NotEqual(here.Id, there.Id);
    }

    [Fact]
    public void Given_a_page_tab_in_front_When_another_address_is_opened_Then_that_tab_navigates_instead_of_a_new_one_opening()
    {
        // Given
        var pane = new PreviewPaneState();
        var first = pane.Open(Url("https://a.dev/"), ChatA);

        // When
        var next = pane.Open(Url("https://b.dev/"), ChatA);

        // Then
        Assert.Equal(first.Id, next.Id);
        Assert.Single(pane.Tabs);
        Assert.Equal("https://b.dev/", pane.Find(first.Id)!.Target.Location);
    }

    [Fact]
    public void Given_a_file_tab_in_front_When_an_address_is_opened_Then_a_new_page_tab_opens_beside_it()
    {
        // Given
        var pane = new PreviewPaneState();
        pane.Open(Page("a"), ChatA);

        // When
        pane.Open(Url("https://a.dev/"), ChatA);

        // Then
        Assert.Equal(2, pane.Tabs.Count);
    }

    [Fact]
    public void Given_tabs_opened_in_two_chats_When_each_chat_is_in_front_Then_only_its_tabs_and_pinned_ones_show()
    {
        // Given
        var pane = new PreviewPaneState();
        var a = pane.Open(Page("a"), ChatA);
        var b = pane.Open(Page("b"), ChatB);
        var c = pane.Open(Page("c"), ChatB);

        // When
        pane.SetPinned(c.Id, true);

        // Then
        Assert.Equal([a.Id, c.Id], pane.VisibleTo(ChatA).Select(t => t.Id));
        Assert.Equal([b.Id, c.Id], pane.VisibleTo(ChatB).Select(t => t.Id));
    }

    [Fact]
    public void Given_a_pinned_tab_When_unpinned_Then_it_shows_only_where_it_was_opened()
    {
        // Given
        var pane = new PreviewPaneState();
        var a = pane.Open(Page("a"), ChatA);
        pane.SetPinned(a.Id, true);

        // When
        pane.SetPinned(a.Id, false);

        // Then
        Assert.Empty(pane.VisibleTo(ChatB));
        Assert.Single(pane.VisibleTo(ChatA));
    }

    [Fact]
    public void Given_two_chats_with_tabs_When_switching_between_them_Then_each_remembers_the_tab_it_had_in_front()
    {
        // Given
        var pane = new PreviewPaneState();
        pane.Open(Page("a1"), ChatA);
        var a2 = pane.Open(Page("a2"), ChatA);
        var b1 = pane.Open(Page("b1"), ChatB);
        pane.Open(Page("b2"), ChatB);

        // When
        pane.Select(b1.Id, ChatB);

        // Then
        Assert.Equal(a2.Id, pane.SelectedFor(ChatA)!.Id);
        Assert.Equal(b1.Id, pane.SelectedFor(ChatB)!.Id);
    }

    [Fact]
    public void Given_a_tab_of_another_chat_When_selected_from_this_one_Then_nothing_changes()
    {
        // Given
        var pane = new PreviewPaneState();
        var a = pane.Open(Page("a"), ChatA);
        var b = pane.Open(Page("b"), ChatB);
        var changes = 0;
        pane.Changed += () => changes++;

        // When
        pane.Select(b.Id, ChatA);

        // Then
        Assert.Equal(a.Id, pane.SelectedFor(ChatA)!.Id);
        Assert.Equal(0, changes);
    }

    [Fact]
    public void Given_the_front_tab_in_the_middle_When_closed_Then_its_right_neighbour_comes_forward()
    {
        // Given
        var pane = new PreviewPaneState();
        var a = pane.Open(Page("a"), ChatA);
        var b = pane.Open(Page("b"), ChatA);
        var c = pane.Open(Page("c"), ChatA);
        pane.Select(b.Id, ChatA);

        // When
        pane.Close(b.Id);

        // Then
        Assert.Equal(c.Id, pane.SelectedFor(ChatA)!.Id);
        Assert.Equal([a.Id, c.Id], pane.Tabs.Select(t => t.Id));
    }

    [Fact]
    public void Given_the_last_tab_in_front_When_closed_Then_its_left_neighbour_comes_forward()
    {
        // Given
        var pane = new PreviewPaneState();
        var a = pane.Open(Page("a"), ChatA);
        var b = pane.Open(Page("b"), ChatA);

        // When
        pane.Close(b.Id);

        // Then
        Assert.Equal(a.Id, pane.SelectedFor(ChatA)!.Id);
        Assert.False(pane.Collapsed);
    }

    [Fact]
    public void Given_a_background_tab_When_closed_Then_the_front_tab_stays_in_front()
    {
        // Given
        var pane = new PreviewPaneState();
        var a = pane.Open(Page("a"), ChatA);
        var b = pane.Open(Page("b"), ChatA);

        // When
        pane.Close(a.Id);

        // Then
        Assert.Equal(b.Id, pane.SelectedFor(ChatA)!.Id);
    }

    [Fact]
    public void Given_the_last_tab_of_a_chat_When_closed_Then_the_pane_folds_away()
    {
        // Given
        var pane = new PreviewPaneState();
        var a = pane.Open(Page("a"), ChatA);

        // When
        pane.Close(a.Id);

        // Then
        Assert.True(pane.Collapsed);
        Assert.Empty(pane.Tabs);
    }

    [Fact]
    public void Given_another_chat_still_has_tabs_When_this_chat_s_last_tab_closes_Then_the_pane_still_folds_for_this_chat()
    {
        // Given
        var pane = new PreviewPaneState();
        var a = pane.Open(Page("a"), ChatA);
        pane.Open(Page("b"), ChatB);

        // When
        pane.Close(a.Id);

        // Then
        Assert.True(pane.Collapsed);
        Assert.Single(pane.Tabs);
    }

    [Fact]
    public void Given_a_chat_that_opened_tabs_When_its_tab_closes_Then_its_unpinned_tabs_go_and_pinned_ones_stay()
    {
        // Given
        var pane = new PreviewPaneState();
        pane.Open(Page("a"), ChatA);
        var kept = pane.Open(Page("keep"), ChatA);
        pane.SetPinned(kept.Id, true);

        // When
        pane.OwnerClosed(ChatA);

        // Then
        Assert.Equal([kept.Id], pane.Tabs.Select(t => t.Id));
    }

    [Fact]
    public void Given_the_agent_closes_with_no_address_When_applied_Then_every_tab_shown_with_that_chat_closes_and_other_chats_keep_theirs()
    {
        // Given
        var pane = new PreviewPaneState();
        pane.Open(Page("a"), ChatA);
        pane.Open(Url("https://x.dev/"), ChatA);
        var other = pane.Open(Page("b"), ChatB);

        // When
        var closed = pane.CloseAgent(ChatA, []);

        // Then
        Assert.Equal(2, closed);
        Assert.Equal([other.Id], pane.Tabs.Select(t => t.Id));
    }

    [Fact]
    public void Given_the_agent_closes_one_address_When_applied_Then_only_the_tab_showing_it_closes_matched_by_location_or_source_ignoring_a_trailing_slash()
    {
        // Given
        var pane = new PreviewPaneState();
        pane.Open(new PreviewTarget(PreviewKind.Html, "/w/a.html", "a.html", "a.html"), ChatA);
        var site = pane.Open(Url("https://x.dev/docs/"), ChatA);

        // When
        var byLocation = pane.CloseAgent(ChatA, ["https://x.dev/docs"]);
        var bySource = pane.CloseAgent(ChatA, ["a.html"]);
        var none = pane.CloseAgent(ChatA, ["nothing"]);

        // Then
        Assert.Equal(1, byLocation);
        Assert.Equal(1, bySource);
        Assert.Equal(0, none);
        Assert.Null(pane.Find(site.Id));
    }

    [Fact]
    public void Given_a_tab_When_reloaded_Then_its_revision_moves_and_a_missing_mark_clears()
    {
        // Given
        var pane = new PreviewPaneState();
        var tab = pane.Open(Page("a"), ChatA);
        pane.SetMissing(tab.Id, true);

        // When
        pane.Reload(tab.Id);

        // Then
        var after = pane.Find(tab.Id)!;
        Assert.False(after.Missing);
        Assert.Equal(tab.Revision + 2, after.Revision);
    }

    [Fact]
    public void Given_a_tab_marked_missing_When_marked_again_Then_nothing_reloads_twice()
    {
        // Given
        var pane = new PreviewPaneState();
        var tab = pane.Open(Page("a"), ChatA);
        pane.SetMissing(tab.Id, true);
        var changes = 0;
        pane.Changed += () => changes++;

        // When
        pane.SetMissing(tab.Id, true);

        // Then
        Assert.Equal(0, changes);
    }

    [Fact]
    public void Given_a_width_out_of_range_When_set_Then_it_is_held_to_the_limits_and_double_click_resets_it()
    {
        // Given
        var pane = new PreviewPaneState();

        // When / Then
        pane.SetWidth(50);
        Assert.Equal(PreviewPaneState.MinWidth, pane.Width);
        pane.SetWidth(5000);
        Assert.Equal(PreviewPaneState.MaxWidth, pane.Width);
        pane.ResetWidth();
        Assert.Equal(PreviewPaneState.DefaultWidth, pane.Width);
        Assert.Equal(PreviewPaneState.MaxWidth, new PreviewPaneState(9999).Width);
    }

    [Fact]
    public void Given_the_pane_When_toggled_Then_it_opens_and_folds_and_reports_each_change_once()
    {
        // Given
        var pane = new PreviewPaneState();
        var changes = 0;
        pane.Changed += () => changes++;

        // When
        pane.Toggle();
        pane.SetCollapsed(false);
        pane.Toggle();

        // Then
        Assert.True(pane.Collapsed);
        Assert.Equal(2, changes);
    }

    [Fact]
    public void Given_the_agent_closes_the_address_of_a_page_it_opened_by_name_When_applied_Then_the_tab_closes_but_a_different_path_does_not()
    {
        // Given
        var pane = new PreviewPaneState();
        pane.Open(new PreviewTarget(PreviewKind.Html, "/w/a.html", "a.html", "a.html"), ChatA);

        // When
        var other = pane.CloseAgent(ChatA, ["/w/other.html"]);
        var bySource = pane.CloseAgent(ChatA, ["a.html"]);

        // Then
        Assert.Equal(0, other);
        Assert.Equal(1, bySource);
    }

    [Fact]
    public void Given_a_pinned_tab_When_another_chat_opens_the_same_file_from_elsewhere_Then_the_pin_keeps_its_own_origin()
    {
        // Given
        var pane = new PreviewPaneState();
        var pinned = pane.Open(Page("a"), ChatA, PreviewOrigin.Local);
        pane.SetPinned(pinned.Id, true);

        // When
        var again = pane.Open(Page("a"), ChatB, PreviewOrigin.Local with { Profile = "work" });

        // Then
        Assert.Equal(pinned.Id, again.Id);
        Assert.Equal("default", pane.Find(pinned.Id)!.Origin.Profile);
    }

    [Fact]
    public void Given_a_chat_that_never_picked_a_tab_When_asked_Then_the_first_shows_and_a_chat_with_none_shows_nothing()
    {
        // Given
        var pane = new PreviewPaneState();
        var first = pane.Open(Page("a"), ChatA);
        pane.Open(Page("b"), ChatA);
        var third = pane.Open(Page("c"), ChatA);
        pane.Close(third.Id);
        pane.Select(first.Id, ChatA);
        pane.Close(pane.Tabs[1].Id);
        pane.Open(Page("d"), ChatB);
        pane.Close(pane.Tabs.Single(t => t.Owner == ChatB).Id);

        // When / Then
        Assert.Equal(first.Id, pane.SelectedFor(ChatA)!.Id);
        Assert.Null(pane.SelectedFor(ChatB));
    }

    [Fact]
    public void Given_a_chat_whose_remembered_tab_was_closed_elsewhere_When_asked_Then_its_first_tab_shows()
    {
        // Given
        var pane = new PreviewPaneState();
        var first = pane.Open(Page("a"), ChatA);
        var second = pane.Open(Page("b"), ChatA);
        pane.Open(Page("c"), ChatA);
        pane.Select(second.Id, ChatA);
        pane.Close(second.Id);
        pane.Select(first.Id, ChatA);
        pane.Close(first.Id);

        // When / Then
        Assert.Equal(pane.Tabs.First(t => t.Owner == ChatA).Id, pane.SelectedFor(ChatA)!.Id);
    }

    [Fact]
    public void Given_two_pinned_tabs_When_a_chat_that_opened_nothing_comes_to_the_front_Then_the_first_pinned_tab_shows()
    {
        // Given
        var pane = new PreviewPaneState();
        var a = pane.Open(Page("a"), ChatA);
        var b = pane.Open(Page("b"), ChatA);
        pane.SetPinned(a.Id, true);
        pane.SetPinned(b.Id, true);

        // When / Then
        Assert.Equal(a.Id, pane.SelectedFor(ChatB)!.Id);
    }
}
