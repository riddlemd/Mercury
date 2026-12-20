using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;
using Mercury.Core.Sessions;
using Mercury.Core.Shell;
using Mercury.Core.Tabs;

namespace Mercury.Tests;

/// <summary>Chat sources in the chats panel: what the sidebar read asks for, how rows split into the person's own chats
/// and source groups, and how a group is labelled.</summary>
public class ChatSourcesTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddDays(20000);

    private static JsonObject SidebarRow(string id, string source, int minutesAgo = 0, string? model = null, string? origin = null) => new()
    {
        ["id"] = id, ["source"] = source, ["title"] = id, ["last_active"] = Now.AddMinutes(-minutesAgo).ToUnixTimeSeconds(),
        ["message_count"] = 2, ["model"] = model, ["origin_json"] = origin,
    };

    private static SessionRow Row(string id, string source, int minutesAgo = 0, ChatOrigin? origin = null) =>
        new("default", id, id, null, source, Now.AddMinutes(-minutesAgo), 2, false, false) { Origin = origin };

    private const string GroupOrigin = """{"platform":"matrix","chat_id":"!room","chat_name":"Agents","chat_type":"group","user_id":"@bot1","user_name":"bot1","thread_id":"$t1"}""";

    [Fact]
    public void Given_the_sidebar_query_When_built_Then_recents_leave_out_cron_and_messaging_which_come_in_their_own_slices()
    {
        // Given
        var profile = "work";

        // When
        var query = GatewaySessionSource.SidebarQuery(profile, 20);
        var args = query[(query.IndexOf('?') + 1)..].Split('&').Select(a => a.Split('=', 2)).ToDictionary(a => a[0], a => a[1]);

        // Then
        Assert.StartsWith("/api/profiles/sessions/sidebar?", query, StringComparison.Ordinal);
        Assert.Equal("work", args["recents_profile"]);
        Assert.Equal("20", args["recents_limit"]);
        var recentsExclude = args["recents_exclude"].Split(',');
        Assert.Equal(["acp", "cron", "kanban", "oneshot", "subagent", "tool"], recentsExclude.Take(6));
        Assert.Contains("matrix", recentsExclude);
        Assert.Contains("webhook", recentsExclude);
        Assert.Equal("50", args["cron_limit"]);
        Assert.Equal("100", args["messaging_limit"]);
        Assert.Equal(["cron", "acp", "cli", "codex", "desktop", "gateway", "kanban", "local", "oneshot", "tui"], args["messaging_exclude"].Split(','));
    }

    [Fact]
    public void Given_a_sidebar_answer_with_three_slices_When_parsed_Then_own_chats_are_rows_and_cron_and_messaging_are_sourced()
    {
        // Given
        var body = new JsonObject
        {
            ["recents"] = new JsonObject { ["sessions"] = new JsonArray(SidebarRow("app1", "desktop", model: "claude-x"), SidebarRow("stray", "telegram")) },
            ["cron"] = new JsonObject { ["sessions"] = new JsonArray(SidebarRow("run1", "cron")) },
            ["messaging"] = new JsonObject
            {
                ["sessions"] = new JsonArray(SidebarRow("mx1", "matrix", origin: GroupOrigin), SidebarRow("custom", "a2a"), SidebarRow("stray", "telegram")),
            },
        };

        // When
        var page = GatewaySessionSource.ParseSidebar(body, "default");

        // Then
        var own = Assert.Single(page.Rows);
        Assert.Equal("app1", own.Id);
        Assert.Equal("claude-x", own.Model);
        Assert.Null(own.Origin);
        Assert.Equal(["stray", "run1", "mx1"], page.Sourced.Select(r => r.Id));
        Assert.Equal("bot1", page.Sourced.Single(r => r.Id == "mx1").Origin?.UserName);
        Assert.False(page.MessagingCapped);
        Assert.False(page.CronCapped);
    }

    [Fact]
    public void Given_full_cron_and_messaging_slices_When_parsed_Then_both_read_as_capped()
    {
        // Given
        var body = new JsonObject
        {
            ["recents"] = new JsonObject { ["sessions"] = new JsonArray() },
            ["cron"] = new JsonObject { ["sessions"] = new JsonArray([.. Enumerable.Range(0, ChatSources.CronLimit).Select(i => (JsonNode)SidebarRow($"c{i}", "cron"))]) },
            ["messaging"] = new JsonObject { ["sessions"] = new JsonArray([.. Enumerable.Range(0, ChatSources.MessagingLimit).Select(i => (JsonNode)SidebarRow($"m{i}", "matrix"))]) },
        };

        // When
        var page = GatewaySessionSource.ParseSidebar(body, "default");

        // Then
        Assert.True(page.CronCapped);
        Assert.True(page.MessagingCapped);
        Assert.Equal(ChatSources.CronLimit + ChatSources.MessagingLimit, page.Sourced.Count);
    }

    [Fact]
    public void Given_rows_from_several_sources_When_grouped_Then_platforms_go_newest_first_then_webhooks_then_automations()
    {
        // Given
        var rows = new[]
        {
            Row("app", "desktop", 0), Row("mx2", "matrix", 60), Row("cron1", "cron", 1), Row("tg1", "telegram", 30), Row("mx1", "matrix", 5),
            Row("hook1", "webhook", 2), Row("dc1", "Discord", 300),
        };

        // When
        var groups = ChatSources.Groups(rows);

        // Then
        Assert.Equal(["matrix", "telegram", "discord", ChatSources.Webhooks, ChatSources.Automations], groups.Select(g => g.Id));
        Assert.Equal(["Matrix", "Telegram", "Discord", "Webhooks", "Automations"], groups.Select(g => g.Label));
        Assert.Equal(["mx1", "mx2"], groups[0].Rows.Select(r => r.Id));
        Assert.Equal(["hook1"], groups[3].Rows.Select(r => r.Id));
        Assert.Equal(["cron1"], groups[4].Rows.Select(r => r.Id));
        Assert.Equal(Now.AddMinutes(-5), groups[0].LastActive);
    }

    [Fact]
    public void Given_two_platforms_with_the_same_last_activity_When_grouped_Then_they_keep_a_stable_order_by_id()
    {
        // Given
        var rows = new[] { Row("s1", "slack", 5), Row("d1", "discord", 5) };

        // When
        var groups = ChatSources.Groups(rows);

        // Then
        Assert.Equal(["discord", "slack"], groups.Select(g => g.Id));
    }

    [Theory]
    [InlineData("matrix", "matrix", "matrix")]
    [InlineData(" Telegram ", "telegram", "telegram")]
    [InlineData("webhook", null, ChatSources.Webhooks)]
    [InlineData("cron", null, ChatSources.Automations)]
    [InlineData("desktop", null, null)]
    [InlineData("a2a", null, null)]
    [InlineData(null, null, null)]
    public void Given_a_source_When_classified_Then_only_people_platforms_guard_sending_and_webhooks_and_cron_get_their_own_groups(
        string? source, string? platform, string? group)
    {
        // Given
        var id = source;

        // When
        var (gotPlatform, gotGroup) = (ChatSources.MessagingPlatform(id), ChatSources.GroupOf(id));

        // Then
        Assert.Equal(platform, gotPlatform);
        Assert.Equal(group, gotGroup);
    }

    [Theory]
    [InlineData("matrix", "Matrix")]
    [InlineData("api_server", "API")]
    [InlineData("whatsapp_cloud", "WhatsApp")]
    [InlineData("my_custom-chat", "My Custom Chat")]
    [InlineData("automations", "Automations")]
    [InlineData("", "")]
    public void Given_a_source_id_When_labelled_Then_known_names_are_used_and_others_are_title_cased(string source, string label)
    {
        // Given
        var id = source;

        // When
        var got = ChatSources.Label(id);

        // Then
        Assert.Equal(label, got);
    }

    [Fact]
    public void Given_sources_When_asked_for_a_badge_Then_known_platforms_carry_a_colour_and_a_letter()
    {
        // Given
        var known = "telegram";

        // When
        var (color, letter, none) = (ChatSources.Color(known), ChatSources.Monogram(known), ChatSources.Color("a2a"));

        // Then
        Assert.Equal("#26A5E4", color);
        Assert.Equal("T", letter);
        Assert.Null(none);
        Assert.Equal("#0DBD8B", ChatSources.Color("Matrix"));
        Assert.Equal("?", ChatSources.Monogram(null));
    }

    [Fact]
    public void Given_messaging_rows_When_the_people_line_is_built_Then_it_names_the_sender_the_platform_and_the_room()
    {
        // Given
        var group = Row("g", "matrix", origin: ChatOrigin.Parse(GroupOrigin));
        var dm = Row("d", "telegram", origin: new ChatOrigin("Pat", "dm", "pat", false));
        var channel = Row("c", "discord", origin: new ChatOrigin("general", "channel", "sam", false));
        var thread = Row("t", "slack", origin: new ChatOrigin("Ops room", "thread", "lee", true));

        // When
        var lines = new[] { group, dm, channel, thread }.Select(ChatSources.PeopleLine).ToList();

        // Then
        Assert.Equal(["bot1 · Matrix #Agents", "pat · Telegram", "sam · Discord #general", "lee · Slack Ops room"], lines);
    }

    [Fact]
    public void Given_rows_that_name_no_sender_or_are_not_people_chats_When_the_people_line_is_built_Then_there_is_none()
    {
        // Given
        var noSender = Row("n", "matrix", origin: new ChatOrigin("Agents", "group", null, false));
        var webhook = Row("w", "webhook", origin: new ChatOrigin("hook", "dm", "ci", false));
        var app = Row("a", "desktop");

        // When
        var lines = new[] { noSender, webhook, app }.Select(ChatSources.PeopleLine).ToList();

        // Then
        Assert.All(lines, Assert.Null);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData("""{"chat_name":"  ","user_name":null}""")]
    public void Given_an_origin_with_nothing_to_show_When_parsed_Then_it_is_null(string? json)
    {
        // Given
        var raw = json;

        // When
        var origin = ChatOrigin.Parse(raw);

        // Then
        Assert.Null(origin);
    }

    [Theory]
    [InlineData("""{"chat_name":"Agents"}""", "Agents", null)]
    [InlineData("""{"user_name":"bot1"}""", null, "bot1")]
    public void Given_an_origin_naming_only_the_room_or_only_the_sender_When_parsed_Then_it_is_kept(string json, string? room, string? user)
    {
        // Given
        var raw = json;

        // When
        var origin = ChatOrigin.Parse(raw);

        // Then
        Assert.NotNull(origin);
        Assert.Equal(room, origin.ChatName);
        Assert.Equal(user, origin.UserName);
    }

    [Fact]
    public void Given_an_app_chat_row_with_an_origin_When_parsed_Then_it_carries_no_origin()
    {
        // Given: local chats store an origin too (platform local); only messaging rows show one.
        var body = new JsonObject
        {
            ["recents"] = new JsonObject { ["sessions"] = new JsonArray(SidebarRow("app1", "desktop", origin: GroupOrigin)) },
        };

        // When
        var page = GatewaySessionSource.ParseSidebar(body, "default");

        // Then
        Assert.Null(Assert.Single(page.Rows).Origin);
    }

    [Fact]
    public async Task Given_a_full_messaging_slice_When_loaded_Then_the_profile_remembers_it_was_capped()
    {
        // Given
        var source = new FakeSessionSource { MessagingCapped = true };
        source.Add("default");
        source.Sourced["default"] = [Row("mx1", "matrix")];
        var catalog = new SessionCatalog(source, TimeSpan.FromMilliseconds(20));

        // When
        await catalog.LoadAsync();

        // Then
        var state = catalog.Find("default")!;
        Assert.True(state.MessagingCapped);
        Assert.Equal("1+", state.GroupCount(ChatSources.Groups(state.Sourced).Single()));
    }

    [Fact]
    public void Given_a_group_thread_origin_When_parsed_Then_it_keeps_room_type_sender_and_thread()
    {
        // Given
        var raw = GroupOrigin;

        // When
        var origin = ChatOrigin.Parse(raw);

        // Then
        Assert.Equal(new ChatOrigin("Agents", "group", "bot1", true), origin);
        Assert.Equal("#Agents", origin!.Room);
        Assert.Null(new ChatOrigin("Pat", "dm", "pat", false).Room);
    }

    [Fact]
    public async Task Given_a_profile_with_messaging_chats_When_loaded_Then_they_are_sourced_findable_and_not_counted()
    {
        // Given
        var source = new FakeSessionSource();
        source.Add("default", FakeSessionSource.Row("default", "own"));
        source.Sourced["default"] = [Row("mx1", "matrix")];
        var catalog = new SessionCatalog(source, TimeSpan.FromMilliseconds(20));

        // When
        await catalog.LoadAsync();

        // Then
        var state = catalog.Find("default")!;
        Assert.Equal("mx1", Assert.Single(state.Sourced).Id);
        Assert.Equal(1, state.Count);
        Assert.Equal("mx1", catalog.FindRow("default", "mx1")?.Id);
        Assert.Equal("own", catalog.FindRow("default", "own")?.Id);
        Assert.Null(catalog.FindRow("default", "gone"));
    }

    [Theory]
    [InlineData("matrix", false, true, "2+")]
    [InlineData("matrix", true, false, "2")]
    [InlineData(ChatSources.Automations, true, false, "2+")]
    [InlineData(ChatSources.Automations, false, false, "2")]
    public void Given_a_source_group_When_its_slice_came_back_full_Then_the_count_says_there_is_more(string group, bool cronCapped, bool messagingCapped, string count)
    {
        // Given
        var rows = group == ChatSources.Automations ? new[] { Row("c1", "cron"), Row("c2", "cron") } : [Row("m1", "matrix"), Row("m2", "matrix")];
        var state = new ProfileSessions(new ProfileInfo("default", "/h", "Hermes", "red", true, false), [], System.Collections.Immutable.ImmutableDictionary<string, SessionStatus>.Empty,
            20, false, null, true, null) { CronCapped = cronCapped, MessagingCapped = messagingCapped };

        // When
        var got = state.GroupCount(ChatSources.Groups(rows).Single());

        // Then
        Assert.Equal(count, got);
    }

    [Fact]
    public void Given_only_the_messaging_slice_is_full_When_counting_Then_webhooks_say_there_is_more_and_cron_does_not()
    {
        // Given
        var state = new ProfileSessions(new ProfileInfo("default", "/h", "Hermes", "red", true, false), [], System.Collections.Immutable.ImmutableDictionary<string, SessionStatus>.Empty,
            20, false, null, true, null) { MessagingCapped = true };
        var groups = ChatSources.Groups([Row("c1", "cron"), Row("h1", "webhook")]);

        // When
        var counts = groups.Select(state.GroupCount).ToList();

        // Then
        Assert.Equal(["1+", "1"], counts);
    }

    [Fact]
    public void Given_only_the_cron_slice_is_full_When_counting_Then_automations_say_there_is_more_and_webhooks_do_not()
    {
        // Given
        var state = new ProfileSessions(new ProfileInfo("default", "/h", "Hermes", "red", true, false), [], System.Collections.Immutable.ImmutableDictionary<string, SessionStatus>.Empty,
            20, false, null, true, null) { CronCapped = true };
        var groups = ChatSources.Groups([Row("c1", "cron"), Row("h1", "webhook")]);

        // When
        var counts = groups.Select(state.GroupCount).ToList();

        // Then
        Assert.Equal(["1", "1+"], counts);
    }

    [Fact]
    public void Given_the_layout_When_a_source_group_is_toggled_twice_Then_it_opens_and_folds_and_the_state_survives_a_restart()
    {
        // Given
        var path = Path.Combine(Path.GetTempPath(), $"mercury-layout-{Guid.NewGuid():N}.json");
        var store = new ShellLayoutStore(path);
        var key = ShellLayout.SourceGroupKey("studio/default", "matrix");

        try
        {
            // When
            var folded = store.Layout.IsSourceGroupOpen(key);
            store.Update(l => l.ToggleSourceGroup(key));
            var reloaded = new ShellLayoutStore(path).Layout.IsSourceGroupOpen(key);
            store.Update(l => l.ToggleSourceGroup(key));

            // Then
            Assert.False(folded);
            Assert.True(reloaded);
            Assert.False(store.Layout.IsSourceGroupOpen(key));
            Assert.Equal("studio/default#matrix", key);
            Assert.Equal("chats:studio/default#matrix", ShellLayout.SourceList("studio", "default", "matrix"));
        }
        finally
        {
            File.Delete(path);
        }
    }
}

