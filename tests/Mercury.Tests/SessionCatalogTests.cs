using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Mercury.Core.Sessions;

namespace Mercury.Tests;

/// <summary>A scripted session source: tests set each profile's rows and status and count the fetches.</summary>
internal sealed class FakeSessionSource : ISessionSource
{
    public List<ProfileInfo> Profiles { get; } = [];
    public ConcurrentDictionary<string, List<SessionRow>> Rows { get; } = new();
    public ConcurrentDictionary<string, List<SessionRow>> Sourced { get; } = new();
    public bool MessagingCapped { get; set; }
    public ConcurrentDictionary<string, Dictionary<string, SessionStatus>> Status { get; } = new();
    public ConcurrentDictionary<string, int> Fetches { get; } = new();
    public ConcurrentDictionary<string, int> LastLimit { get; } = new();
    public ConcurrentDictionary<string, string?> LastEtag { get; } = new();
    public HashSet<string> Failing { get; } = [];
    public TaskCompletionSource? Gate { get; set; }

    public ProfileInfo Add(string name, params SessionRow[] rows)
    {
        var p = new ProfileInfo(name, "/h/" + name, name, "red", name == "default", false);
        Profiles.Add(p);
        Rows[name] = [.. rows];
        return p;
    }

    /// <summary>A bot agent: Bot Mode has touched it (and its Bot Chat, when <paramref name="chat"/> is given, exists).</summary>
    public ProfileInfo Add(string name, bool bot, BotChatInfo? chat = null, SessionRow[]? rows = null)
    {
        var p = new ProfileInfo(name, "/h/" + name, name, "red", name == "default", false) { IsBot = bot, BotChat = chat };
        Profiles.Add(p);
        Rows[name] = [.. rows ?? []];
        return p;
    }

    public static SessionRow Row(string profile, string id, string? title = null, int minutesAgo = 0) =>
        new(profile, id, title ?? id, null, "gui", DateTimeOffset.UnixEpoch.AddDays(20000).AddMinutes(-minutesAgo), 2, false, false);

    public Task<IReadOnlyList<ProfileInfo>> ListProfilesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<ProfileInfo>>([.. Profiles]);

    public async Task<SidebarPage> ListSessionsAsync(ProfileInfo profile, int limit, string? etag, CancellationToken ct)
    {
        Fetches.AddOrUpdate(profile.Name, 1, (_, n) => n + 1);
        LastLimit[profile.Name] = limit;
        LastEtag[profile.Name] = etag;
        // What the server holds when the request arrives; a change made while the fetch is parked is not in it.
        var rows = Rows[profile.Name].Select(r => r with { }).ToList();
        if (Gate is { } gate) await gate.Task.WaitAsync(ct);
        if (Failing.Contains(profile.Name)) throw new InvalidOperationException("boom");
        var tag = string.Join(",", rows.Select(r => r.Id + r.Title));
        if (etag == tag && !NeverNotModified) return new SidebarPage([], tag, true, false, null);
        return new SidebarPage([.. rows.Take(limit)], tag, false, rows.Count > limit, rows.Count)
        {
            Sourced = Sourced.TryGetValue(profile.Name, out var sourced) ? [.. sourced] : [],
            MessagingCapped = MessagingCapped,
        };
    }

    /// <summary>Answers in full even when the ETag still holds, as a server without ETags does.</summary>
    public bool NeverNotModified { get; set; }

    public Task<IReadOnlyDictionary<string, SessionStatus>> ActiveAsync(ProfileInfo profile, CancellationToken ct) =>
        Task.FromResult<IReadOnlyDictionary<string, SessionStatus>>(Status.TryGetValue(profile.Name, out var s) ? new Dictionary<string, SessionStatus>(s) : []);
}

public class SessionCatalogTests
{
    private static async Task<(FakeSessionSource Source, SessionCatalog Catalog)> LoadedAsync(Action<FakeSessionSource> setup)
    {
        var source = new FakeSessionSource();
        setup(source);
        var catalog = new SessionCatalog(source, TimeSpan.FromMilliseconds(20));
        await catalog.LoadAsync();
        return (source, catalog);
    }

