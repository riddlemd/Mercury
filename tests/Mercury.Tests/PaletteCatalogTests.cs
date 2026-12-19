using Mercury.Core.CommandCenter;
using Mercury.Core.Sessions;
using Mercury.Core.Tabs;

namespace Mercury.Tests;

public class PaletteCatalogTests
{
    internal static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddDays(20000);

    internal static SessionRow Row(string id, string title, int minutesAgo, string profile = "default", string? source = null, string gateway = "local") =>
        new(profile, id, title, null, source, Now.AddMinutes(-minutesAgo), 3, false, false)
        {
            Gateway = gateway,
            Origin = source == "matrix" ? new ChatOrigin("Agents", "group", "bot1", false) : null,
        };

    internal static PaletteMachine Machine(string id, string label, bool online = true, bool canReconnect = false, string? reason = null, params PaletteAgent[] agents) =>
        new(id, label, id == "local", online, online ? null : reason ?? "Not connected", canReconnect, agents);

    internal static PaletteAgent Agent(string name, string label, bool isDefault = false, params SessionRow[] rows) => new(name, label, isDefault, rows);

    internal static PaletteSnapshot Snapshot(bool reopen = false, bool turnLive = false, params PaletteMachine[] machines) =>
        new(machines, reopen, turnLive, true);

    private static PaletteSnapshot TwoMachines() => Snapshot(false, false,
        Machine("local", "This device", true, false, null,
            Agent("default", "Hermes", true, Row("a1", "Fix login bug", 5), Row("a2", "Plan the trip", 60), Row("m1", "Room thread", 2, source: "matrix"), Row("c1", "Nightly digest", 1, source: "cron")),
            Agent("work", "Work", false, Row("w1", "Quarterly report", 30, "work"))),
        Machine("remote1", "Studio", true, false, null,
            Agent("default", "Hermes", true, Row("r1", "Deploy script", 10, gateway: "remote1"))));

    [Fact]
    public void Given_chats_on_two_machines_When_nothing_is_typed_Then_recent_chats_are_newest_first_across_machines_without_automation_runs()
    {
        // Given
        var items = PaletteCatalog.Build(TwoMachines());

        // When
        var sections = PaletteCatalog.Recents(items);

        // Then
        var recent = sections[0];
        Assert.Equal("Recent chats", recent.Heading);
        Assert.Equal(["Room thread", "Fix login bug", "Deploy script", "Quarterly report", "Plan the trip"], recent.Items.Select(i => i.Title));
        Assert.DoesNotContain(recent.Items, i => i.Title == "Nightly digest");
        Assert.Equal("Actions", sections[1].Heading);
    }

    [Fact]
    public void Given_a_matrix_chat_When_it_is_listed_Then_it_keeps_its_source_badge_and_people_line()
    {
        // Given
        var items = PaletteCatalog.Build(TwoMachines());

        // When
        var matrix = items.Single(i => i.Title == "Room thread");

        // Then
        Assert.Equal("matrix", matrix.Source);
        Assert.Equal("bot1 · Matrix #Agents", matrix.PeopleLine);
        Assert.Equal(new SessionRef("default", "m1"), matrix.Chat);
    }

    [Fact]
    public void Given_chats_on_two_machines_When_typing_part_of_a_title_Then_the_remote_machine_chat_is_found_and_labelled()
    {
        // Given
        var items = PaletteCatalog.Build(TwoMachines());

        // When
        var sections = PaletteCatalog.Rank(items, FuzzyQuery.Parse("deploy"));

        // Then
        var hit = Assert.Single(Assert.Single(sections, s => s.Heading == "Chats").Items);
        Assert.Equal(new SessionRef("default", "r1", "remote1"), hit.Chat);
        Assert.Equal("Hermes · Studio", hit.Detail);
        Assert.True(hit.ShowMachine);
    }

    [Fact]
    public void Given_a_messaging_chat_When_typing_its_platform_name_Then_the_chat_matches_through_its_source_label()
    {
        // Given
        var items = PaletteCatalog.Build(TwoMachines());

        // When
        var chats = PaletteCatalog.Rank(items, FuzzyQuery.Parse("matrix")).Single(s => s.Heading == "Chats").Items;

        // Then
        Assert.Equal("Room thread", Assert.Single(chats).Title);
    }

    [Fact]
    public void Given_an_agent_name_When_typing_it_Then_the_agent_and_its_new_chat_action_show_and_the_best_group_leads()
    {
        // Given
        var items = PaletteCatalog.Build(TwoMachines());

        // When
        var sections = PaletteCatalog.Rank(items, FuzzyQuery.Parse("work"));

        // Then
        Assert.Equal("Agents", sections[0].Heading);
        Assert.Equal("Work", sections[0].Items[0].Title);
        Assert.Contains(sections.Single(s => s.Heading == "Actions").Items, i => i.Action == PaletteAction.NewChatWith && i.Agent == "work");
    }

