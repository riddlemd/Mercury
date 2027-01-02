using System.Collections.Immutable;
using Mercury.Core.Sessions;
using Mercury.Core.Shell;

namespace Mercury.Tests;

/// <summary>The chats pane's footer of single-letter buttons: which kind a source group is, what each button hides, how M's
/// per-platform switches behave, and what the letters tell the person about hidden work.</summary>
public class ChatKindFooterTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddDays(20000);

    private static ChatKindRow Item(string source, bool working = false, bool unread = false) => new(source, working, unread);

    private static IEnumerable<ChatKindRow> Many(string source, int count) => Enumerable.Range(0, count).Select(_ => Item(source));

    private static ChatKindButton Button(ChatKindBar bar, string letter) => bar.Buttons.Single(b => b.Kind.Letter == letter);

    private static ChatTypeFilter Hiding(params string[] kinds) => ChatTypeFilter.ShowAll with { HiddenKinds = [.. kinds] };

    private static ChatTypeFilter HidingPlatforms(params string[] platforms) => ChatTypeFilter.ShowAll with { HiddenPlatforms = [.. platforms] };

    private static SourceGroup Group(string id) =>
        new(id, ChatSources.GroupLabel(id), [new SessionRow("default", id + "-1", id, null, id, Now, 2, false, false)]);

    // ----- the kinds -----

    [Theory]
    [InlineData("matrix", "messaging")]
    [InlineData("telegram", "messaging")]
    [InlineData("api_server", "api")]
    [InlineData("webhooks", "webhooks")]
    [InlineData("webhook", "webhooks")]
    [InlineData("oneshot", "oneshot")]
    [InlineData("tool", "tool")]
    [InlineData("kanban", "kanban")]
    [InlineData("acp", "editors")]
    [InlineData("subagent", "subagents")]
    [InlineData("automations", "automations")]
    [InlineData("cron", "automations")]
    public void Given_a_source_group_id_When_its_kind_is_asked_Then_api_and_webhooks_are_not_under_messaging(string group, string kind)
    {
        // Given / When
        var got = ChatKinds.KindOf(group);

        // Then
        Assert.Equal(kind, got);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("desktop")]
    [InlineData("cli")]
    public void Given_the_persons_own_chats_When_their_kind_is_asked_Then_there_is_none(string? source)
    {
        // Given / When / Then
        Assert.Null(ChatKinds.KindOf(ChatSources.GroupOf(source)));
        Assert.Null(ChatKinds.KindOf(source));
    }

    [Fact]
    public void Given_the_footer_When_its_buttons_are_listed_Then_they_run_M_I_W_O_T_K_E_S_A()
    {
        // Given / When
        var letters = string.Concat(ChatKinds.All.Select(k => k.Letter));

        // Then
        Assert.Equal("MIWOTKESA", letters);
        Assert.Equal(["Messaging", "API", "Webhooks", "One-shot", "Tool runs", "Kanban", "Editors", "Subagents", "Automations"], ChatKinds.All.Select(k => k.Name));
    }

    [Fact]
    public void Given_every_source_group_Mercury_builds_When_classified_Then_each_has_exactly_one_kind()
    {
        // Given
        var ids = ChatSources.MessagingIds.Concat(ChatSources.RunIds).Concat(["subagent", "cron", "webhook"]).Select(ChatSources.GroupOf).Distinct().ToList();

        // When
        var kinds = ids.Select(ChatKinds.KindOf).ToList();

        // Then
        Assert.DoesNotContain(null, kinds);
        Assert.Equal(ChatKinds.All.Select(k => k.Id).Order(), kinds.Distinct().Order());
    }

    // ----- filtering a listing -----

    [Fact]
    public void Given_one_kind_hidden_When_a_listing_is_filtered_Then_only_that_kind_goes()
    {
        // Given
        var groups = ChatSources.Groups([.. new[] { "matrix", "api_server", "webhook", "oneshot", "tool", "kanban", "acp", "subagent", "cron" }
            .Select(s => new SessionRow("default", s, s, null, s, Now, 2, false, false))]);

        // When
        var left = Hiding(ChatKinds.OneShot).Apply(groups).Select(g => g.Id).ToList();

        // Then
        Assert.Equal(groups.Length - 1, left.Count);
        Assert.DoesNotContain("oneshot", left);
        Assert.Contains("api_server", left);
    }

    [Fact]
    public void Given_messaging_hidden_When_a_listing_is_filtered_Then_every_platform_goes_but_api_and_webhooks_stay()
    {
        // Given
        var groups = new[] { Group("matrix"), Group("telegram"), Group("api_server"), Group("webhooks"), Group("automations") };

        // When
        var left = Hiding(ChatKinds.Messaging).Apply(groups).Select(g => g.Id);

        // Then
        Assert.Equal(["api_server", "webhooks", "automations"], left);
    }

    [Fact]
    public void Given_one_platform_hidden_When_a_listing_is_filtered_Then_only_that_platform_goes()
    {
        // Given
        var groups = new[] { Group("matrix"), Group("telegram"), Group("webhooks") };

        // When
        var left = HidingPlatforms("matrix").Apply(groups).Select(g => g.Id);

        // Then
        Assert.Equal(["telegram", "webhooks"], left);
    }

    [Fact]
    public void Given_everything_hidden_When_a_source_is_checked_Then_the_persons_own_chats_still_show()
    {
        // Given
        var all = Hiding([.. ChatKinds.All.Select(k => k.Id)]);

        // When / Then
        Assert.False(all.HidesSource("desktop"));
        Assert.False(all.HidesSource(null));
        Assert.True(all.HidesSource("cron"));
        Assert.True(all.HidesSource("telegram"));
    }

    [Fact]
    public void Given_nothing_hidden_When_a_listing_is_filtered_Then_it_is_unchanged()
    {
        // Given
        var groups = new[] { Group("matrix"), Group("oneshot"), Group("automations") };

        // When
        var left = ChatTypeFilter.ShowAll.Apply(groups);

        // Then
        Assert.Equal(groups, left);
    }

    // ----- M: all / partial / none and its click -----

    [Fact]
    public void Given_platforms_When_none_or_some_or_all_are_hidden_Then_M_reads_all_partial_or_none()
    {
        // Given
        string[] present = ["matrix", "telegram"];

        // When / Then
        Assert.Equal(MessagingState.All, ChatTypeFilter.ShowAll.MessagingState(present));
        Assert.Equal(MessagingState.Partial, HidingPlatforms("telegram").MessagingState(present));
        Assert.Equal(MessagingState.None, HidingPlatforms("telegram", "matrix").MessagingState(present));
        Assert.Equal(MessagingState.None, Hiding(ChatKinds.Messaging).MessagingState(present));
    }

    [Fact]
    public void Given_some_platform_shown_When_M_is_clicked_Then_all_hide_and_a_later_platform_stays_hidden()
    {
        // Given
        string[] present = ["matrix", "telegram"];
        var partial = HidingPlatforms("telegram");

        // When
        var hidden = partial.ClickMessaging(present);

        // Then
        Assert.Equal(MessagingState.None, hidden.MessagingState(present));
        Assert.True(hidden.HidesGroup("matrix"));
        Assert.True(hidden.HidesGroup("telegram"));
        Assert.True(hidden.HidesGroup("discord"));
        Assert.False(hidden.HidesGroup("api_server"));
    }

    [Fact]
    public void Given_all_platforms_hidden_When_M_is_clicked_Then_all_show_again()
    {
        // Given
        string[] present = ["matrix", "telegram"];
        var hidden = ChatTypeFilter.ShowAll.ClickMessaging(present);

        // When
        var shown = hidden.ClickMessaging(present);

        // Then
        Assert.Equal(MessagingState.All, shown.MessagingState(present));
        Assert.Empty(shown.HiddenKinds);
        Assert.Empty(shown.HiddenPlatforms);
    }

    [Fact]
    public void Given_all_platforms_hidden_one_by_one_When_M_is_clicked_Then_all_show_again()
    {
        // Given
        string[] present = ["matrix", "telegram"];
        var hidden = HidingPlatforms("matrix", "telegram");

        // When
        var shown = hidden.ClickMessaging(present);

        // Then
        Assert.Equal(MessagingState.All, shown.MessagingState(present));
    }

    [Fact]
    public void Given_messaging_all_hidden_When_one_platform_is_ticked_Then_only_that_platform_shows()
    {
        // Given
        string[] present = ["matrix", "telegram", "discord"];
        var hidden = ChatTypeFilter.ShowAll.ClickMessaging(present);

        // When
        var next = hidden.TogglePlatform("telegram", present);

        // Then
        Assert.False(next.HidesGroup("telegram"));
        Assert.True(next.HidesGroup("matrix"));
        Assert.True(next.HidesGroup("discord"));
        Assert.Equal(MessagingState.Partial, next.MessagingState(present));
    }

    [Fact]
    public void Given_a_platform_When_toggled_twice_Then_it_hides_and_shows_again()
    {
        // Given
        string[] present = ["matrix", "telegram"];

        // When
        var once = ChatTypeFilter.ShowAll.TogglePlatform("matrix", present);
        var twice = once.TogglePlatform("matrix", present);

        // Then
        Assert.True(once.HidesGroup("matrix"));
        Assert.False(once.HidesGroup("telegram"));
        Assert.False(twice.HidesGroup("matrix"));
    }

    [Fact]
    public void Given_a_kind_When_toggled_twice_Then_it_hides_and_shows_again()
    {
        // Given / When
        var once = ChatTypeFilter.ShowAll.ToggleKind(ChatKinds.Kanban);
        var twice = once.ToggleKind(ChatKinds.Kanban);

        // Then
        Assert.True(once.HidesGroup("kanban"));
        Assert.False(once.HidesGroup("oneshot"));
        Assert.False(twice.HidesGroup("kanban"));
    }

    // ----- the popover's platform list -----

    [Fact]
    public void Given_chats_on_two_platforms_and_a_hidden_third_When_the_popover_is_built_Then_all_three_list_with_the_hidden_one_unticked()
    {
        // Given
        var rows = Many("matrix", 19).Concat(Many("telegram", 2));
        var filter = HidingPlatforms("discord", "not-a-platform");

        // When
        var bar = ChatKindBar.Build(filter, rows);

        // Then
        Assert.Equal(["matrix", "telegram", "discord"], bar.Messaging.Platforms.Select(p => p.Id));
        Assert.Equal([true, true, false], bar.Messaging.Platforms.Select(p => p.Shown));
        Assert.Equal([19, 2, 0], bar.Messaging.Platforms.Select(p => p.Count));
        Assert.Equal("Matrix", bar.Messaging.Platforms[0].Label);
        Assert.Equal("#0DBD8B", bar.Messaging.Platforms[0].Color);
        Assert.Equal(21, bar.Messaging.Count);
        Assert.Equal(MessagingState.Partial, bar.Messaging.State);
    }

    [Fact]
    public void Given_api_and_webhook_chats_When_the_popover_is_built_Then_they_are_not_platforms()
    {
        // Given
        var rows = new[] { Item("api_server"), Item("webhook"), Item("matrix") };

        // When
        var bar = ChatKindBar.Build(ChatTypeFilter.ShowAll, rows);

        // Then
        Assert.Equal(["matrix"], bar.Messaging.Platforms.Select(p => p.Id));
        Assert.Equal(1, Button(bar, "I").Count);
        Assert.Equal(1, Button(bar, "W").Count);
        Assert.Equal(1, Button(bar, "M").Count);
    }

    [Fact]
    public void Given_messaging_hidden_as_a_whole_When_the_popover_is_built_Then_every_row_is_unticked_and_all_is_none()
    {
        // Given
        var rows = Many("matrix", 2).Concat(Many("telegram", 1));

        // When
        var bar = ChatKindBar.Build(Hiding(ChatKinds.Messaging), rows);

        // Then
        Assert.Equal(MessagingState.None, bar.Messaging.State);
        Assert.All(bar.Messaging.Platforms, p => Assert.False(p.Shown));
        Assert.False(Button(bar, "M").Shown);
    }

    // ----- the buttons, counts and wording -----

    [Fact]
    public void Given_rows_of_every_kind_When_the_bar_is_built_Then_each_button_counts_its_own_rows_and_all_read_shown()
    {
        // Given
        var rows = Many("matrix", 3).Concat(Many("oneshot", 5)).Concat(Many("acp", 2)).Concat(Many("subagent", 4)).Concat(Many("cron", 1)).Concat(Many("desktop", 7));

        // When
        var bar = ChatKindBar.Build(ChatTypeFilter.ShowAll, rows);

        // Then
        Assert.Equal([3, 0, 0, 5, 0, 0, 2, 4, 1], bar.Buttons.Select(b => b.Count));
        Assert.All(bar.Buttons, b => Assert.True(b.Shown));
        Assert.All(bar.Buttons, b => Assert.False(b.Partial));
        Assert.All(bar.Buttons, b => Assert.Equal(ChatKindDot.None, b.Dot));
    }

    [Fact]
    public void Given_a_hidden_kind_When_the_bar_is_built_Then_its_button_reads_hidden_and_the_tooltip_offers_show()
    {
        // Given
        var rows = Many("oneshot", 5);

        // When
        var bar = ChatKindBar.Build(Hiding(ChatKinds.OneShot), rows);

        // Then
        Assert.False(Button(bar, "O").Shown);
        Assert.Equal("One-shot · 5 chats · click to show", Button(bar, "O").Tooltip);
    }

    [Fact]
    public void Given_a_shown_kind_When_the_bar_is_built_Then_the_tooltip_offers_hide_and_a_single_chat_is_singular()
    {
        // Given
        var rows = Many("oneshot", 5).Concat(Many("kanban", 1));

        // When
        var bar = ChatKindBar.Build(ChatTypeFilter.ShowAll, rows);

        // Then
        Assert.Equal("One-shot · 5 chats · click to hide", Button(bar, "O").Tooltip);
        Assert.Equal("Kanban · 1 chat · click to hide", Button(bar, "K").Tooltip);
        Assert.Equal("Editors · 0 chats · click to hide", Button(bar, "E").Tooltip);
    }

    [Fact]
    public void Given_a_hidden_kind_with_a_working_chat_When_the_bar_is_built_Then_the_letter_has_a_working_dot_and_the_tooltip_says_so()
    {
        // Given
        var rows = Many("oneshot", 4).Append(Item("oneshot", working: true));

        // When
        var bar = ChatKindBar.Build(Hiding(ChatKinds.OneShot), rows);

        // Then
        Assert.Equal(ChatKindDot.Working, Button(bar, "O").Dot);
        Assert.Equal(1, Button(bar, "O").Working);
        Assert.Equal("One-shot · 5 chats · 1 working · click to show", Button(bar, "O").Tooltip);
    }

    [Fact]
    public void Given_a_hidden_kind_with_only_an_unread_chat_When_the_bar_is_built_Then_the_dot_is_the_unread_one()
    {
        // Given
        var rows = new[] { Item("tool"), Item("tool", unread: true), Item("tool", unread: true) };

        // When
        var bar = ChatKindBar.Build(Hiding(ChatKinds.Tool), rows);

        // Then
        Assert.Equal(ChatKindDot.Unread, Button(bar, "T").Dot);
        Assert.Equal("Tool runs · 3 chats · 2 unread · click to show", Button(bar, "T").Tooltip);
    }

    [Fact]
    public void Given_a_hidden_kind_with_working_and_unread_chats_When_the_bar_is_built_Then_working_wins_the_dot()
    {
        // Given
        var rows = new[] { Item("kanban", working: true), Item("kanban", unread: true) };

        // When
        var bar = ChatKindBar.Build(Hiding(ChatKinds.Kanban), rows);

        // Then
        Assert.Equal(ChatKindDot.Working, Button(bar, "K").Dot);
        Assert.Equal("Kanban · 2 chats · 1 working · 1 unread · click to show", Button(bar, "K").Tooltip);
    }

    [Fact]
    public void Given_a_shown_kind_with_working_chats_When_the_bar_is_built_Then_there_is_no_dot_because_the_rows_show_it()
    {
        // Given
        var rows = new[] { Item("oneshot", working: true), Item("oneshot", unread: true) };

        // When
        var bar = ChatKindBar.Build(ChatTypeFilter.ShowAll, rows);

        // Then
        Assert.Equal(ChatKindDot.None, Button(bar, "O").Dot);
        Assert.Equal("One-shot · 2 chats · click to hide", Button(bar, "O").Tooltip);
    }

    [Fact]
    public void Given_a_hidden_kind_with_idle_read_chats_When_the_bar_is_built_Then_there_is_no_dot()
    {
        // Given
        var rows = Many("acp", 3);

        // When
        var bar = ChatKindBar.Build(Hiding(ChatKinds.Editors), rows);

        // Then
        Assert.Equal(ChatKindDot.None, Button(bar, "E").Dot);
    }

    [Fact]
    public void Given_one_platform_hidden_with_a_working_chat_When_the_bar_is_built_Then_M_is_partial_and_carries_the_working_dot()
    {
        // Given
        var rows = new[] { Item("matrix", working: true), Item("telegram", working: true), Item("telegram") };

        // When
        var bar = ChatKindBar.Build(HidingPlatforms("matrix"), rows);

        // Then
        var m = Button(bar, "M");
        Assert.True(m.Shown);
        Assert.True(m.Partial);
        Assert.Equal(ChatKindDot.Working, m.Dot);
        Assert.Equal(1, m.Working);
        Assert.Equal("Messaging · 3 chats · some hidden · 1 working · click to hide", m.Tooltip);
    }

    [Fact]
    public void Given_a_shown_platform_working_and_another_hidden_idle_When_the_bar_is_built_Then_M_has_no_dot()
    {
        // Given
        var rows = new[] { Item("matrix"), Item("telegram", working: true) };

        // When
        var bar = ChatKindBar.Build(HidingPlatforms("matrix"), rows);

        // Then
        Assert.Equal(ChatKindDot.None, Button(bar, "M").Dot);
    }

    [Fact]
    public void Given_all_messaging_hidden_When_the_bar_is_built_Then_M_reads_hidden_and_offers_show()
    {
        // Given
        var rows = Many("matrix", 2);

        // When
        var bar = ChatKindBar.Build(HidingPlatforms("matrix"), rows);

        // Then
        var m = Button(bar, "M");
        Assert.False(m.Shown);
        Assert.False(m.Partial);
        Assert.Equal("Messaging · 2 chats · click to show", m.Tooltip);
    }

    [Fact]
    public void Given_rows_with_no_source_When_the_bar_is_built_Then_they_are_not_counted()
    {
        // Given
        var rows = new[] { new ChatKindRow(null, true, true), Item("desktop", working: true) };

        // When
        var bar = ChatKindBar.Build(ChatTypeFilter.ShowAll, rows);

        // Then
        Assert.All(bar.Buttons, b => Assert.Equal(0, b.Count));
    }

    [Fact]
    public void Given_a_hidden_kind_with_one_chat_both_working_and_unread_When_the_bar_is_built_Then_it_counts_as_working_only()
    {
        // Given
        var rows = new[] { Item("tool", working: true, unread: true) };

        // When
        var bar = ChatKindBar.Build(Hiding(ChatKinds.Tool), rows);

        // Then
        Assert.Equal(1, Button(bar, "T").Working);
        Assert.Equal(0, Button(bar, "T").Unread);
        Assert.Equal("Tool runs · 1 chat · 1 working · click to show", Button(bar, "T").Tooltip);
    }

    [Fact]
    public void Given_two_filters_When_compared_Then_kinds_and_platforms_both_count()
    {
        // Given / When / Then
        Assert.Equal(ChatTypeFilter.ShowAll, Hiding());
        Assert.NotEqual(ChatTypeFilter.ShowAll, Hiding(ChatKinds.Tool));
        Assert.NotEqual(ChatTypeFilter.ShowAll, HidingPlatforms("matrix"));
        Assert.NotEqual(HidingPlatforms("telegram"), HidingPlatforms("matrix"));
    }

    // ----- the layout -----

    [Fact]
    public void Given_a_new_layout_When_read_Then_every_kind_shows()
    {
        // Given / When
        var layout = new ShellLayout();

        // Then
        Assert.Empty(layout.HiddenChatKinds);
        Assert.Empty(layout.HiddenMessagingPlatforms);
        Assert.Equal(ChatTypeFilter.ShowAll, layout.ChatTypes());
    }

    [Fact]
    public void Given_kinds_and_platforms_hidden_When_the_layout_is_saved_and_reloaded_Then_they_are_still_hidden()
    {
        // Given
        var path = Path.Combine(Path.GetTempPath(), $"mercury-layout-{Guid.NewGuid():N}.json");
        try
        {
            var store = new ShellLayoutStore(path);
            string[] present = ["matrix", "telegram"];

            // When
            store.Update(l => l.WithChatTypes(l.ChatTypes().ToggleKind(ChatKinds.OneShot).TogglePlatform("telegram", present)));
            var reloaded = new ShellLayoutStore(path).Layout.ChatTypes();

            // Then
            Assert.True(reloaded.HidesGroup("oneshot"));
            Assert.True(reloaded.HidesGroup("telegram"));
            Assert.False(reloaded.HidesGroup("matrix"));
            Assert.False(reloaded.HidesGroup("kanban"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Given_a_file_from_before_the_footer_When_loaded_Then_everything_shows()
    {
        // Given
        var path = Path.Combine(Path.GetTempPath(), $"mercury-layout-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """{"ChatsWidth":300}""");
        try
        {
            // When
            var layout = new ShellLayoutStore(path).Layout;

            // Then
            Assert.Equal(300, layout.ChatsWidth);
            Assert.Equal(ChatTypeFilter.ShowAll, layout.ChatTypes());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Given_unknown_ids_in_the_file_When_loaded_and_changed_Then_they_are_kept_and_harmless()
    {
        // Given
        var path = Path.Combine(Path.GetTempPath(), $"mercury-layout-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """{"HiddenChatKinds":["from-the-future"],"HiddenMessagingPlatforms":["unknown-chat-app"]}""");
        try
        {
            var store = new ShellLayoutStore(path);

            // When
            store.Update(l => l.WithChatTypes(l.ChatTypes().ToggleKind(ChatKinds.Tool)));
            var text = File.ReadAllText(path);
            var bar = ChatKindBar.Build(store.Layout.ChatTypes(), Many("matrix", 2));

            // Then
            Assert.Contains("from-the-future", text, StringComparison.Ordinal);
            Assert.Contains("unknown-chat-app", text, StringComparison.Ordinal);
            Assert.Equal(["matrix"], bar.Messaging.Platforms.Select(p => p.Id));
            Assert.Equal(MessagingState.All, bar.Messaging.State);
            Assert.False(store.Layout.ChatTypes().HidesGroup("matrix"));
            Assert.True(store.Layout.ChatTypes().HidesGroup("tool"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ----- the search -----

    [Fact]
    public void Given_a_hidden_kind_When_the_panel_searches_Then_an_agent_whose_only_match_is_hidden_is_left_out()
    {
        // Given
        var agent = new ProfileSessions(new ProfileInfo("coder", "/h/coder", "Coder", "red", false, false), [],
            ImmutableDictionary<string, SessionStatus>.Empty, 50, false, 1, true, null)
        {
            Sourced = [new SessionRow("coder", "r1", "nightly report", null, "oneshot", Now, 2, false, false)],
        };

        // When
        var shown = ChatSearch.AgentShown(agent, null, "nightly", ChatTypeFilter.ShowAll);
        var hidden = ChatSearch.AgentShown(agent, null, "nightly", Hiding(ChatKinds.OneShot));

        // Then
        Assert.True(shown);
        Assert.False(hidden);
    }

    // ----- the M popover's hover -----

    [Fact]
    public async Task Given_the_pointer_leaves_M_When_it_reaches_the_popover_within_the_grace_Then_it_stays_open()
    {
        // Given
        var changes = 0;
        using var hover = new HoverPopover(TimeSpan.FromMilliseconds(120));
        hover.Changed += () => Interlocked.Increment(ref changes);
        hover.Enter();

        // When
        hover.Leave();
        await Task.Delay(30);
        hover.Enter();
        await Task.Delay(250);

        // Then
        Assert.True(hover.IsOpen);
        Assert.Equal(1, changes);
    }

    [Fact]
    public async Task Given_the_pointer_leaves_and_does_not_return_When_the_grace_passes_Then_it_closes_and_says_so()
    {
        // Given
        var changes = 0;
        using var hover = new HoverPopover(TimeSpan.FromMilliseconds(40));
        hover.Changed += () => Interlocked.Increment(ref changes);
        hover.Enter();

        // When
        hover.Leave();
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (hover.IsOpen && DateTime.UtcNow < deadline) await Task.Delay(10);

        // Then
        Assert.False(hover.IsOpen);
        Assert.Equal(2, changes);
    }

    [Fact]
    public void Given_an_open_popover_When_closed_at_once_Then_it_closes_without_waiting_and_a_second_close_says_nothing()
    {
        // Given
        var changes = 0;
        using var hover = new HoverPopover(TimeSpan.FromSeconds(30));
        hover.Changed += () => changes++;
        hover.Enter();

        // When
        hover.Close();
        hover.Close();

        // Then
        Assert.False(hover.IsOpen);
        Assert.Equal(2, changes);
    }

    [Fact]
    public void Given_a_closed_popover_When_it_opens_Then_other_menus_are_told_first()
    {
        // Given
        var order = new List<string>();
        using var hover = new HoverPopover(TimeSpan.FromSeconds(30));
        hover.Opening += () => order.Add("opening:" + hover.IsOpen);
        hover.Changed += () => order.Add("changed:" + hover.IsOpen);

        // When
        hover.Enter();
        hover.Enter();

        // Then
        Assert.Equal(["opening:False", "changed:True"], order);
    }

    [Fact]
    public void Given_the_keyboard_When_it_opens_the_popover_Then_it_is_open_and_a_toggle_closes_it()
    {
        // Given
        using var hover = new HoverPopover(TimeSpan.FromSeconds(30));

        // When
        hover.Open();
        var open = hover.IsOpen;
        hover.Toggle();

        // Then
        Assert.True(open);
        Assert.False(hover.IsOpen);
    }
}