    [Fact]
    public async Task Given_an_agent_created_elsewhere_after_the_list_loaded_When_the_roster_refreshes_Then_its_card_appears_with_its_chats()
    {
        // Given
        var (source, catalog) = await LoadedAsync(s => s.Add("default", FakeSessionSource.Row("default", "a")));
        source.Add("newbot", FakeSessionSource.Row("newbot", "n1"));

        // When
        await catalog.RefreshRosterAsync();
        await catalog.WhenIdleAsync();

        // Then
        Assert.Equal(["default", "newbot"], catalog.Profiles.Select(p => p.Profile.Name));
        Assert.Equal(["n1"], catalog.Find("newbot")!.Rows.Select(r => r.Id));
    }

    [Fact]
    public async Task Given_an_agent_deleted_elsewhere_When_the_roster_refreshes_Then_its_card_goes_and_the_others_keep_their_rows()
    {
        // Given
        var (source, catalog) = await LoadedAsync(s =>
        {
            s.Add("default", FakeSessionSource.Row("default", "a"));
            s.Add("gone", FakeSessionSource.Row("gone", "g"));
        });
        source.Profiles.RemoveAll(p => p.Name == "gone");
        var fetchesBefore = source.Fetches.GetValueOrDefault("default");

        // When
        await catalog.RefreshRosterAsync();
        await catalog.WhenIdleAsync();

        // Then
        Assert.Equal(["default"], catalog.Profiles.Select(p => p.Profile.Name));
        Assert.Equal(["a"], catalog.Find("default")!.Rows.Select(r => r.Id));
        Assert.Equal(fetchesBefore, source.Fetches.GetValueOrDefault("default"));
    }

    [Fact]
    public async Task Given_two_profiles_When_loading_Then_each_shows_its_own_rows_newest_first()
    {
        // Given / When
        var (_, catalog) = await LoadedAsync(s =>
        {
            s.Add("default", FakeSessionSource.Row("default", "a", minutesAgo: 1), FakeSessionSource.Row("default", "b", minutesAgo: 5));
            s.Add("work", FakeSessionSource.Row("work", "w"));
        });

        // Then
        Assert.Equal(["a", "b"], catalog.Find("default")!.Rows.Select(r => r.Id));
        Assert.Equal(["w"], catalog.Find("work")!.Rows.Select(r => r.Id));
        Assert.True(catalog.Find("work")!.Loaded);
    }

    [Fact]
    public async Task Given_events_spaced_inside_the_debounce_window_When_they_settle_Then_the_profile_is_fetched_once()
    {
        // Given
        var source = new FakeSessionSource();
        source.Add("default", FakeSessionSource.Row("default", "a"));
        var catalog = new SessionCatalog(source, TimeSpan.FromSeconds(1));
        await catalog.LoadAsync();
        var before = source.Fetches["default"];

        // When
        for (var i = 0; i < 4; i++)
        {
            catalog.OnSessionsChanged(["default"]);
            await Task.Delay(20);
        }
        await catalog.WhenIdleAsync();

        // Then
        Assert.Equal(before + 1, source.Fetches["default"]);
    }

    [Fact]
    public async Task Given_a_full_answer_identical_to_what_is_shown_When_refreshing_Then_the_rows_stay_the_same_and_nothing_is_raised()
    {
        // Given
        var (source, catalog) = await LoadedAsync(s => s.Add("default", FakeSessionSource.Row("default", "a"), FakeSessionSource.Row("default", "b")));
        source.NeverNotModified = true;
        var rowsBefore = catalog.Find("default")!.Rows;
        var raised = 0;
        catalog.Changed += () => raised++;

        // When
        catalog.OnSessionsChanged(["default"]);
        await Task.Delay(5);
        await catalog.WhenIdleAsync();

        // Then
        Assert.True(rowsBefore == catalog.Find("default")!.Rows);
        Assert.Equal(0, raised);
    }