    [Fact]
    public void Given_an_offline_machine_When_typing_its_agent_Then_new_chat_and_agent_page_are_listed_but_disabled_with_the_reason_and_its_chats_still_open()
    {
        // Given
        var snapshot = Snapshot(false, false,
            Machine("local", "This device", true, false, null, Agent("default", "Hermes", true)),
            Machine("remote1", "Studio", false, true, "No answer", Agent("ops", "Ops", false, Row("o1", "Disk alert", 4, "ops", gateway: "remote1"))));
        var items = PaletteCatalog.Build(snapshot);

        // When
        var sections = PaletteCatalog.Rank(items, FuzzyQuery.Parse("ops"));

        // Then
        var agent = Assert.Single(sections.Single(s => s.Heading == "Agents").Items);
        Assert.False(agent.Enabled);
        Assert.Contains("Studio is offline", agent.Reason);
        var newChat = sections.Single(s => s.Heading == "Actions").Items.Single(i => i.Action == PaletteAction.NewChatWith);
        Assert.False(newChat.Enabled);
        Assert.True(items.Single(i => i.Title == "Disk alert").Enabled);
    }

    [Fact]
    public void Given_an_offline_machine_that_can_reconnect_When_nothing_is_typed_Then_its_reconnect_action_is_offered_and_enabled()
    {
        // Given
        var snapshot = Snapshot(false, false,
            Machine("local", "This device", true, false, null, Agent("default", "Hermes", true)),
            Machine("remote1", "Studio", false, true, "No answer"));

        // When
        var actions = PaletteCatalog.Recents(PaletteCatalog.Build(snapshot)).Single(s => s.Heading == "Actions").Items;

        // Then
        var reconnect = Assert.Single(actions, a => a.Action == PaletteAction.ReconnectMachine);
        Assert.Equal("Reconnect Studio", reconnect.Title);
        Assert.True(reconnect.Enabled);
        Assert.Equal("remote1", reconnect.Gateway);
    }

    [Fact]
    public void Given_a_connected_machine_When_typing_reconnect_Then_the_row_is_found_but_disabled_and_hidden_from_the_empty_list()
    {
        // Given
        var items = PaletteCatalog.Build(TwoMachines());

        // When
        var typed = PaletteCatalog.Rank(items, FuzzyQuery.Parse("reconnect")).Single(s => s.Heading == "Actions").Items;
        var empty = PaletteCatalog.Recents(items).Single(s => s.Heading == "Actions").Items;

        // Then
        var row = Assert.Single(typed);
        Assert.False(row.Enabled);
        Assert.Equal("Studio is connected.", row.Reason);
        Assert.DoesNotContain(empty, a => a.Action == PaletteAction.ReconnectMachine);
    }

    [Fact]
    public void Given_no_running_reply_and_no_closed_tab_When_listing_actions_Then_stop_and_reopen_are_disabled_and_left_out_of_the_empty_list()
    {
        // Given
        var items = PaletteCatalog.Build(TwoMachines());

        // When
        var empty = PaletteCatalog.Recents(items).Single(s => s.Heading == "Actions").Items;
        var stop = PaletteCatalog.Rank(items, FuzzyQuery.Parse("stop response")).Single(s => s.Heading == "Actions").Items.Single();

        // Then
        Assert.DoesNotContain(empty, a => a.Action is PaletteAction.StopResponse or PaletteAction.ReopenClosedTab);
        Assert.False(stop.Enabled);
        Assert.Equal("No reply is running in this chat.", stop.Reason);
    }

    [Fact]
    public void Given_a_running_reply_and_a_closed_tab_When_nothing_is_typed_Then_stop_and_reopen_are_offered_enabled()
    {
        // Given
        var snapshot = Snapshot(reopen: true, turnLive: true,
            machines: Machine("local", "This device", true, false, null, Agent("default", "Hermes", true)));

        // When
        var empty = PaletteCatalog.Recents(PaletteCatalog.Build(snapshot)).Single(s => s.Heading == "Actions").Items;

        // Then
        Assert.True(empty.Single(a => a.Action == PaletteAction.StopResponse).Enabled);
        Assert.True(empty.Single(a => a.Action == PaletteAction.ReopenClosedTab).Enabled);
    }

