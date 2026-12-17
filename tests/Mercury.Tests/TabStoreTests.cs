using Mercury.Core.Tabs;

namespace Mercury.Tests;

public class TabStoreTests
{
    private static readonly SessionRef A = new("default", "a");
    private static readonly SessionRef B = new("default", "b");
    private static readonly SessionRef C = new("work", "c");

    private static TabStore With(params SessionRef[] sessions)
    {
        var store = new TabStore();
        foreach (var s in sessions) store.OpenSession(s, s.SessionId);
        return store;
    }

    private static string[] Order(TabStore store) => [.. store.Tabs.Select(t => t.Session?.SessionId ?? "new")];

    [Fact]
    public void Given_a_session_already_open_When_opening_it_again_Then_its_tab_is_focused_and_no_duplicate_appears()
    {
        // Given
        var store = With(A, B);

        // When
        var tab = store.OpenSession(A, "a again");

        // Then
        Assert.Equal(["a", "b"], Order(store));
        Assert.Equal(tab.Id, store.ActiveId);
        Assert.Equal("a", tab.Title);
    }

    [Fact]
    public void Given_a_middle_tab_is_active_When_opening_a_session_Then_it_opens_right_of_the_active_tab_and_activates()
    {
        // Given
        var store = With(A, B);
        store.Activate(store.FindBySession(A)!.Id);

        // When
        var tab = store.OpenSession(C, "c");

        // Then
        Assert.Equal(["a", "c", "b"], Order(store));
        Assert.Equal(tab.Id, store.ActiveId);
    }

    [Fact]
    public void Given_the_active_tab_has_a_right_neighbour_When_closing_it_Then_the_right_neighbour_activates()
    {
        // Given
        var store = With(A, B, C);
        store.Activate(store.FindBySession(B)!.Id);

        // When
        store.Close(store.FindBySession(B)!.Id);

        // Then
        Assert.Equal(["a", "c"], Order(store));
        Assert.Equal(store.FindBySession(C)!.Id, store.ActiveId);
    }

    [Fact]
    public void Given_the_active_tab_is_last_When_closing_it_Then_its_left_neighbour_activates()
    {
        // Given
        var store = With(A, B, C);

        // When
        store.Close(store.FindBySession(C)!.Id);

        // Then
        Assert.Equal(store.FindBySession(B)!.Id, store.ActiveId);
    }

    [Fact]
    public void Given_an_inactive_tab_When_closing_it_Then_the_active_tab_stays_active()
    {
        // Given
        var store = With(A, B, C);
        var active = store.ActiveId;

        // When
        store.Close(store.FindBySession(A)!.Id);

        // Then
        Assert.Equal(active, store.ActiveId);
        Assert.Equal(["b", "c"], Order(store));
    }

    [Fact]
    public void Given_one_tab_When_closing_it_Then_no_tab_is_active()
    {
        // Given
        var store = With(A);

        // When
        store.Close(store.FindBySession(A)!.Id);

        // Then
        Assert.Empty(store.Tabs);
        Assert.Null(store.ActiveId);
    }

    [Fact]
    public void Given_a_closed_tab_When_reopening_Then_it_returns_at_its_old_position_with_its_draft()
    {
        // Given
        var store = With(A, B, C);
        var b = store.FindBySession(B)!;
        store.SetDraft(b.Id, "half typed");
        store.Close(b.Id);

        // When
        var reopened = store.ReopenClosed();

        // Then
        Assert.Equal(["a", "b", "c"], Order(store));
        Assert.Equal(("half typed", reopened!.Id), (reopened.Draft, store.ActiveId!.Value));
    }

    [Fact]
    public void Given_a_closed_session_reopened_from_the_panel_When_reopening_closed_Then_the_open_tab_is_focused_not_duplicated()
    {
        // Given
        var store = With(A, B);
        store.Close(store.FindBySession(A)!.Id);
        var fromPanel = store.OpenSession(A, "a");
        store.Activate(store.FindBySession(B)!.Id);

        // When
        store.ReopenClosed();

        // Then
        Assert.Equal(2, store.Tabs.Count);
        Assert.Equal(fromPanel.Id, store.ActiveId);
    }

    [Fact]
    public void Given_nothing_was_closed_When_reopening_Then_nothing_happens()
    {
        // Given
        var store = With(A);

        // When
        var reopened = store.ReopenClosed();

        // Then
        Assert.Null(reopened);
        Assert.Single(store.Tabs);
    }

    [Fact]
    public void Given_a_new_chat_tab_When_its_first_prompt_mints_a_session_Then_the_same_tab_holds_the_session()
    {
        // Given
        var store = new TabStore();
        var tab = store.NewChat("default");

        // When
        store.BindSession(tab.Id, A);

        // Then
        Assert.Equal(tab.Id, store.FindBySession(A)!.Id);
        Assert.Single(store.Tabs);
    }

