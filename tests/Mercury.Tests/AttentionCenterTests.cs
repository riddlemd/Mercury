using Mercury.Core.Attention;

namespace Mercury.Tests;

internal sealed class FakeAttentionWindow : IAttentionWindow
{
    public bool IsFocused { get; set; }
    public List<bool> Flashes { get; } = [];
    public void Flash(bool on) => Flashes.Add(on);
}

internal sealed class FakeNotifier : IAttentionNotifier
{
    public bool IsSupported { get; set; } = true;
    public List<FakeNotice> Shown { get; } = [];

    public IShownNotice Show(AttentionNotice notice, Action clicked)
    {
        var shown = new FakeNotice(notice, clicked);
        Shown.Add(shown);
        return shown;
    }
}

internal sealed class FakeNotice(AttentionNotice notice, Action clicked) : IShownNotice
{
    public AttentionNotice Notice { get; } = notice;
    public bool Closed { get; private set; }
    public void Close() => Closed = true;
    public void Click() => clicked();
}

public class AttentionCenterTests
{
    private DateTimeOffset _now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private AttentionSettings _settings = new();
    private readonly FakeNotifier _notifier = new();

    private AttentionCenter Center() => new(_notifier, () => _settings, () => _now);

    private static AttentionRequest Request(IAttentionWindow window, AttentionKind kind = AttentionKind.Approval, string chat = "c1", string text = "rm -rf build", Action? open = null) =>
        new(chat, "Builder", new AttentionSignal(kind, text), window, open ?? (() => { }));

    [Fact]
    public void Given_an_unfocused_window_When_a_chat_needs_approval_Then_one_notice_with_sound_shows_and_the_window_flashes()
    {
        // Given
        var window = new FakeAttentionWindow();
        var center = Center();

        // When
        var outcome = center.Raise(Request(window));

        // Then
        Assert.Equal(AttentionOutcome.Shown, outcome);
        var shown = Assert.Single(_notifier.Shown);
        Assert.Equal(new AttentionNotice("Builder needs approval", "rm -rf build", Silent: false), shown.Notice);
        Assert.Equal([true], window.Flashes);
        Assert.True(center.IsFlashing(window));
    }

    [Fact]
    public void Given_a_focused_window_When_a_chat_needs_approval_Then_nothing_shows_and_nothing_flashes()
    {
        // Given
        var window = new FakeAttentionWindow { IsFocused = true };
        var center = Center();

        // When
        var outcome = center.Raise(Request(window));

        // Then
        Assert.Equal(AttentionOutcome.WindowFocused, outcome);
        Assert.Empty(_notifier.Shown);
        Assert.Empty(window.Flashes);
    }

    [Fact]
    public void Given_a_flashing_window_When_another_chat_in_it_needs_the_user_Then_it_is_not_flashed_again()
    {
        // Given
        var window = new FakeAttentionWindow();
        var center = Center();
        center.Raise(Request(window, chat: "c1"));

        // When
        center.Raise(Request(window, AttentionKind.Finished, chat: "c2", text: "Done"));

        // Then
        Assert.Equal(2, _notifier.Shown.Count);
        Assert.Equal([true], window.Flashes);
    }

    [Fact]
    public void Given_a_flashing_window_When_it_gains_focus_Then_the_flash_stops_once()
    {
        // Given
        var window = new FakeAttentionWindow();
        var center = Center();
        center.Raise(Request(window));

        // When
        window.IsFocused = true;
        center.WindowFocused(window);
        center.WindowFocused(window);

        // Then
        Assert.Equal([true, false], window.Flashes);
        Assert.False(center.IsFlashing(window));
    }

    [Fact]
    public void Given_a_window_that_never_flashed_When_it_gains_focus_Then_no_stop_is_sent()
    {
        // Given
        var window = new FakeAttentionWindow();
        var center = Center();

        // When
        center.WindowFocused(window);

        // Then
        Assert.Empty(window.Flashes);
    }