    [Fact]
    public void Given_the_chats_panel_is_shown_When_listing_actions_Then_the_toggle_says_hide_and_flips_with_the_panel()
    {
        // Given
        var shown = PaletteCatalog.Build(new PaletteSnapshot([], false, false, true));
        var hidden = PaletteCatalog.Build(new PaletteSnapshot([], false, false, false));

        // When / Then
        Assert.Equal("Hide chats panel", shown.Single(i => i.Action == PaletteAction.ToggleChatsPanel).Title);
        Assert.Equal("Show chats panel", hidden.Single(i => i.Action == PaletteAction.ToggleChatsPanel).Title);
    }

    [Fact]
    public void Given_two_chats_matching_equally_When_typing_Then_the_newer_comes_first()
    {
        // Given
        var snapshot = Snapshot(false, false, Machine("local", "This device", true, false, null,
            Agent("default", "Hermes", true, Row("old", "Notes", 500), Row("new", "Notes", 3))));

        // When
        var chats = PaletteCatalog.Rank(PaletteCatalog.Build(snapshot), FuzzyQuery.Parse("notes")).Single(s => s.Heading == "Chats").Items;

        // Then
        Assert.Equal(["new", "old"], chats.Select(c => c.Chat!.SessionId));
    }

    [Fact]
    public void Given_archived_chats_When_nothing_is_typed_Then_the_per_agent_archive_rows_stay_out_and_typing_finds_them()
    {
        // Given
        var items = PaletteCatalog.Build(TwoMachines());

        // When
        var empty = PaletteCatalog.Recents(items).Single(s => s.Heading == "Actions").Items;
        var typed = PaletteCatalog.Rank(items, FuzzyQuery.Parse("archived")).Single(s => s.Heading == "Actions").Items;

        // Then
        Assert.DoesNotContain(empty, a => a.Action == PaletteAction.ArchivedChats);
        Assert.All(typed, a => Assert.Equal(PaletteAction.ArchivedChats, a.Action));
        Assert.Equal(3, typed.Count); // one per agent on either machine
    }

    [Fact]
    public void Given_a_dozen_matching_chats_When_typing_Then_only_the_best_eight_show()
    {
        // Given
        var rows = Enumerable.Range(0, 12).Select(i => Row($"n{i}", $"Notes {i}", i)).ToArray();
        var snapshot = Snapshot(false, false, Machine("local", "This device", true, false, null, Agent("default", "Hermes", true, rows)));

        // When
        var chats = PaletteCatalog.Rank(PaletteCatalog.Build(snapshot), FuzzyQuery.Parse("notes")).Single(s => s.Heading == "Chats").Items;

        // Then
        Assert.Equal(PaletteCatalog.MaxChats, chats.Count);
        Assert.Equal("n0", chats[0].Chat!.SessionId);
    }

    [Fact]
    public void Given_a_dozen_chats_When_nothing_is_typed_Then_recents_stop_at_eight()
    {
        // Given
        var rows = Enumerable.Range(0, 12).Select(i => Row($"n{i}", $"Notes {i}", i)).ToArray();
        var snapshot = Snapshot(false, false, Machine("local", "This device", true, false, null, Agent("default", "Hermes", true, rows)));

        // When
        var recent = PaletteCatalog.Recents(PaletteCatalog.Build(snapshot))[0];

        // Then
        Assert.Equal(PaletteCatalog.RecentChats, recent.Items.Count);
    }

    [Fact]
    public void Given_webhook_and_cron_chats_When_nothing_is_typed_Then_neither_is_in_recents_but_both_can_be_found_by_typing()
    {
        // Given
        var snapshot = Snapshot(false, false, Machine("local", "This device", true, false, null, Agent("default", "Hermes", true,
            Row("h1", "Deploy hook", 1, source: "webhook"), Row("c1", "Nightly digest", 2, source: "cron"), Row("a1", "Plain chat", 30))));
        var items = PaletteCatalog.Build(snapshot);

        // When
        var recent = PaletteCatalog.Recents(items)[0].Items;
        var typed = PaletteCatalog.Rank(items, FuzzyQuery.Parse("digest")).Single(s => s.Heading == "Chats").Items;

        // Then
        Assert.Equal(["Plain chat"], recent.Select(i => i.Title));
        Assert.Equal("cron", Assert.Single(typed).Source);
    }

    [Fact]
    public void Given_a_closed_tab_When_asking_the_store_Then_reopen_is_available_until_it_is_reopened()
    {
        // Given
        var tabs = new TabStore();
        var tab = tabs.OpenSession(new SessionRef("default", "a"), "a");

        // When / Then
        Assert.False(tabs.CanReopen);
        tabs.Close(tab.Id);
        Assert.True(tabs.CanReopen);
        tabs.ReopenClosed();
        Assert.False(tabs.CanReopen);
    }
}