    [Fact]
    public void Given_the_minted_session_is_already_open_elsewhere_When_binding_Then_the_duplicate_closes_and_this_tab_stays_active()
    {
        // Given
        var store = new TabStore();
        var fresh = store.NewChat("default");
        store.OpenSession(A, "a");

        // When
        store.BindSession(fresh.Id, A);

        // Then
        Assert.Equal([fresh.Id], store.Tabs.Select(t => t.Id));
        Assert.Equal(fresh.Id, store.ActiveId);
    }

    [Fact]
    public void Given_several_tabs_When_closing_others_Then_only_the_kept_tab_remains_active()
    {
        // Given
        var store = With(A, B, C);
        var b = store.FindBySession(B)!.Id;

        // When
        store.CloseOthers(b);

        // Then
        Assert.Equal(["b"], Order(store));
        Assert.Equal(b, store.ActiveId);
    }

    [Fact]
    public void Given_the_active_tab_is_right_of_the_target_When_closing_to_the_right_Then_the_target_activates()
    {
        // Given
        var store = With(A, B, C);
        var a = store.FindBySession(A)!.Id;

        // When
        store.CloseToTheRight(a);

        // Then
        Assert.Equal(["a"], Order(store));
        Assert.Equal(a, store.ActiveId);
    }

    [Fact]
    public void Given_the_active_tab_is_left_of_the_target_When_closing_to_the_right_Then_the_active_tab_is_kept()
    {
        // Given
        var store = With(A, B, C);
        var a = store.FindBySession(A)!.Id;
        store.Activate(a);

        // When
        store.CloseToTheRight(store.FindBySession(B)!.Id);

        // Then
        Assert.Equal(["a", "b"], Order(store));
        Assert.Equal(a, store.ActiveId);
    }

    [Fact]
    public void Given_three_tabs_When_closing_all_Then_none_is_left_and_reopen_brings_them_back_leftmost_first()
    {
        // Given
        var store = With(A, B, C);
        var changes = 0;
        store.Changed += () => changes++;

        // When
        store.CloseAll();

        // Then
        Assert.Empty(store.Tabs);
        Assert.Null(store.ActiveId);
        Assert.Equal(1, changes);
        store.ReopenClosed();
        store.ReopenClosed();
        store.ReopenClosed();
        Assert.Equal(["a", "b", "c"], Order(store));
    }

    [Fact]
    public void Given_no_tabs_When_closing_all_Then_nothing_changes()
    {
        // Given
        var store = new TabStore();
        var changes = 0;
        store.Changed += () => changes++;

        // When
        store.CloseAll();

        // Then
        Assert.Equal(0, changes);
    }

    [Fact]
    public void Given_an_archived_chat_with_an_unsent_message_When_retired_Then_a_new_chat_takes_its_place_with_the_message_and_a_notice()
    {
        // Given
        var store = With(A, B, C);
        var b = store.FindBySession(B)!.Id;
        store.Activate(b);
        store.SetDraft(b, "half written");

        // When
        var kept = store.RetireSession(B);

        // Then
        Assert.NotNull(kept);
        Assert.Equal((null, "New chat", "half written", "half written", "default", "local"),
            (kept!.Session, kept.Title, kept.Draft, kept.RestoredDraft, kept.Profile, kept.Gateway));
        Assert.Equal(["a", null, "c"], store.Tabs.Select(t => t.Session?.SessionId));
        Assert.Equal(kept.Id, store.ActiveId);
        Assert.Null(store.FindBySession(B));
    }

    [Fact]
    public void Given_a_background_chat_with_a_blank_draft_When_retired_Then_its_tab_just_closes_and_focus_stays()
    {
        // Given
        var store = With(A, B);
        var a = store.FindBySession(A)!.Id;
        store.Activate(a);
        store.SetDraft(store.FindBySession(B)!.Id, "   ");

        // When
        var kept = store.RetireSession(B);

        // Then
        Assert.Null(kept);
        Assert.Equal(["a"], Order(store));
        Assert.Equal(a, store.ActiveId);
    }

    [Fact]
    public void Given_a_restored_message_When_undone_unchanged_or_after_an_edit_Then_only_the_unchanged_one_empties()
    {
        // Given
        var store = With(A, B);
        store.SetDraft(store.FindBySession(A)!.Id, "msg");
        var kept = store.RetireSession(A)!;
        store.SetDraft(store.FindBySession(B)!.Id, "other");
        var other = store.RetireSession(B)!;

        // When
        var emptied = store.UndoRestoredDraft(kept.Id, "msg");
        var edited = store.UndoRestoredDraft(other.Id, "other, edited");
        var again = store.UndoRestoredDraft(kept.Id, "");

        // Then
        Assert.True(emptied);
        Assert.Equal(("", (string?)null), (store.Find(kept.Id)!.Draft, store.Find(kept.Id)!.RestoredDraft));
        Assert.False(edited);
        Assert.Equal(("other", (string?)null), (store.Find(other.Id)!.Draft, store.Find(other.Id)!.RestoredDraft));
        Assert.False(again);
    }