/// <summary>What the listing tells an open chat (Task A) and the messaging-origin guard (Task C).</summary>
public class ChatListingTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddDays(20000);

    private static SessionRow Listed(string source = "desktop", string? model = "claude-listed", int minutesAgo = 0, ChatOrigin? origin = null) =>
        new("default", "s1", "Old chat", null, source, Now.AddMinutes(-minutesAgo), 4, false, false) { Model = model, Origin = origin };

    private static async Task<(FakeRpc Rpc, ChatSession Session)> OpenAsync(JsonObject? info = null, JsonObject? transcript = null)
    {
        var rpc = new FakeRpc();
        var snapshot = FakeRpc.Snapshot();
        if (info is not null) snapshot["info"] = info;
        rpc.Answers["session.resume"] = _ => snapshot;
        rpc.Answers["session.transcript"] = _ => transcript ?? new JsonObject { ["rows"] = new JsonArray() };
        rpc.Answers["config.get"] = p => p["key"]?.GetValue<string>() == "reasoning" ? new JsonObject { ["value"] = "high", ["display"] = "show" } : new JsonObject();
        var session = new ChatSession(rpc, "default", "s1", true);
        await session.OpenAsync();
        return (rpc, session);
    }

    private static async Task Settle(FakeRpc rpc, string method)
    {
        for (var i = 0; i < 100 && !rpc.Calls.Any(c => c.Method == method); i++) await Task.Delay(10);
        await Task.Delay(20);
    }

    [Fact]
    public async Task Given_a_chat_whose_agent_reported_no_route_When_the_listing_arrives_Then_its_model_shows_the_listed_one()
    {
        // Given
        var (_, session) = await OpenAsync(info: new JsonObject { ["desktop_protocol"] = 1 });
        var changes = 0;
        session.Changed += _ => changes++;

        // When
        session.ApplyListing(Listed());
        session.ApplyListing(Listed());

        // Then
        Assert.Equal("claude-listed", session.Model);
        Assert.Equal(1, changes);
        Assert.Equal("desktop", session.Listing?.Source);
    }

    [Fact]
    public async Task Given_a_listed_model_When_the_chat_reports_its_own_route_Then_the_live_model_wins_and_a_later_listing_keeps_it()
    {
        // Given
        var (_, session) = await OpenAsync();
        session.ApplyListing(Listed());

        // When
        session.HandleEvent(new GatewayEvent("session.info", "s1", new JsonObject { ["model"] = "claude-live", ["reasoning_effort"] = "low" }));
        session.ApplyListing(Listed(model: "claude-newer-listing"));

        // Then
        Assert.Equal("claude-live", session.Model);
        Assert.Equal("low", session.Effort);
        Assert.False(session.EffortPending);
    }

    [Fact]
    public async Task Given_a_snapshot_that_names_the_model_When_the_listing_arrives_Then_it_changes_nothing()
    {
        // Given
        var (_, session) = await OpenAsync(info: new JsonObject { ["model"] = "claude-live" });

        // When
        session.ApplyListing(Listed());

        // Then
        Assert.Equal("claude-live", session.Model);
    }

    [Fact]
    public async Task Given_an_open_chat_When_another_sessions_row_is_applied_Then_it_is_ignored()
    {
        // Given
        var (_, session) = await OpenAsync();

        // When
        session.ApplyListing(Listed("matrix") with { Id = "other" });

        // Then
        Assert.Null(session.Listing);
        Assert.Null(session.MessagingPlatform);
        Assert.Null(session.Model);
    }

    [Fact]
    public async Task Given_a_listed_model_When_a_newer_listing_arrives_before_any_report_Then_the_newer_listed_model_shows()
    {
        // Given
        var (_, session) = await OpenAsync();
        session.ApplyListing(Listed());

        // When
        session.ApplyListing(Listed(model: "claude-newer-listing"));

        // Then
        Assert.Equal("claude-newer-listing", session.Model);
    }

    [Fact]
    public async Task Given_a_model_the_person_picked_When_the_listing_arrives_Then_the_pick_stays()
    {
        // Given
        var session = new ChatSession(new FakeRpc(), "default", "s1", true);
        await session.SwitchModelAsync(new ModelChoice("anthropic", "claude-picked", true));
        session.ApplyListing(Listed());

        // When
        var model = session.Model;

        // Then
        Assert.Equal("claude-picked", model);
    }

    [Fact]
    public async Task Given_a_snapshot_without_effort_When_the_chat_opens_Then_the_agent_default_is_read_once_and_shown_as_pending()
    {
        // Given
        var (rpc, session) = await OpenAsync(info: new JsonObject { ["desktop_protocol"] = 1 });

        // When
        await Settle(rpc, "config.get");
        await session.LoadDefaultEffortAsync();

        // Then
        var reads = rpc.Calls.Where(c => c.Method == "config.get" && c.Params["key"]?.GetValue<string>() == "reasoning").ToList();
        var read = Assert.Single(reads);
        Assert.False(read.Params.ContainsKey("session_id"));
        Assert.Equal("high", session.DefaultEffort);
        Assert.True(session.EffortPending);
        Assert.Null(session.Effort);
    }

    [Fact]
    public async Task Given_a_snapshot_with_effort_When_the_chat_opens_Then_no_default_is_read()
    {
        // Given
        var (rpc, session) = await OpenAsync(info: new JsonObject { ["reasoning_effort"] = "xhigh" });

        // When
        await Task.Delay(60);

        // Then
        Assert.DoesNotContain(rpc.Calls, c => c.Method == "config.get" && c.Params["key"]?.GetValue<string>() == "reasoning");
        Assert.Equal("xhigh", session.Effort);
        Assert.False(session.EffortPending);
    }

    [Fact]
    public async Task Given_a_sibling_profiles_chat_When_the_default_effort_is_read_Then_the_request_names_that_profile()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["config.get"] = _ => new JsonObject { ["value"] = "low" };
        var session = new ChatSession(rpc, "coder", null, false);

        // When
        await session.LoadDefaultEffortAsync();

        // Then
        Assert.Equal("coder", rpc.Last("config.get")["profile"]?.GetValue<string>());
        Assert.Equal("low", session.DefaultEffort);
    }

    [Fact]
    public async Task Given_a_failed_default_effort_read_When_asked_again_Then_it_is_read_again()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Failures["config.get"] = new GatewayRpcException("config.get", null, "boom");
        var session = new ChatSession(rpc, "default", null, true);
        await session.LoadDefaultEffortAsync();
        rpc.Failures.Clear();
        rpc.Answers["config.get"] = _ => new JsonObject { ["value"] = "minimal" };

        // When
        await session.LoadDefaultEffortAsync();

        // Then
        Assert.Equal(2, rpc.Calls.Count(c => c.Method == "config.get"));
        Assert.Equal("minimal", session.DefaultEffort);
    }

    [Theory]
    [InlineData(13 * 60, true)]
    [InlineData(11 * 60, false)]
    public async Task Given_no_reported_cache_window_When_the_chat_has_been_idle_Then_the_cache_reads_cold_only_past_the_longest_window(int minutesIdle, bool cold)
    {
        // Given
        var session = new ChatSession(new FakeRpc(), "default", "s1", true);
        session.ApplyListing(Listed(minutesAgo: minutesIdle));

        // When
        var got = session.CacheColdByAge(Now);

        // Then
        Assert.Equal(cold, got);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Given_a_reported_cache_window_When_the_chat_is_old_Then_the_reported_window_decides_not_the_age()
    {
        // Given
        var (_, session) = await OpenAsync(info: new JsonObject { ["usage"] = new JsonObject { ["cache_warm_until"] = 0.0 } });
        session.ApplyListing(Listed(minutesAgo: 60 * 48));

        // When
        var cold = session.CacheColdByAge(Now);

        // Then
        Assert.NotNull(session.Meter.CacheWarmUntil);
        Assert.False(cold);
    }

    [Fact]
    public void Given_a_chat_with_no_activity_known_When_asked_Then_the_cache_is_not_called_cold()
    {
        // Given
        var session = new ChatSession(new FakeRpc(), "default", null, true);

        // When
        var cold = session.CacheColdByAge(Now);

        // Then
        Assert.False(cold);
        Assert.Null(session.LastActivity);
    }

    [Fact]
    public async Task Given_a_transcript_newer_than_the_listing_When_last_activity_is_read_Then_the_newest_wins()
    {
        // Given
        var stamp = Now.AddMinutes(-3);
        var transcript = new JsonObject
        {
            ["rows"] = new JsonArray(new JsonObject { ["role"] = "user", ["text"] = "hi", ["row_id"] = 1, ["timestamp"] = stamp.ToUnixTimeSeconds() }),
        };
        var (_, session) = await OpenAsync(transcript: transcript);

        // When
        var before = session.LastActivity;
        session.ApplyListing(Listed(minutesAgo: 600));
        var older = session.LastActivity;
        session.ApplyListing(Listed(minutesAgo: 1));
        var newer = session.LastActivity;

        // Then
        Assert.Equal(stamp, before);
        Assert.Equal(stamp, older);
        Assert.Equal(Now.AddMinutes(-1), newer);
    }

    [Fact]
    public void Given_a_matrix_thread_chat_When_listed_Then_the_composer_is_guarded_with_the_room_and_sender_until_send_anyway()
    {
        // Given
        var session = new ChatSession(new FakeRpc(), "default", "s1", true);
        session.ApplyListing(Listed("matrix", origin: new ChatOrigin("Agents", "group", "bot1", true)));

        // When
        var before = (session.ComposerGuarded, session.GuardText);
        session.AllowSendAnyway();

        // Then
        Assert.True(before.ComposerGuarded);
        Assert.Equal("This chat belongs to the Matrix conversation #Agents (thread). Messages sent here go out as bot1 and replies are posted there.", before.GuardText);
        Assert.False(session.ComposerGuarded);
        Assert.Equal("matrix", session.MessagingPlatform);
    }

    [Theory]
    [InlineData("telegram", "dm", "pat", false, "This chat belongs to the Telegram DM with pat. Messages sent here go out as pat and replies are posted there.")]
    [InlineData("discord", "channel", null, false, "This chat belongs to the Discord conversation #general. Messages sent here go out as its original sender and replies are posted there.")]
    [InlineData("slack", null, null, false, "This chat belongs to a Slack conversation. Messages sent here go out as its original sender and replies are posted there.")]
    public void Given_messaging_chats_of_other_shapes_When_the_notice_is_built_Then_it_names_what_is_known(string source, string? type, string? user, bool thread, string text)
    {
        // Given
        var origin = type is null ? null : new ChatOrigin(type == "dm" ? "Pat" : "general", type, user, thread);
        var session = new ChatSession(new FakeRpc(), "default", "s1", true);
        session.ApplyListing(Listed(source, origin: origin));

        // When
        var got = session.GuardText;

        // Then
        Assert.Equal(text, got);
    }

    [Theory]
    [InlineData("desktop")]
    [InlineData("cron")]
    [InlineData("webhook")]
    public void Given_a_chat_that_is_not_a_people_platforms_When_listed_Then_nothing_is_guarded(string source)
    {
        // Given
        var session = new ChatSession(new FakeRpc(), "default", "s1", true);
        session.ApplyListing(Listed(source));

        // When
        var (guarded, text) = (session.ComposerGuarded, session.GuardText);

        // Then
        Assert.False(guarded);
        Assert.Null(text);
    }

    private static JsonObject OneTurn() => new()
    {
        ["rows"] = new JsonArray
        {
            new JsonObject { ["role"] = "user", ["text"] = "[bot1] hello", ["row_id"] = 11 },
            new JsonObject { ["role"] = "assistant", ["text"] = "answer", ["row_id"] = 12 },
        },
    };

    [Fact]
    public async Task Given_a_chat_the_gateway_can_branch_When_continued_privately_Then_it_branches_through_the_latest_reply()
    {
        // Given
        var (rpc, session) = await OpenAsync(transcript: OneTurn());
        rpc.Answers["session.mutate"] = _ => new JsonObject { ["branched_session_id"] = "child-1" };

        // When
        var result = await session.ContinuePrivatelyAsync();

        // Then
        Assert.Equal(new PrivateContinuation("child-1", null, null), result);
        Assert.Equal("""{"through_message_id":12}""", rpc.Last("session.mutate")["payload"]!.ToJsonString());
    }

    [Fact]
    public async Task Given_a_messaging_chat_Hermes_will_not_branch_When_continued_privately_Then_a_new_chat_draft_names_the_conversation()
    {
        // Given
        var (rpc, session) = await OpenAsync(transcript: OneTurn());
        session.ApplyListing(Listed("matrix", origin: new ChatOrigin("Agents", "group", "bot1", true)));
        rpc.Failures["session.mutate"] = new GatewayRpcException("session.mutate", null, ChatSession.NoLocalCopy);

        // When
        var result = await session.ContinuePrivatelyAsync();

        // Then
        Assert.Equal(new PrivateContinuation(null, "About the Matrix conversation “Old chat”: ", null), result);
    }

    [Fact]
    public async Task Given_a_branch_refused_for_another_reason_When_continued_privately_Then_the_reason_is_shown_and_no_chat_opens()
    {
        // Given
        var (rpc, session) = await OpenAsync(transcript: OneTurn());
        rpc.Failures["session.mutate"] = new GatewayRpcException("session.mutate", null, "session_busy");

        // When
        var result = await session.ContinuePrivatelyAsync();

        // Then
        Assert.Equal(new PrivateContinuation(null, null, ChatSession.BranchStopCurrent), result);
    }

    [Fact]
    public async Task Given_a_messaging_chat_with_no_reply_yet_When_continued_privately_Then_a_new_chat_draft_opens_without_a_branch()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        session.ApplyListing(Listed("telegram", origin: new ChatOrigin("Pat", "dm", "pat", false)) with { Title = null });

        // When
        var result = await session.ContinuePrivatelyAsync();

        // Then
        Assert.Equal(new PrivateContinuation(null, "About the Telegram conversation: ", null), result);
        Assert.DoesNotContain(rpc.Calls, c => c.Method == "session.mutate");
    }

    [Fact]
    public async Task Given_a_turn_running_and_no_reply_yet_When_continued_privately_Then_it_asks_to_stop_first()
    {
        // Given
        var (_, session) = await OpenAsync();
        session.HandleEvent(new GatewayEvent("message.start", "s1", new JsonObject { ["turn_id"] = "t1" }));

        // When
        var result = await session.ContinuePrivatelyAsync();

        // Then
        Assert.Equal(new PrivateContinuation(null, null, ChatSession.BranchStopCurrent), result);
    }

    private static (GatewayService, FakeTransport) Gateway()
    {
        var transport = new FakeTransport();
        transport.AutoAnswer();
        transport.PushReady();
        var connector = new GatewayConnector(null,
            ensure: (_, _) => Task.FromResult(new GatewayEnsureResult
            {
                State = "ready",
                Endpoint = new GatewayEndpoint { ApiOrigin = "http://127.0.0.1:1", InstanceId = "i", ProfileId = "/p", RuntimeProtocol = 1, Capabilities = ["session-authority-v1"] },
            }),
            dialLocal: (_, _) => Task.FromResult<IMessageTransport>(transport));
        return (new GatewayService(new GatewayTarget.Local(), connector), transport);
    }

    [Fact]
    public async Task Given_open_tabs_on_two_machines_When_one_machines_listing_changes_Then_only_its_chats_take_their_rows()
    {
        // Given
        var tabs = new TabStore();
        var (local, _) = Gateway();
        var (remote, _) = Gateway();
        await local.ConnectAsync();
        await remote.ConnectAsync();
        using var hub = new ChatHub(local, tabs);
        hub.AddGateway("studio", remote);
        var listings = new Dictionary<SessionRef, SessionRow>();
        hub.Listing = r => listings.GetValueOrDefault(r);
        var localTab = tabs.OpenSession(new SessionRef("default", "a"), "a");
        var remoteTab = tabs.OpenSession(new SessionRef("default", "a", "studio"), "a");
        var (localChat, remoteChat) = (hub.Get(localTab.Id)!, hub.Get(remoteTab.Id)!);

        // When
        listings[new SessionRef("default", "a")] = Listed("matrix") with { Id = "a" };
        listings[new SessionRef("default", "a", "studio")] = Listed("telegram") with { Id = "a", Gateway = "studio" };
        hub.ListingChanged(GatewayRegistry.LocalId);

        // Then
        Assert.Equal("matrix", localChat.MessagingPlatform);
        Assert.Null(remoteChat.MessagingPlatform);
    }

    [Fact]
    public async Task Given_a_chat_already_listed_When_its_tab_session_is_created_Then_it_starts_with_the_row()
    {
        // Given
        var tabs = new TabStore();
        var (local, _) = Gateway();
        await local.ConnectAsync();
        using var hub = new ChatHub(local, tabs);
        hub.Listing = r => r.SessionId == "a" ? Listed("matrix") with { Id = "a" } : null;
        var tab = tabs.OpenSession(new SessionRef("default", "a"), "a");

        // When
        var session = hub.Get(tab.Id)!;

        // Then
        Assert.Equal("matrix", session.MessagingPlatform);
        Assert.Equal("claude-listed", session.Model);
        Assert.Equal($"{tab.Id}@local", session.TraceTag);
    }
}