    [Fact]
    public async Task Given_a_burst_of_change_events_When_they_settle_Then_the_profile_is_fetched_once_more_not_once_each()
    {
        // Given
        var (source, catalog) = await LoadedAsync(s => s.Add("default", FakeSessionSource.Row("default", "a")));
        var before = source.Fetches["default"];

        // When
        for (var i = 0; i < 10; i++) catalog.OnSessionsChanged(["default"]);
        await Task.Delay(5);
        await catalog.WhenIdleAsync();

        // Then
        Assert.Equal(before + 1, source.Fetches["default"]);
    }

    [Fact]
    public async Task Given_a_change_for_one_profile_When_it_settles_Then_other_profiles_are_not_fetched()
    {
        // Given
        var (source, catalog) = await LoadedAsync(s => { s.Add("default"); s.Add("work"); });
        var workBefore = source.Fetches["work"];

        // When
        catalog.OnSessionsChanged(["default"]);
        await Task.Delay(5);
        await catalog.WhenIdleAsync();

        // Then
        Assert.Equal(workBefore, source.Fetches["work"]);
    }

    [Fact]
    public async Task Given_an_empty_change_event_When_it_settles_Then_every_profile_refreshes()
    {
        // Given
        var (source, catalog) = await LoadedAsync(s => { s.Add("default"); s.Add("work"); });
        var (d, w) = (source.Fetches["default"], source.Fetches["work"]);

        // When
        catalog.OnSessionsChanged([]);
        await Task.Delay(5);
        await catalog.WhenIdleAsync();

        // Then
        Assert.Equal((d + 1, w + 1), (source.Fetches["default"], source.Fetches["work"]));
    }

    [Fact]
    public async Task Given_a_change_arrives_during_a_fetch_When_it_finishes_Then_one_more_fetch_picks_the_change_up()
    {
        // Given
        var (source, catalog) = await LoadedAsync(s => s.Add("default", FakeSessionSource.Row("default", "a")));
        source.Gate = new TaskCompletionSource();
        catalog.OnSessionsChanged(["default"]);
        await Task.Delay(60); // the debounce has run; the fetch is parked on the gate
        source.Rows["default"].Insert(0, FakeSessionSource.Row("default", "new"));

        // When
        catalog.OnSessionsChanged(["default"]);
        catalog.OnSessionsChanged(["default"]);
        source.Gate.SetResult();
        await catalog.WhenIdleAsync();

        // Then
        Assert.Equal(["new", "a"], catalog.Find("default")!.Rows.Select(r => r.Id));
    }

    [Fact]
    public async Task Given_a_loaded_profile_When_refreshing_Then_the_last_etag_is_sent_and_a_304_keeps_the_same_rows()
    {
        // Given
        var (source, catalog) = await LoadedAsync(s => s.Add("default", FakeSessionSource.Row("default", "a")));
        var rowsBefore = catalog.Find("default")!.Rows;
        var raised = 0;
        catalog.Changed += () => raised++;

        // When
        catalog.OnSessionsChanged(["default"]);
        await Task.Delay(5);
        await catalog.WhenIdleAsync();

        // Then
        Assert.Equal("aa", source.LastEtag["default"]);
        Assert.True(rowsBefore == catalog.Find("default")!.Rows);
        Assert.Equal(0, raised);
    }

    [Fact]
    public async Task Given_one_row_retitled_When_refreshing_Then_unchanged_rows_keep_their_instances()
    {
        // Given
        var (source, catalog) = await LoadedAsync(s => s.Add("default", FakeSessionSource.Row("default", "a"), FakeSessionSource.Row("default", "b")));
        var b = catalog.Find("default")!.Rows[1];
        source.Rows["default"][0] = source.Rows["default"][0] with { Title = "Renamed" };

        // When
        catalog.OnSessionsChanged(["default"]);
        await Task.Delay(5);
        await catalog.WhenIdleAsync();

        // Then
        Assert.Equal("Renamed", catalog.Find("default")!.Rows[0].Title);
        Assert.Same(b, catalog.Find("default")!.Rows[1]);
    }

