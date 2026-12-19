using System.Diagnostics;
using Mercury.Core.Chat;
using Mercury.Core.CommandCenter;
using Mercury.Core.Sessions;
using Mercury.Core.Tabs;

namespace Mercury.Tests;

public class CommandPaletteStateTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private sealed class Host : IPaletteHost
    {
        public readonly List<string> Calls = [];
        public void OpenChat(SessionRef chat, string title, bool newWindow) => Calls.Add($"open {chat.Gateway}/{chat.Profile}/{chat.SessionId} '{title}' window={newWindow}");
        public void NewChat(string gateway, string? agent) => Calls.Add($"new {gateway}/{agent ?? "-"}");
        public void OpenAgentPage(string gateway, string agent, string? area = null, string? panel = null) => Calls.Add($"agent {gateway}/{agent} {area}/{panel}");
        public void Run(PaletteAction action, PaletteItem item) => Calls.Add($"run {action} {item.Gateway}");
    }

    private sealed class Machine(string id, bool online = true) : ISearchMachine
    {
        public string Id { get; } = id;
        public string Label { get; } = id;
        public bool Online { get; } = online;
        public string? OfflineReason => "asleep";
        public IReadOnlyList<SearchHit> Hits = [];
        public int Asked;
        public Task<IReadOnlyList<SearchHit>> SearchAsync(string query, CancellationToken ct) { Interlocked.Increment(ref Asked); return Task.FromResult(Hits); }
    }

    private static PaletteSnapshot Snapshot() => PaletteCatalogTests.Snapshot(false, false,
        PaletteCatalogTests.Machine("local", "This device", true, false, null,
            PaletteCatalogTests.Agent("default", "Hermes", true,
                PaletteCatalogTests.Row("a1", "Fix login bug", 5), PaletteCatalogTests.Row("m1", "Room thread", 2, source: "matrix"))),
        PaletteCatalogTests.Machine("remote1", "Studio", true, false, null,
            PaletteCatalogTests.Agent("default", "Hermes", true, PaletteCatalogTests.Row("r1", "Deploy script", 10, gateway: "remote1"))));

    private static (CommandPaletteState State, Host Host, Machine Local) Make(PaletteSnapshot? snapshot = null, params Machine[] extra)
    {
        var host = new Host();
        var local = new Machine("local");
        var search = new ContentSearch(() => [local, .. extra], delay: (_, _) => Task.CompletedTask);
        return (new CommandPaletteState(() => snapshot ?? Snapshot(), search, host), host, local);
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 300 && !done(); i++) await Task.Delay(10);
        Assert.True(done(), "timed out waiting");
    }

    [Fact]
    public void Given_the_palette_is_closed_When_it_opens_Then_recent_chats_across_machines_show_first_with_the_newest_highlighted()
    {
        // Given
        var (state, _, _) = Make();

        // When
        state.Open();

        // Then
        var view = state.View;
        Assert.True(view.IsOpen);
        Assert.Equal("Recent chats", view.Sections[0].Heading);
        Assert.Equal(["Room thread", "Fix login bug", "Deploy script"], view.Sections[0].Items.Select(i => i.Title));
        Assert.Equal("Room thread", view.Active!.Title);
    }

    [Fact]
    public async Task Given_a_typed_title_When_filtering_Then_no_machine_is_asked_for_the_titles_and_the_content_search_waits_for_its_own_pause()
    {
        // Given
        var (state, _, local) = Make();
        state.Open();

        // When
        state.SetQuery("deploy");

        // Then: the title match is there at once, from memory
        Assert.Equal("Deploy script", state.View.Sections.Single(s => s.Heading == "Chats").Items.Single().Title);
        await Until(() => !state.View.SearchStatus?.StartsWith("Searching") ?? true);
        Assert.Equal(1, local.Asked);
    }

    [Fact]
    public void Given_a_matrix_chat_highlighted_When_pressing_Enter_Then_the_host_opens_that_chat_through_the_normal_open_path_and_the_palette_closes()
    {
        // Given
        var (state, host, _) = Make();
        state.Open();
        state.SetQuery("room thread");

        // When
        var problem = state.Activate();

        // Then
        Assert.Null(problem);
        Assert.Equal(["open local/default/m1 'Room thread' window=False"], host.Calls);
        Assert.False(state.IsOpen);
    }

    [Fact]
    public void Given_a_chat_highlighted_When_pressing_Command_Enter_Then_it_opens_in_a_window_of_its_own()
    {
        // Given
        var (state, host, _) = Make();
        state.Open();
        state.SetQuery("deploy");

        // When
        state.Activate(inWindow: true);

        // Then
        Assert.Equal(["open remote1/default/r1 'Deploy script' window=True"], host.Calls);
    }

    [Fact]
    public void Given_a_messaging_chat_opened_from_the_palette_When_its_tab_is_made_Then_it_is_the_stored_session_in_one_tab_and_the_composer_stays_guarded()
    {
        // Given: the palette's open path is ChatOpening.Open, the chats panel's too
        var tabs = new TabStore();
        var row = PaletteCatalogTests.Row("m1", "Room thread", 2, source: "matrix");
        var item = PaletteCatalog.Build(PaletteCatalogTests.Snapshot(false, false,
            PaletteCatalogTests.Machine("local", "This device", true, false, null, PaletteCatalogTests.Agent("default", "Hermes", true, row)))).Single(i => i.Title == "Room thread");

        // When
        var tab = ChatOpening.Open(tabs, _ => false, item.Chat!, item.Title);
        var again = ChatOpening.Open(tabs, _ => false, item.Chat!, item.Title);
        var session = new ChatSession(new FakeRpc(), "default", "m1", true);
        session.ApplyListing(row);

        // Then
        Assert.Equal(item.Chat, tab!.Session);
        Assert.Equal(tab.Id, again!.Id);
        Assert.Single(tabs.Tabs);
        Assert.True(session.ComposerGuarded);
    }

    [Fact]
    public void Given_a_chat_whose_own_window_is_open_When_opening_it_Then_the_window_comes_forward_and_no_tab_is_made()
    {
        // Given
        var tabs = new TabStore();
        var chat = new SessionRef("default", "a1");
        SessionRef? focused = null;

        // When
        var tab = ChatOpening.Open(tabs, s => { focused = s; return true; }, chat, "Fix login bug");

        // Then
        Assert.Null(tab);
        Assert.Equal(chat, focused);
        Assert.Empty(tabs.Tabs);
    }

    [Fact]
    public void Given_a_row_that_cannot_run_When_pressing_Enter_Then_the_palette_stays_open_names_why_and_the_host_is_not_called()
    {
        // Given
        var (state, host, _) = Make();
        state.Open();
        state.SetQuery("stop response");

        // When
        var problem = state.Activate();

        // Then
        Assert.Equal("No reply is running in this chat.", problem);
        Assert.True(state.IsOpen);
        Assert.Empty(host.Calls);
        Assert.Equal("No reply is running in this chat.", state.View.Hint);
    }

    [Fact]
    public void Given_an_agent_row_When_pressing_Enter_Then_its_page_opens_and_its_archive_action_opens_the_archived_panel()
    {
        // Given
        var (state, host, _) = Make();
        state.Open();

        // When
        state.SetQuery("studio");
        var agent = state.View.Rows.First(r => r.Kind == PaletteKind.Agent);
        state.Activate(agent.Id);
        state.Open();
        state.SetQuery("archived chats");
        state.Activate(state.View.Rows.First(r => r.Action == PaletteAction.ArchivedChats && r.Gateway == "remote1").Id);

        // Then
        Assert.Equal(["agent remote1/default /", "agent remote1/default archive/archived-chats"], host.Calls);
    }

    [Fact]
    public void Given_new_chat_actions_When_activated_Then_the_default_agent_here_or_the_named_agent_on_its_machine_starts_a_chat()
    {
        // Given
        var (state, host, _) = Make();
        state.Open();

        // When
        state.SetQuery("new chat");
        state.Activate(state.View.Rows.First(r => r.Action == PaletteAction.NewChat).Id);
        state.Open();
        state.SetQuery("new chat with hermes studio");
        state.Activate(state.View.Rows.First(r => r.Action == PaletteAction.NewChatWith && r.Gateway == "remote1").Id);

        // Then
        Assert.Equal(["new local/-", "new remote1/default"], host.Calls);
    }

    [Fact]
    public void Given_the_other_actions_When_activated_Then_the_host_runs_them_with_their_machine()
    {
        // Given
        var (state, host, _) = Make();
        state.Open();
        state.SetQuery("settings");

        // When
        state.Activate();

        // Then
        Assert.Equal(["run OpenSettings local"], host.Calls);
    }

    [Fact]
    public void Given_rows_When_moving_with_arrows_Home_and_End_Then_the_highlight_wraps_and_jumps()
    {
        // Given
        var (state, _, _) = Make();
        state.Open();
        var rows = state.View.Rows;

        // When / Then
        state.Move(-1);
        Assert.Equal(rows[^1].Id, state.View.ActiveId);
        state.Move(1);
        Assert.Equal(rows[0].Id, state.View.ActiveId);
        state.Last();
        Assert.Equal(rows[^1].Id, state.View.ActiveId);
        state.First();
        Assert.Equal(rows[0].Id, state.View.ActiveId);
        state.Hover(rows[2].Id);
        Assert.Equal(rows[2].Id, state.View.ActiveId);
        state.Move(1);
        Assert.Equal(rows[3].Id, state.View.ActiveId);
    }

    [Fact]
    public void Given_a_highlight_When_the_query_changes_Then_the_best_match_is_highlighted_again()
    {
        // Given
        var (state, _, _) = Make();
        state.Open();
        state.Last();

        // When: the last row (Deploy script) still matches "t", but "Room thread" matches better (a word starts with it)
        state.SetQuery("t");

        // Then
        Assert.Contains(state.View.Rows, r => r.Title == "Deploy script");
        Assert.Equal("Room thread", state.View.Active!.Title);
    }

    [Fact]
    public async Task Given_a_content_hit_When_it_arrives_Then_it_shows_under_search_all_chats_labelled_with_agent_and_machine_and_opens_the_chat()
    {
        // Given
        var (state, host, local) = Make();
        local.Hits = [new SearchHit("local", "default", "old9", "Rome trip", "book the >>>flight<<<", null, "user", PaletteCatalogTests.Now.AddDays(-9), false)];
        state.Open();

        // When
        state.SetQuery("flight");
        await Until(() => state.View.Rows.Any(r => r.Kind == PaletteKind.Hit));

        // Then
        var section = state.View.Sections.Last();
        Assert.Equal(CommandPaletteState.SearchHeading, section.Heading);
        var hit = Assert.Single(section.Items);
        Assert.Equal("Hermes · This device", hit.Detail);
        Assert.Contains(">>>flight<<<", hit.Snippet);
        state.Activate(hit.Id);
        Assert.Equal(["open local/default/old9 'Rome trip' window=False"], host.Calls);
    }

    [Fact]
    public async Task Given_a_hit_for_a_chat_the_title_matches_already_show_When_merging_Then_it_appears_once_as_the_title_row()
    {
        // Given
        var (state, _, local) = Make();
        local.Hits = [new SearchHit("local", "default", "a1", "Fix login bug", ">>>login<<<", null, null, PaletteCatalogTests.Now, false)];
        state.Open();

        // When
        state.SetQuery("login");
        await Until(() => !(state.View.SearchStatus?.StartsWith("Searching") ?? false));

        // Then
        Assert.Single(state.View.Rows, r => r.Chat == new SessionRef("default", "a1"));
    }

    [Fact]
    public async Task Given_an_offline_machine_When_searching_contents_Then_a_note_says_it_was_not_searched_and_the_others_still_answer()
    {
        // Given
        var (state, _, local) = Make(null, new Machine("studio", online: false));
        local.Hits = [new SearchHit("local", "default", "old9", "Rome trip", ">>>flight<<<", null, null, PaletteCatalogTests.Now, false)];
        state.Open();

        // When
        state.SetQuery("flight");
        await Until(() => state.View.SearchNotes.Count > 0 && state.View.Rows.Any(r => r.Kind == PaletteKind.Hit));

        // Then
        Assert.Equal(["studio is offline; its chats weren't searched."], state.View.SearchNotes);
    }

    [Fact]
    public async Task Given_nothing_matches_anywhere_When_the_search_ends_Then_the_section_says_so()
    {
        // Given
        var (state, _, _) = Make();
        state.Open();

        // When
        state.SetQuery("zzzz");
        await Until(() => state.View.SearchStatus is { } s && s.StartsWith("No chat"));

        // Then
        Assert.Equal("No chat's contents match “zzzz”.", state.View.SearchStatus);
        Assert.Equal(CommandPaletteState.SearchHeading, state.View.Sections.Single().Heading);
    }

    [Fact]
    public async Task Given_a_hit_highlighted_When_reading_the_hint_Then_it_says_the_match_is_not_marked_in_the_transcript()
    {
        // Given
        var (state, _, local) = Make();
        local.Hits = [new SearchHit("local", "default", "old9", "Rome trip", ">>>flight<<<", null, null, PaletteCatalogTests.Now, false)];
        state.Open();

        // When
        state.SetQuery("flight");
        await Until(() => state.View.Active?.Kind == PaletteKind.Hit);

        // Then
        Assert.Equal(CommandPaletteState.HitHint, state.View.Hint);
    }

    [Fact]
    public async Task Given_search_results_on_screen_When_the_palette_closes_Then_the_query_and_hits_are_gone_and_reopening_starts_empty()
    {
        // Given
        var (state, _, local) = Make();
        local.Hits = [new SearchHit("local", "default", "old9", "Rome trip", ">>>flight<<<", null, null, PaletteCatalogTests.Now, false)];
        state.Open();
        state.SetQuery("flight");
        await Until(() => state.View.Rows.Any(r => r.Kind == PaletteKind.Hit));

        // When
        state.Close();
        state.Open();

        // Then
        Assert.Equal("", state.View.Query);
        Assert.DoesNotContain(state.View.Rows, r => r.Kind == PaletteKind.Hit);
    }

    [Fact]
    public void Given_hundreds_of_chats_When_opening_and_typing_Then_each_step_stays_under_fifty_milliseconds()
    {
        // Given
        var rows = Enumerable.Range(0, 600).Select(i => PaletteCatalogTests.Row($"c{i}", $"Chat number {i} about topic {i % 17}", i)).ToArray();
        var snapshot = PaletteCatalogTests.Snapshot(false, false, PaletteCatalogTests.Machine("local", "This device", true, false, null,
            PaletteCatalogTests.Agent("default", "Hermes", true, rows)));
        var (state, _, _) = Make(snapshot);
        state.Open();
        state.Close();

        // When
        var clock = Stopwatch.StartNew();
        state.Open();
        var open = clock.Elapsed;
        var worst = TimeSpan.Zero;
        foreach (var typed in new[] { "c", "ch", "cha", "chat n", "chat number 5", "topic 3" })
        {
            clock.Restart();
            state.SetQuery(typed);
            worst = worst > clock.Elapsed ? worst : clock.Elapsed;
        }

        // Then
        output.WriteLine($"600 chats: open {open.TotalMilliseconds:0.00} ms, slowest keystroke {worst.TotalMilliseconds:0.00} ms");
        Assert.True(open < TimeSpan.FromMilliseconds(50), $"open took {open.TotalMilliseconds:0.0} ms");
        Assert.True(worst < TimeSpan.FromMilliseconds(50), $"a keystroke took {worst.TotalMilliseconds:0.0} ms");
    }
}