    [Fact]
    public void Given_a_restored_message_When_dismissed_or_emptied_Then_the_notice_goes_and_typing_keeps_it()
    {
        // Given
        var store = With(A, B);
        store.SetDraft(store.FindBySession(A)!.Id, "one");
        var first = store.RetireSession(A)!;
        store.SetDraft(store.FindBySession(B)!.Id, "two");
        var second = store.RetireSession(B)!;

        // When
        store.SetDraft(first.Id, "one more");
        var afterTyping = store.Find(first.Id)!.RestoredDraft;
        store.SetDraft(first.Id, " ");
        store.DismissRestoredDraft(second.Id);

        // Then
        Assert.Equal("one", afterTyping);
        Assert.Null(store.Find(first.Id)!.RestoredDraft);
        Assert.Equal(("two", (string?)null), (store.Find(second.Id)!.Draft, store.Find(second.Id)!.RestoredDraft));
    }

    [Theory]
    [InlineData(0, new[] { "c", "a", "b" })]
    [InlineData(1, new[] { "a", "c", "b" })]
    [InlineData(99, new[] { "a", "b", "c" })]
    [InlineData(-5, new[] { "c", "a", "b" })]
    public void Given_three_tabs_When_moving_the_last_Then_it_lands_at_the_clamped_index(int index, string[] expected)
    {
        // Given
        var store = With(A, B, C);

        // When
        store.Move(store.FindBySession(C)!.Id, index);

        // Then
        Assert.Equal(expected, Order(store));
    }

    [Theory]
    [InlineData(1, "a")]
    [InlineData(-1, "b")]
    public void Given_the_last_tab_is_active_When_stepping_Then_it_wraps_around(int step, string expected)
    {
        // Given
        var store = With(A, B, C);

        // When
        store.ActivateRelative(step);

        // Then
        Assert.Equal(expected, store.Active!.Session!.SessionId);
    }

    [Theory]
    [InlineData(1, "a")]
    [InlineData(2, "b")]
    [InlineData(9, "c")]
    public void Given_three_tabs_When_picking_by_number_Then_nine_means_the_last(int number, string expected)
    {
        // Given
        var store = With(A, B, C);
        store.Activate(store.FindBySession(B)!.Id);

        // When
        store.ActivateNumber(number);

        // Then
        Assert.Equal(expected, store.Active!.Session!.SessionId);
    }

    [Fact]
    public void Given_three_tabs_When_picking_a_number_past_the_end_Then_the_active_tab_is_kept()
    {
        // Given
        var store = With(A, B, C);
        store.Activate(store.FindBySession(B)!.Id);

        // When
        store.ActivateNumber(5);

        // Then
        Assert.Equal("b", store.Active!.Session!.SessionId);
    }

    [Fact]
    public void Given_two_tabs_with_drafts_When_editing_one_Then_the_other_keeps_its_draft()
    {
        // Given
        var store = With(A, B);
        store.SetDraft(store.FindBySession(A)!.Id, "for a");

        // When
        store.SetDraft(store.FindBySession(B)!.Id, "for b");

        // Then
        Assert.Equal(("for a", "for b"), (store.FindBySession(A)!.Draft, store.FindBySession(B)!.Draft));
    }

    [Fact]
    public void Given_an_unchanged_draft_When_setting_it_again_Then_no_change_is_raised()
    {
        // Given
        var store = With(A);
        var id = store.FindBySession(A)!.Id;
        store.SetDraft(id, "x");
        var raised = 0;
        store.Changed += () => raised++;

        // When
        store.SetDraft(id, "x");

        // Then
        Assert.Equal(0, raised);
    }

    [Fact]
    public void Given_a_session_open_in_a_tab_When_the_panel_learns_its_title_Then_the_tab_is_renamed()
    {
        // Given
        var store = With(A);

        // When
        store.SetTitle(A, "Renamed");

        // Then
        Assert.Equal("Renamed", store.FindBySession(A)!.Title);
    }

    [Fact]
    public void Given_a_snapshot_with_a_duplicate_session_and_stale_active_id_When_restoring_Then_duplicates_drop_and_the_first_tab_activates()
    {
        // Given
        var first = new ChatTab(Guid.NewGuid(), "default", A, "a", "draft");
        var dup = new ChatTab(Guid.NewGuid(), "default", A, "a2", "");
        var fresh = new ChatTab(Guid.NewGuid(), "default", null, "New chat", "");
        var store = new TabStore();

        // When
        store.Restore(new TabSnapshot([first, dup, fresh], Guid.NewGuid()));

        // Then
        Assert.Equal([first.Id, fresh.Id], store.Tabs.Select(t => t.Id));
        Assert.Equal(first.Id, store.ActiveId);
    }

    [Fact]
    public void Given_two_new_chats_When_opening_them_Then_both_tabs_exist_since_they_have_no_session_yet()
    {
        // Given
        var store = new TabStore();

        // When
        store.NewChat("default");
        store.NewChat("default");

        // Then
        Assert.Equal(2, store.Tabs.Count);
    }
}