/// <summary>User rows someone else wrote: room members in messaging chats, agent relays anywhere.</summary>
public class MessageAttributionTests
{
    [Theory]
    [InlineData("[bot1] the build is green", true, AttributionKind.Sender, "bot1", "the build is green")]
    [InlineData("[Pat Lee | Slack user <@U123>] lunch?", true, AttributionKind.Sender, "Pat Lee", "lunch?")]
    [InlineData("[bot1] line one\nline two", true, AttributionKind.Sender, "bot1", "line one\nline two")]
    [InlineData("Message from 🤖 Helper (@helper): please review", false, AttributionKind.Agent, "Helper", "please review", "helper")]
    [InlineData("Message from 🤖 Helper (@helper@studio): relayed", true, AttributionKind.Agent, "Helper", "relayed", "helper")]
    [InlineData("Message from 🤖 Scribe (mac) (@scribe-mac): hi there", false, AttributionKind.Agent, "Scribe (mac)", "hi there", "scribe-mac")]
    [InlineData("Message from 🤖 Scribe (mac): no handle", false, AttributionKind.Agent, "Scribe (mac)", "no handle")]
    [InlineData("Message from Scout: plain relay", false, AttributionKind.Agent, "Scout", "plain relay")]
    [InlineData("[Message from agent 'Coder'] done", false, AttributionKind.Agent, "Coder", "done")]
    [InlineData("Message from 🤖 Helper:", false, AttributionKind.Agent, "Helper", "")]
    [InlineData("Message from 🤖 Helper: spaced out  \n", false, AttributionKind.Agent, "Helper", "spaced out")]
    public void Given_a_row_written_by_someone_else_When_attributed_Then_the_sender_and_text_are_split(
        string text, bool messaging, AttributionKind kind, string sender, string body, string? handle = null)
    {
        // Given
        var row = text;

        // When
        var got = MessageAttribution.Of(row, messaging);

        // Then
        Assert.Equal(new Attribution(kind, sender, body, handle), got);
    }

    [Theory]
    [InlineData("[bot1] hello", false)]
    [InlineData("plain question", true)]
    [InlineData("[bot1]no space", true)]
    [InlineData("[two\nlines] hi", true)]
    [InlineData("[bot1] ", true)]
    [InlineData("[ | Slack user <@U1>] hi", true)]
    [InlineData("see [link] here", true)]
    public void Given_the_persons_own_message_When_attributed_Then_it_stays_theirs(string text, bool messaging)
    {
        // Given
        var row = text;

        // When
        var got = MessageAttribution.Of(row, messaging);

        // Then
        Assert.Null(got);
    }
}