    [Fact]
    public void Given_a_flash_stopped_by_focus_When_the_window_loses_focus_and_a_chat_needs_the_user_Then_it_flashes_again()
    {
        // Given
        var window = new FakeAttentionWindow();
        var center = Center();
        center.Raise(Request(window));
        center.WindowFocused(window);

        // When
        _now += TimeSpan.FromMinutes(1);
        center.Raise(Request(window));

        // Then
        Assert.Equal([true, false, true], window.Flashes);
    }

    [Fact]
    public void Given_a_notice_for_a_chat_When_the_same_kind_comes_again_within_the_dedupe_window_Then_it_is_dropped()
    {
        // Given
        var window = new FakeAttentionWindow();
        var center = Center();
        center.Raise(Request(window));

        // When
        _now += AttentionCenter.DedupeWindow - TimeSpan.FromMilliseconds(1);
        var outcome = center.Raise(Request(window));

        // Then
        Assert.Equal(AttentionOutcome.Duplicate, outcome);
        Assert.Single(_notifier.Shown);
    }

    [Fact]
    public void Given_a_notice_for_a_chat_When_the_same_kind_comes_after_the_dedupe_window_Then_it_replaces_the_older_one()
    {
        // Given
        var window = new FakeAttentionWindow();
        var center = Center();
        center.Raise(Request(window, text: "first"));

        // When
        _now += AttentionCenter.DedupeWindow;
        var outcome = center.Raise(Request(window, text: "second"));

        // Then
        Assert.Equal(AttentionOutcome.Shown, outcome);
        Assert.Equal(2, _notifier.Shown.Count);
        Assert.True(_notifier.Shown[0].Closed);
        Assert.False(_notifier.Shown[1].Closed);
    }

    [Fact]
    public void Given_notices_for_two_chats_When_one_is_viewed_Then_only_its_notice_closes_and_a_later_one_still_shows()
    {
        // Given
        var window = new FakeAttentionWindow();
        var center = Center();
        center.Raise(Request(window, chat: "c1"));
        center.Raise(Request(window, chat: "c2"));

        // When
        center.Viewed("c1");
        center.Viewed("c1");
        _now += AttentionCenter.DedupeWindow;
        var again = center.Raise(Request(window, chat: "c1", text: "later"));

        // Then
        Assert.True(_notifier.Shown[0].Closed);
        Assert.False(_notifier.Shown[1].Closed);
        Assert.Equal(AttentionOutcome.Shown, again);
    }

    [Fact]
    public void Given_an_approval_notice_When_the_same_chat_finishes_Then_the_newer_notice_replaces_the_older()
    {
        // Given
        var window = new FakeAttentionWindow();
        var center = Center();
        center.Raise(Request(window));

        // When
        var outcome = center.Raise(Request(window, AttentionKind.Finished, text: "All done"));

        // Then
        Assert.Equal(AttentionOutcome.Shown, outcome);
        Assert.True(_notifier.Shown[0].Closed);
        Assert.Equal("Builder finished", _notifier.Shown[1].Notice.Title);
    }

    [Fact]
    public void Given_notices_for_two_chats_When_one_chat_gets_a_newer_one_Then_the_other_chat_keeps_its_notice()
    {
        // Given
        var window = new FakeAttentionWindow();
        var center = Center();
        center.Raise(Request(window, chat: "c1"));
        center.Raise(Request(window, chat: "c2"));

        // When
        center.Raise(Request(window, AttentionKind.Finished, chat: "c1", text: "ok"));

        // Then
        Assert.True(_notifier.Shown[0].Closed);
        Assert.False(_notifier.Shown[1].Closed);
    }

    [Fact]
    public void Given_a_shown_notice_When_the_user_clicks_it_Then_the_chat_opens_and_a_later_notice_closes_nothing_stale()
    {
        // Given
        var window = new FakeAttentionWindow();
        var opened = 0;
        var center = Center();
        center.Raise(Request(window, open: () => opened++));

        // When
        _notifier.Shown[0].Click();
        center.Raise(Request(window, AttentionKind.Finished, text: "ok"));

        // Then
        Assert.Equal(1, opened);
        Assert.False(_notifier.Shown[0].Closed);
    }