    [Fact]
    public async Task Given_a_full_first_page_When_loading_more_Then_a_larger_window_is_fetched_without_the_old_etag()
    {
        // Given
        var rows = Enumerable.Range(0, SessionCatalog.PageSize + 5).Select(i => FakeSessionSource.Row("default", $"s{i}", minutesAgo: i)).ToArray();
        var (source, catalog) = await LoadedAsync(s => s.Add("default", rows));
        Assert.True(catalog.Find("default")!.Truncated);

        // When
        await catalog.LoadMoreAsync("default");
        await catalog.WhenIdleAsync();

        // Then
        Assert.Equal(SessionCatalog.PageSize * 2, source.LastLimit["default"]);
        Assert.Null(source.LastEtag["default"]);
        Assert.Equal(SessionCatalog.PageSize + 5, catalog.Find("default")!.Rows.Length);
        Assert.False(catalog.Find("default")!.Truncated);
    }

    [Fact]
    public async Task Given_a_loaded_profile_When_a_refresh_fails_Then_its_rows_stay_and_the_error_is_shown()
    {
        // Given
        var (source, catalog) = await LoadedAsync(s => s.Add("default", FakeSessionSource.Row("default", "a")));
        source.Failing.Add("default");

        // When
        catalog.OnSessionsChanged(["default"]);
        await Task.Delay(5);
        await catalog.WhenIdleAsync();

        // Then
        Assert.Equal(["a"], catalog.Find("default")!.Rows.Select(r => r.Id));
        Assert.Equal("boom", catalog.Find("default")!.Error);
    }

    [Fact]
    public async Task Given_a_session_starts_working_When_status_is_polled_Then_the_profile_reports_it_working()
    {
        // Given
        var (source, catalog) = await LoadedAsync(s => s.Add("default", FakeSessionSource.Row("default", "a")));
        source.Status["default"] = new() { ["a"] = SessionStatus.Working };

        // When
        await catalog.RefreshStatusAsync();

        // Then
        Assert.Equal(SessionStatus.Working, catalog.Find("default")!.StatusOf("a"));
        Assert.Equal(1, catalog.Find("default")!.WorkingCount);
    }

    [Fact]
    public async Task Given_status_unchanged_When_polled_Then_no_change_is_raised()
    {
        // Given
        var (source, catalog) = await LoadedAsync(s => s.Add("default", FakeSessionSource.Row("default", "a")));
        source.Status["default"] = new() { ["a"] = SessionStatus.Working };
        await catalog.RefreshStatusAsync();
        var raised = 0;
        catalog.Changed += () => raised++;

        // When
        await catalog.RefreshStatusAsync();

        // Then
        Assert.Equal(0, raised);
    }
}

public class ChatsServiceTests
{
    [Fact]
    public void Given_a_sessions_changed_payload_When_reading_it_Then_every_named_profile_is_returned_once()
    {
        // Given
        var payload = JsonNode.Parse("""{"profiles":["default","work"],"changes":[{"profile":"work","seq":3},{"profile":"khost","seq":1}]}""");

        // When
        var profiles = ChatsService.ChangedProfiles(payload);

        // Then
        Assert.Equal(["default", "khost", "work"], profiles.Order());
    }

    [Fact]
    public void Given_the_legacy_empty_payload_When_reading_it_Then_no_profile_is_named_so_all_refresh()
    {
        // Given
        var payload = JsonNode.Parse("{}");

        // When
        var profiles = ChatsService.ChangedProfiles(payload);

        // Then
        Assert.Empty(profiles);
    }
}

public class GatewaySessionSourceTests
{
    [Fact]
    public void Given_a_roster_When_parsing_Then_labels_follow_the_reference_order_hidden_agents_drop_and_default_comes_first()
    {
        // Given
        var roster = JsonNode.Parse("""
            {"profiles":[
              {"name":"zeta","path":"/h/z","display_name":"Zed Display","ui_meta":{"hermes-bots":{"title":"Zed Bot","color":"hsl(1 2% 3%)"}}},
              {"name":"alpha","path":"/h/a","display_name":"Alpha Display"},
              {"name":"ghost","path":"/h/g","ui_meta":{"hermes-bots":{"hidden":true}}},
              {"name":"default","path":"/h","is_default":true,"display_name":""},
              {"name":"plain","path":"/h/p","has_avatar":true}
            ]}
            """);

        // When
        var profiles = GatewaySessionSource.ParseProfiles(roster);

        // Then
        Assert.Equal(["Hermes", "Alpha Display", "plain", "Zed Bot"], profiles.Select(p => p.Label));
        Assert.Equal("hsl(1 2% 3%)", profiles.Single(p => p.Name == "zeta").Color);
        Assert.Equal(ProfileInfo.FallbackColor("alpha"), profiles.Single(p => p.Name == "alpha").Color);
        Assert.True(profiles.Single(p => p.Name == "plain").HasAvatar);
    }

    [Fact]
    public void Given_a_sidebar_answer_When_parsing_Then_rows_truncation_and_total_come_through()
    {
        // Given
        var body = JsonNode.Parse("""
            {"recents":{"sessions":[
               {"id":"s1","title":null,"preview":"first prompt","source":"gui","last_active":1767000100.5,"message_count":12,"pinned":true,"unread":true,"profile":"work"},
               {"id":"s2","title":"Titled","started_at":1767000000,"message_count":3}
             ],"profiles_truncated":{"work":true},"profiles_usage":{"work":{"sessions":87}}}}
            """);

        // When
        var page = GatewaySessionSource.ParseSidebar(body, "work");

        // Then
        Assert.Equal(["first prompt", "Titled"], page.Rows.Select(r => r.DisplayTitle));
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1767000100500), page.Rows[0].LastActive);
        Assert.Equal((true, true, 12), (page.Rows[0].Pinned, page.Rows[0].Unread, page.Rows[0].MessageCount));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1767000000), page.Rows[1].LastActive);
        Assert.Equal("work", page.Rows[1].Profile);
        Assert.Equal((true, 87), (page.Truncated, page.Total));
    }

    [Fact]
    public void Given_a_compaction_continuation_and_a_branch_When_parsing_Then_only_the_continuation_reads_as_compacted()
    {
        // Given
        var body = JsonNode.Parse("""
            {"recents":{"sessions":[
               {"id":"tip","title":"Long chat","continuation_kind":"compression","_lineage_root_id":"root","_lineage_ids":["root","tip"]},
               {"id":"b1","title":"Long chat #2","_branched_from":"tip","parent_session_id":"tip"},
               {"id":"other","title":"Odd","continuation_kind":"rotation"}
             ]}}
            """);

        // When
        var page = GatewaySessionSource.ParseSidebar(body, "work");

        // Then
        Assert.Equal([true, false, false], page.Rows.Select(r => r.Compacted));
    }

    [Fact]
    public void Given_a_failed_sidebar_slice_When_parsing_Then_it_throws_instead_of_showing_no_sessions()
    {
        // Given
        var body = JsonNode.Parse("""{"recents":{"failed":true,"retry":true},"profiles_failed":{"work":{"error":"db locked"}}}""");

        // When
        var error = Record.Exception(() => GatewaySessionSource.ParseSidebar(body, "work"));

        // Then
        Assert.Contains("db locked", error?.Message);
    }

    [Fact]
    public void Given_an_active_list_When_parsing_Then_only_busy_sessions_are_kept_with_their_status()
    {
        // Given
        var result = JsonNode.Parse("""{"sessions":[{"id":"a","status":"working"},{"id":"b","status":"waiting"},{"id":"c","status":"starting"},{"id":"d","status":"idle"}]}""");

        // When
        var status = GatewaySessionSource.ParseActive(result);

        // Then
        Assert.Equal(3, status.Count);
        Assert.Equal((SessionStatus.Working, SessionStatus.Waiting, SessionStatus.Starting), (status["a"], status["b"], status["c"]));
    }

    [Fact]
    public void Given_a_title_preview_or_neither_When_displaying_Then_title_wins_then_preview_then_new_chat()
    {
        // Given
        SessionRow Row(string? t, string? p) => new("d", "x", t, p, null, default, 0, false, false);

        // When / Then
        Assert.Equal(("T", "P", "New chat"), (Row("T", "P").DisplayTitle, Row(" ", "P").DisplayTitle, Row(null, "").DisplayTitle));
    }
}