    [Fact]
    public void Given_notifications_switched_off_When_a_chat_needs_approval_Then_nothing_shows_or_flashes()
    {
        // Given
        _settings = _settings with { Enabled = false };
        var window = new FakeAttentionWindow();

        // When
        var outcome = Center().Raise(Request(window));

        // Then
        Assert.Equal(AttentionOutcome.Off, outcome);
        Assert.Empty(_notifier.Shown);
        Assert.Empty(window.Flashes);
    }

    [Theory]
    [InlineData(AttentionKind.Approval)]
    [InlineData(AttentionKind.Question)]
    [InlineData(AttentionKind.Finished)]
    [InlineData(AttentionKind.Failed)]
    public void Given_one_kind_switched_off_When_that_kind_arrives_Then_it_is_ignored_while_the_others_still_show(AttentionKind off)
    {
        // Given
        _settings = off switch
        {
            AttentionKind.Approval => _settings with { Approval = false },
            AttentionKind.Question => _settings with { Question = false },
            AttentionKind.Finished => _settings with { Finished = false },
            _ => _settings with { Failed = false },
        };
        var window = new FakeAttentionWindow();
        var center = Center();

        // When
        // Waiting and Result ride other kinds' switches; their own tests cover them.
        var outcomes = Enum.GetValues<AttentionKind>().Where(k => k is not (AttentionKind.Waiting or AttentionKind.Result))
            .Select(k => (Kind: k, Outcome: center.Raise(Request(window, k, chat: k.ToString())))).ToList();

        // Then
        Assert.All(outcomes, o => Assert.Equal(o.Kind == off ? AttentionOutcome.Off : AttentionOutcome.Shown, o.Outcome));
    }

    [Fact]
    public void Given_approvals_and_questions_both_off_When_a_followed_chat_starts_waiting_Then_it_is_ignored()
    {
        // Given
        _settings = _settings with { Approval = false, Question = false };

        // When
        var outcome = Center().Raise(Request(new FakeAttentionWindow(), AttentionKind.Waiting));

        // Then
        Assert.Equal(AttentionOutcome.Off, outcome);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void Given_either_approvals_or_questions_on_When_a_followed_chat_starts_waiting_Then_it_shows(bool approval, bool question)
    {
        // Given
        _settings = _settings with { Approval = approval, Question = question };

        // When
        var outcome = Center().Raise(Request(new FakeAttentionWindow(), AttentionKind.Waiting));

        // Then
        Assert.Equal(AttentionOutcome.Shown, outcome);
    }

    [Theory]
    [InlineData(true, AttentionOutcome.Shown)]
    [InlineData(false, AttentionOutcome.Off)]
    public void Given_the_finished_switch_When_a_scheduled_result_arrives_Then_it_follows_that_switch(bool finished, AttentionOutcome expected)
    {
        // Given
        _settings = _settings with { Finished = finished };

        // When
        var outcome = Center().Raise(Request(new FakeAttentionWindow(), AttentionKind.Result));

        // Then
        Assert.Equal(expected, outcome);
    }

    [Fact]
    public void Given_play_sound_off_When_a_notice_shows_Then_it_is_silent()
    {
        // Given
        _settings = _settings with { Sound = false };

        // When
        Center().Raise(Request(new FakeAttentionWindow()));

        // Then
        Assert.True(Assert.Single(_notifier.Shown).Notice.Silent);
    }

    [Fact]
    public void Given_no_notification_support_When_a_chat_needs_approval_Then_the_window_still_flashes()
    {
        // Given
        _notifier.IsSupported = false;
        var window = new FakeAttentionWindow();

        // When
        var outcome = Center().Raise(Request(window));

        // Then
        Assert.Equal(AttentionOutcome.FlashedOnly, outcome);
        Assert.Empty(_notifier.Shown);
        Assert.Equal([true], window.Flashes);
    }

    [Fact]
    public void Given_a_flashing_window_When_it_closes_Then_a_new_window_in_its_place_flashes_on_its_own()
    {
        // Given
        var window = new FakeAttentionWindow();
        var center = Center();
        center.Raise(Request(window));

        // When
        center.WindowClosed(window);

        // Then
        Assert.False(center.IsFlashing(window));
    }
}
