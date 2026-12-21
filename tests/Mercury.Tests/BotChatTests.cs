using System.Text.Json.Nodes;
using Mercury.Core.Gateway;
using Mercury.Core.Sessions;
using Mercury.Core.Tabs;

namespace Mercury.Tests;

public class BotChatTests
{
    private static JsonObject Obj(string json) => (JsonObject)JsonNode.Parse(json)!;

    private static BotChatClient Client(FakeRpc rpc, string gateway = GatewayRegistry.LocalId) => new(rpc, gateway);

    private static JsonObject Listed(string id, string? tip = null, string title = "Bot Chat") =>
        Obj($$"""{"sessions":[{"id":"{{id}}",{{(tip is null ? "" : $"\"resolved_id\":\"{tip}\",")}}"title":"{{title}}","root_title":"{{title}}"}]}""");

    private static int Count(FakeRpc rpc, string method) => rpc.Calls.Count(c => c.Method == method);

    // ---- who is a bot, and the roster fields ----

    [Fact]
    public void Given_roster_rows_When_parsed_Then_every_listed_agent_is_a_bot_and_only_hidden_ones_are_dropped()
    {
        // Given
        var roster = Obj("""
        {"profiles":[
          {"name":"cli-only","path":"/h/a"},
          {"name":"touched","path":"/h/b","ui_meta":{"hermes-bots":{"title":"Touched","color":"red"}}},
          {"name":"empty-meta","path":"/h/c","ui_meta":{"hermes-bots":{}}},
          {"name":"has-chat","path":"/h/d","canonical_session":{"id":"root","resolved_id":"tip","preview":"hi","last_active":1700000000,"live_message_count":4}},
          {"name":"main","path":"/h/f","is_default":true},
          {"name":"gone","path":"/h/e","ui_meta":{"hermes-bots":{"hidden":true}}}]}
        """);

        // When
        var profiles = GatewaySessionSource.ParseProfiles(roster).ToDictionary(p => p.Name);

        // Then
        Assert.True(profiles["cli-only"].IsBot);
        Assert.True(profiles["touched"].IsBot);
        Assert.True(profiles["empty-meta"].IsBot);
        Assert.True(profiles["has-chat"].IsBot);
        Assert.True(profiles["main"].IsBot);
        Assert.Null(profiles["cli-only"].BotChat);
        Assert.Equal(("root", "tip", "hi", 4), (profiles["has-chat"].BotChat!.Id, profiles["has-chat"].BotChat!.ResolvedId, profiles["has-chat"].BotChat!.Preview, profiles["has-chat"].BotChat!.MessageCount));
        Assert.Null(profiles["touched"].BotChat);
        Assert.DoesNotContain("gone", profiles.Keys);
    }

    // ---- the pinned row ----

    [Fact]
    public async Task Given_a_bot_with_no_chats_and_no_bot_chat_When_the_card_is_built_Then_the_row_is_still_there_and_a_click_would_start_it()
    {
        // Given
        var (_, catalog) = await LoadedAsync(s => s.Add("bot", bot: true));

        // When
        var row = BotChat.RowFor(catalog.Find("bot")!, "local");

        // Then
        Assert.NotNull(row);
        Assert.Equal("Bot Chat", row.Label);
        Assert.False(row.Exists);
        Assert.Null(row.Ref);
        Assert.Equal(BotChatRow.EmptyLine, row.Line);
        Assert.Null(row.LastActive);
    }

    [Fact]
    public async Task Given_an_ordinary_agent_When_the_card_is_built_Then_it_has_no_bot_chat_row()
    {
        // Given
        var (_, catalog) = await LoadedAsync(s => s.Add("plain", FakeSessionSource.Row("plain", "a")));

        // When
        var row = BotChat.RowFor(catalog.Find("plain")!, "local");

        // Then
        Assert.Null(row);
        Assert.Single(catalog.Find("plain")!.Rows);
    }

    [Fact]
    public async Task Given_a_bot_chat_with_a_multi_line_last_message_When_shown_Then_it_is_one_line_opening_the_tip_on_its_machine()
    {
        // Given
        var info = new BotChatInfo("root", "tip", "  all done\n\nsee you   later ", DateTimeOffset.UnixEpoch.AddDays(20000), 9);
        var (_, catalog) = await LoadedAsync(s => s.Add("bot", bot: true, chat: info));

        // When
        var row = BotChat.RowFor(catalog.Find("bot")!, "lab")!;

        // Then
        Assert.Equal("all done see you later", row.Line);
        Assert.Equal(new SessionRef("bot", "tip", "lab"), row.Ref);
        Assert.NotNull(row.LastActive);
    }

    [Fact]
    public void Given_a_bot_chat_row_When_searching_Then_it_matches_its_label_and_last_message_only()
    {
        // Given
        var row = new BotChatRow("local", "bot", new BotChatInfo("a", null, "Deploy finished", DateTimeOffset.UnixEpoch, 1));

        // When / Then
        Assert.True(row.Matches(""));
        Assert.True(row.Matches("bot ch"));
        Assert.True(row.Matches("DEPLOY"));
        Assert.False(row.Matches("zebra"));
    }

    // ---- never a duplicate in the list ----

    [Fact]
    public async Task Given_a_gateway_that_lists_the_bot_chat_When_the_list_loads_Then_it_is_not_a_row_of_the_list_by_title_or_by_id()
    {
        // Given
        var info = new BotChatInfo("root", "tip", "x", DateTimeOffset.UnixEpoch.AddDays(20000), 3);
        var (_, catalog) = await LoadedAsync(s => s.Add("bot", bot: true, chat: info,
            rows: [FakeSessionSource.Row("bot", "a", "Lunch"), FakeSessionSource.Row("bot", "x1", "Bot Chat"),
                   FakeSessionSource.Row("bot", "tip", "Bot Chat #2"), FakeSessionSource.Row("bot", "b", "Plans")]));

        // When
        var state = catalog.Find("bot")!;

        // Then
        Assert.Equal(["a", "b"], state.Rows.Select(r => r.Id));
    }

    [Fact]
    public async Task Given_the_roster_names_a_bot_chat_after_the_list_loaded_When_the_roster_refreshes_Then_its_row_leaves_the_list()
    {
        // Given
        var (source, catalog) = await LoadedAsync(s => s.Add("bot", bot: true,
            rows: [FakeSessionSource.Row("bot", "a", "Lunch"), FakeSessionSource.Row("bot", "t9", "Continued")]));
        Assert.Equal(2, catalog.Find("bot")!.Rows.Length);
        var old = source.Profiles[0];

        // When
        source.Profiles[0] = old with { BotChat = new BotChatInfo("root", "t9", "hi", DateTimeOffset.UnixEpoch.AddDays(20000), 2) };
        await catalog.RefreshRosterAsync();

        // Then
        Assert.Equal(["a"], catalog.Find("bot")!.Rows.Select(r => r.Id));
        Assert.Equal("t9", BotChat.RowFor(catalog.Find("bot")!, "local")!.Ref!.SessionId);
    }

    [Fact]
    public async Task Given_an_ordinary_agent_with_a_chat_titled_like_it_When_listed_Then_the_list_is_unchanged()
    {
        // Given / When
        var (_, catalog) = await LoadedAsync(s => s.Add("plain", FakeSessionSource.Row("plain", "a", "Bot Chat")));

        // Then
        Assert.Single(catalog.Find("plain")!.Rows);
    }

    [Fact]
    public async Task Given_an_ordinary_agent_with_a_chat_titled_like_it_When_the_roster_refreshes_Then_the_chat_stays_listed()
    {
        // Given
        var (source, catalog) = await LoadedAsync(s => s.Add("plain", FakeSessionSource.Row("plain", "a", "Bot Chat")));

        // When
        source.Profiles[0] = source.Profiles[0] with { Label = "Renamed" };
        await catalog.RefreshRosterAsync();

        // Then
        Assert.Equal(("Renamed", 1), (catalog.Find("plain")!.Profile.Label, catalog.Find("plain")!.Rows.Length));
    }

    [Fact]
    public async Task Given_a_working_bot_chat_When_the_status_is_read_Then_the_row_status_is_by_its_tip_id()
    {
        // Given
        var info = new BotChatInfo("root", "tip", "x", DateTimeOffset.UnixEpoch.AddDays(20000), 3);
        var (source, catalog) = await LoadedAsync(s => s.Add("bot", bot: true, chat: info));
        source.Status["bot"] = new() { ["tip"] = SessionStatus.Working };

        // When
        await catalog.RefreshStatusAsync();

        // Then
        var state = catalog.Find("bot")!;
        Assert.Equal(SessionStatus.Working, state.StatusOf(BotChat.RowFor(state, "local")!.Ref!.SessionId));
    }

    // ---- lookup and creation ----

    [Fact]
    public async Task Given_an_existing_bot_chat_When_opened_Then_its_tip_opens_and_nothing_is_created()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["session.list"] = _ => Listed("root", "tip");

        // When
        var open = await Client(rpc).EnsureAsync("bot", null);

        // Then
        Assert.Equal(new SessionRef("bot", "tip"), open.Ref);
        Assert.Equal(("root", false), (open.RegistryId, open.Created));
        Assert.Equal(0, Count(rpc, "session.create"));
        var ask = rpc.Last("session.list");
        Assert.Equal(("Bot Chat", true, 200, "bot"), (ask["title"]!.GetValue<string>(), ask["include_hidden"]!.GetValue<bool>(), ask["limit"]!.GetValue<int>(), ask["profile"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Given_no_bot_chat_yet_When_opened_Then_it_is_created_hidden_and_titled_without_sending_any_prompt()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["session.list"] = _ => Obj("""{"sessions":[]}""");
        rpc.Answers["session.create"] = _ => Obj("""{"session_id":"run-1","stored_session_id":"new-1"}""");

        // When
        var open = await Client(rpc).EnsureAsync("bot", null);

        // Then
        Assert.Equal((new SessionRef("bot", "new-1"), true), (open.Ref, open.Created));
        var create = rpc.Last("session.create");
        Assert.Equal(("Bot Chat", true, true, "bot"), (create["title"]!.GetValue<string>(), create["hidden"]!.GetValue<bool>(), create["follow_profile_config"]!.GetValue<bool>(), create["profile"]!.GetValue<string>()));
        var title = rpc.Last("session.title");
        Assert.Equal(("run-1", "Bot Chat"), (title["session_id"]!.GetValue<string>(), title["title"]!.GetValue<string>()));
        Assert.Equal(0, Count(rpc, "prompt.submit"));
    }

    [Fact]
    public async Task Given_the_launch_profile_When_looked_up_and_created_Then_no_profile_selector_is_sent()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["session.list"] = _ => Obj("""{"sessions":[]}""");
        rpc.Answers["session.create"] = _ => Obj("""{"session_id":"r","stored_session_id":"s"}""");

        // When
        await Client(rpc).EnsureAsync("default", null);

        // Then
        Assert.False(rpc.Last("session.list").ContainsKey("profile"));
        Assert.False(rpc.Last("session.create").ContainsKey("profile"));
    }

    [Fact]
    public async Task Given_another_writer_takes_the_title_first_When_created_Then_the_winner_is_adopted_and_nothing_is_prompted()
    {
        // Given
        var rpc = new FakeRpc();
        var lists = 0;
        rpc.Answers["session.list"] = _ => ++lists == 1 ? Obj("""{"sessions":[]}""") : Listed("winner", "winner-tip");
        rpc.Answers["session.create"] = _ => Obj("""{"session_id":"stray","stored_session_id":"stray-s"}""");
        rpc.Failures["session.title"] = new GatewayRpcException("session.title", 4090, "title 'Bot Chat' already in use by session winner");

        // When
        var open = await Client(rpc).EnsureAsync("bot", null);

        // Then
        Assert.Equal((new SessionRef("bot", "winner-tip"), "winner", false), (open.Ref, open.RegistryId, open.Created));
        Assert.Equal(0, Count(rpc, "prompt.submit"));
    }

    [Fact]
    public async Task Given_a_title_conflict_the_lookup_cannot_see_When_the_gateway_names_the_holder_Then_the_live_holder_is_adopted()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["session.list"] = _ => Obj("""{"sessions":[]}""");
        rpc.Answers["session.create"] = _ => Obj("""{"session_id":"stray","stored_session_id":"stray-s"}""");
        rpc.Failures["session.title"] = new GatewayRpcException("session.title", 4090, "title already in use by session holder-7.");
        rpc.Answers["session.info"] = _ => Obj("""{"title":"Bot Chat","archived":false}""");

        // When
        var open = await Client(rpc).EnsureAsync("bot", null);

        // Then
        Assert.Equal(new SessionRef("bot", "holder-7"), open.Ref);
        Assert.Equal("holder-7", rpc.Last("session.info")["session_id"]!.GetValue<string>());
    }

    [Fact]
    public async Task Given_a_registry_lookup_that_fails_When_opened_Then_it_fails_closed_and_creates_nothing()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Failures["session.list"] = new GatewayRpcException("session.list", 5000, "backend_restarting");

        // When
        var failure = await Assert.ThrowsAsync<BotChatException>(() => Client(rpc).EnsureAsync("bot", null));

        // Then
        Assert.Contains("not starting a new chat", failure.Message);
        Assert.Equal(0, Count(rpc, "session.create"));
    }

    [Fact]
    public async Task Given_an_old_gateway_that_cannot_name_the_chat_When_it_refuses_the_title_Then_no_chat_is_started_and_no_prompt_sent()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["session.list"] = _ => Obj("""{"sessions":[]}""");
        rpc.Answers["session.create"] = _ => Obj("""{"session_id":"r","stored_session_id":"s"}""");
        rpc.Answers["session.info"] = _ => Obj("""{"title":null}""");
        rpc.Failures["session.title"] = new GatewayRpcException("session.title", -32601, "unknown_method");

        // When
        await Assert.ThrowsAsync<BotChatException>(() => Client(rpc).EnsureAsync("bot", null));

        // Then
        Assert.Equal(0, Count(rpc, "prompt.submit"));
    }

    [Fact]
    public async Task Given_a_backend_without_session_title_When_the_create_already_named_the_chat_Then_it_opens_as_created()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["session.list"] = _ => Obj("""{"sessions":[]}""");
        rpc.Answers["session.create"] = _ => Obj("""{"session_id":"r","stored_session_id":"s"}""");
        rpc.Answers["session.info"] = p => p["session_id"]!.GetValue<string>() == "s" ? Obj("""{"title":"Bot Chat"}""") : Obj("""{"title":null}""");
        rpc.Failures["session.title"] = new GatewayRpcException("session.title", -32601, "unknown_method");

        // When
        var open = await Client(rpc).EnsureAsync("bot", null);

        // Then
        Assert.Equal((new SessionRef("bot", "s"), true), (open.Ref, open.Created));
        Assert.Equal("bot", rpc.Last("session.info")["profile"]!.GetValue<string>());
        Assert.Equal(0, Count(rpc, "prompt.submit"));
    }

    [Fact]
    public async Task Given_a_gateway_that_ignores_the_title_filter_When_the_chat_sits_beyond_its_window_Then_the_full_scan_finds_it()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["session.list"] = p => p["limit"]!.GetValue<int>() == 10_000
            ? Obj("""{"sessions":[{"id":"other","title":"Lunch"},{"id":"far","title":"Bot Chat"}]}""")
            : Obj("""{"sessions":[{"id":"other","title":"Lunch"}]}""");

        // When
        var open = await Client(rpc).EnsureAsync("bot", null);

        // Then
        Assert.Equal("far", open.Ref.SessionId);
        Assert.Equal(0, Count(rpc, "session.create"));
        Assert.DoesNotContain(rpc.Calls, c => c.Method == "session.list" && c.Params["limit"]!.GetValue<int>() == 10_000 && c.Params.ContainsKey("title"));
    }

    [Fact]
    public async Task Given_an_empty_listing_and_a_roster_hint_that_is_a_live_bot_chat_When_opened_Then_the_hint_opens_instead_of_a_second_chat()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["session.list"] = _ => Obj("""{"sessions":[]}""");
        rpc.Answers["session.info"] = _ => Obj("""{"title":"Bot Chat"}""");
        var hint = new BotChatInfo("root", "tip", null, DateTimeOffset.UnixEpoch, 1);

        // When
        var open = await Client(rpc).EnsureAsync("bot", hint);

        // Then
        Assert.Equal("tip", open.Ref.SessionId);
        Assert.Equal(0, Count(rpc, "session.create"));
    }

    [Fact]
    public async Task Given_an_empty_listing_and_a_hint_that_is_gone_When_opened_Then_a_new_bot_chat_is_created()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["session.list"] = _ => Obj("""{"sessions":[]}""");
        rpc.Failures["session.info"] = new GatewayRpcException("session.info", 4001, "not_found");
        rpc.Answers["session.create"] = _ => Obj("""{"session_id":"r","stored_session_id":"fresh"}""");
        var hint = new BotChatInfo("dead", null, null, DateTimeOffset.UnixEpoch, 1);

        // When
        var open = await Client(rpc).EnsureAsync("bot", hint);

        // Then
        Assert.Equal(("fresh", true), (open.Ref.SessionId, open.Created));
    }

    [Fact]
    public async Task Given_a_hint_probe_that_errors_for_another_reason_When_opened_Then_it_is_not_taken_as_absence()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["session.list"] = _ => Obj("""{"sessions":[]}""");
        rpc.Failures["session.info"] = new GatewayRpcException("session.info", 5000, "backend_restarting");

        // When
        await Assert.ThrowsAsync<BotChatException>(() => Client(rpc).EnsureAsync("bot", new BotChatInfo("x", null, null, DateTimeOffset.UnixEpoch, 1)));

        // Then
        Assert.Equal(0, Count(rpc, "session.create"));
    }

    [Fact]
    public async Task Given_a_named_holder_that_is_not_a_bot_chat_or_is_archived_When_a_title_conflict_arises_Then_it_is_not_adopted()
    {
        // Given
        foreach (var info in new[] { """{"title":"Something else"}""", """{"title":"Bot Chat","archived":true}""" })
        {
            var rpc = new FakeRpc();
            rpc.Answers["session.list"] = _ => Obj("""{"sessions":[]}""");
            rpc.Answers["session.create"] = _ => Obj("""{"session_id":"stray","stored_session_id":"stray-s"}""");
            rpc.Failures["session.title"] = new GatewayRpcException("session.title", 4090, "title already in use by session holder-7");
            rpc.Answers["session.info"] = _ => Obj(info);

            // When / Then
            await Assert.ThrowsAsync<BotChatException>(() => Client(rpc).EnsureAsync("bot", null));
        }
    }

    [Fact]
    public async Task Given_a_gone_hint_reported_in_the_errors_data_When_opened_Then_it_counts_as_absent_and_a_chat_is_created()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["session.list"] = _ => Obj("""{"sessions":[]}""");
        rpc.Failures["session.info"] = new GatewayRpcException("session.info", 4001, "session_unavailable", Obj("""{"reason":"not_found"}"""));
        rpc.Answers["session.create"] = _ => Obj("""{"session_id":"r","stored_session_id":"fresh"}""");

        // When
        var open = await Client(rpc).EnsureAsync("bot", new BotChatInfo("dead", null, null, DateTimeOffset.UnixEpoch, 1));

        // Then
        Assert.True(open.Created);
    }

    [Fact]
    public async Task Given_a_compressed_chat_whose_tip_has_another_title_and_a_row_titled_like_it_under_another_root_When_looked_up_Then_the_root_title_decides()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["session.list"] = _ => Obj("""{"sessions":[{"id":"x","title":"Bot Chat","root_title":"Elsewhere"},{"id":"root","resolved_id":"tip","title":"Bot Chat #2","root_title":"Bot Chat"}]}""");

        // When
        var open = await Client(rpc).EnsureAsync("bot", null);

        // Then
        Assert.Equal(("tip", "root"), (open.Ref.SessionId, open.RegistryId));
    }

    [Fact]
    public async Task Given_a_remote_machines_bot_When_opened_Then_the_session_belongs_to_that_machine()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["session.list"] = _ => Listed("r1", "r1-tip");

        // When
        var open = await Client(rpc, "lab").EnsureAsync("bot", null);

        // Then
        Assert.Equal(new SessionRef("bot", "r1-tip", "lab"), open.Ref);
    }

    [Fact]
    public async Task Given_a_remote_machines_default_agent_with_no_bot_chat_When_opened_Then_it_is_created_on_that_machine_without_a_prompt()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["session.list"] = _ => Obj("""{"sessions":[]}""");
        rpc.Answers["session.create"] = _ => Obj("""{"session_id":"r","stored_session_id":"made"}""");

        // When
        var open = await Client(rpc, "lab").EnsureAsync("default", null);

        // Then
        Assert.Equal((new SessionRef("default", "made", "lab"), true), (open.Ref, open.Created));
        Assert.Equal(1, Count(rpc, "session.create"));
        Assert.Equal(0, Count(rpc, "prompt.submit"));
    }

    [Fact]
    public async Task Given_a_double_click_while_the_chat_is_being_created_When_both_run_Then_one_chat_is_made()
    {
        // Given
        var rpc = new FakeRpc();
        var gate = new TaskCompletionSource();
        rpc.Gates["session.create"] = gate;
        rpc.Answers["session.list"] = _ => Obj("""{"sessions":[]}""");
        rpc.Answers["session.create"] = _ => Obj("""{"session_id":"r","stored_session_id":"one"}""");
        var client = Client(rpc);

        // When
        var first = client.EnsureAsync("bot", null);
        var second = client.EnsureAsync("bot", null);
        await Task.Delay(50);
        gate.SetResult();
        var both = await Task.WhenAll(first, second);

        // Then
        Assert.Equal(1, Count(rpc, "session.create"));
        Assert.All(both, o => Assert.Equal("one", o.Ref.SessionId));
    }

    // ---- tabs: one per bot, stale segment re-pointed ----

    [Fact]
    public void Given_no_tab_When_the_bot_chat_opens_Then_a_tab_titled_bot_chat_opens_once_even_when_asked_twice()
    {
        // Given
        var tabs = new TabStore();
        var target = new SessionRef("bot", "tip");

        // When
        var (first, _) = tabs.FrontBotChat("local", "bot", target, "Bot Chat");
        var (again, repointed) = tabs.FrontBotChat("local", "bot", target, "Bot Chat");

        // Then
        Assert.Single(tabs.Tabs);
        Assert.Equal((first.Id, "Bot Chat", false), (again.Id, tabs.Tabs[0].Title, repointed));
        Assert.Equal(first.Id, tabs.ActiveId);
    }

    [Fact]
    public void Given_a_tab_left_on_an_old_compression_segment_When_the_bot_chat_opens_Then_that_tab_moves_to_the_tip_keeping_its_draft()
    {
        // Given
        var tabs = new TabStore();
        var old = tabs.OpenSession(new SessionRef("bot", "root"), "Bot Chat");
        tabs.SetDraft(old.Id, "half a thought");
        tabs.NewChat("other");

        // When
        var (tab, repointed) = tabs.FrontBotChat("local", "bot", new SessionRef("bot", "tip"), "Bot Chat");

        // Then
        Assert.True(repointed);
        Assert.Equal(old.Id, tab.Id);
        Assert.Equal(2, tabs.Tabs.Count);
        var kept = tabs.Find(old.Id)!;
        Assert.Equal((new SessionRef("bot", "tip"), "half a thought"), (kept.Session, kept.Draft));
        Assert.Equal(old.Id, tabs.ActiveId);
    }

    [Fact]
    public void Given_two_stale_bot_chat_tabs_When_the_tip_opens_Then_one_tab_remains()
    {
        // Given
        var tabs = new TabStore();
        tabs.OpenSession(new SessionRef("bot", "seg-1"), "Bot Chat");
        tabs.OpenSession(new SessionRef("bot", "seg-2"), "Bot Chat");

        // When
        tabs.FrontBotChat("local", "bot", new SessionRef("bot", "tip"), "Bot Chat");

        // Then
        Assert.Equal([new SessionRef("bot", "tip")], tabs.Tabs.Select(t => t.Session));
    }

    [Fact]
    public void Given_other_bots_and_normal_chats_open_When_a_bot_chat_opens_Then_only_its_own_stale_tab_is_touched()
    {
        // Given
        var tabs = new TabStore();
        var otherBot = tabs.OpenSession(new SessionRef("zed", "z-root"), "Bot Chat");
        var remoteSame = tabs.OpenSession(new SessionRef("bot", "r-root", "lab"), "Bot Chat");
        var normal = tabs.OpenSession(new SessionRef("bot", "n1"), "Lunch plans");

        // When
        var (tab, repointed) = tabs.FrontBotChat("local", "bot", new SessionRef("bot", "tip"), "Bot Chat");

        // Then
        Assert.False(repointed);
        Assert.Equal(4, tabs.Tabs.Count);
        Assert.Equal("z-root", tabs.Find(otherBot.Id)!.Session!.SessionId);
        Assert.Equal("r-root", tabs.Find(remoteSame.Id)!.Session!.SessionId);
        Assert.Equal("Lunch plans", tabs.Find(normal.Id)!.Title);
        Assert.Equal("tip", tab.Session!.SessionId);
    }

    [Fact]
    public async Task Given_the_bot_chat_open_on_its_tip_When_clicked_Then_its_tab_comes_forward_without_asking_the_gateway()
    {
        // Given
        var rpc = new FakeRpc();
        var tabs = new TabStore();
        var tab = tabs.OpenSession(new SessionRef("bot", "tip"), "Bot Chat");
        tabs.NewChat("other");
        var opener = new BotChatOpener(Client(rpc), tabs, _ => false, _ => Task.CompletedTask);

        // When
        var shown = await opener.OpenAsync("local", "bot", new BotChatInfo("root", "tip", null, DateTimeOffset.UnixEpoch, 1));

        // Then
        Assert.Equal(tab.Id, shown!.Id);
        Assert.Equal(tab.Id, tabs.ActiveId);
        Assert.Empty(rpc.Calls);
    }

    [Fact]
    public async Task Given_the_group_tab_in_front_When_a_bot_chat_open_on_its_tip_is_opened_without_activating_Then_the_group_tab_stays()
    {
        // Given
        var tabs = new TabStore();
        var chat = tabs.OpenSession(new SessionRef("bot", "tip"), "Bot Chat");
        var group = tabs.OpenGroup("studio", "Studio");
        var opener = new BotChatOpener(Client(new FakeRpc()), tabs, _ => false, _ => Task.CompletedTask);

        // When
        var shown = await opener.OpenAsync("local", "bot", new BotChatInfo("root", "tip", null, DateTimeOffset.UnixEpoch, 1), activate: false);

        // Then
        Assert.Equal(chat.Id, shown!.Id);
        Assert.Equal(group.Id, tabs.ActiveId);
    }

    [Fact]
    public async Task Given_the_group_tab_in_front_When_a_missing_bot_chat_is_created_without_activating_Then_its_tab_opens_behind()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["session.list"] = _ => Obj("""{"sessions":[]}""");
        rpc.Answers["session.create"] = _ => Obj("""{"session_id":"r","stored_session_id":"fresh"}""");
        var tabs = new TabStore();
        var group = tabs.OpenGroup("studio", "Studio");
        var opener = new BotChatOpener(Client(rpc), tabs, _ => false, _ => Task.CompletedTask);

        // When
        var shown = await opener.OpenAsync("local", "bot", null, activate: false);

        // Then
        Assert.Equal(2, tabs.Tabs.Count);
        Assert.NotNull(tabs.Find(shown!.Id));
        Assert.Equal(group.Id, tabs.ActiveId);
    }

    [Fact]
    public async Task Given_a_stale_tab_When_clicked_Then_the_tab_is_repointed_and_its_transcript_reloaded()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["session.list"] = _ => Listed("root", "tip");
        var tabs = new TabStore();
        var stale = tabs.OpenSession(new SessionRef("bot", "root"), "Bot Chat");
        var reloaded = new List<Guid>();
        var opener = new BotChatOpener(Client(rpc), tabs, _ => false, id => { reloaded.Add(id); return Task.CompletedTask; });

        // When
        var shown = await opener.OpenAsync("local", "bot", new BotChatInfo("root", "tip", null, DateTimeOffset.UnixEpoch, 1));

        // Then
        Assert.Equal(stale.Id, shown!.Id);
        Assert.Equal([stale.Id], reloaded);
        Assert.Equal("tip", tabs.Find(stale.Id)!.Session!.SessionId);
    }

    [Fact]
    public async Task Given_an_open_bot_chat_When_it_is_started_over_Then_it_is_archived_first_and_the_tab_moves_to_a_fresh_one()
    {
        // Given
        var rpc = new FakeRpc();
        var order = new List<string>();
        rpc.Answers["session.list"] = _ => { order.Add("lookup"); return Obj("""{"sessions":[]}"""); };
        rpc.Answers["session.create"] = _ => Obj("""{"session_id":"r","stored_session_id":"fresh"}""");
        var tabs = new TabStore();
        var old = tabs.OpenSession(new SessionRef("bot", "old"), "Bot Chat");
        var reloaded = new List<Guid>();
        var opener = new BotChatOpener(Client(rpc), tabs, _ => false, id => { reloaded.Add(id); return Task.CompletedTask; });

        // When
        var shown = await opener.StartOverAsync("local", "bot", () => { order.Add("archive"); return Task.CompletedTask; });

        // Then
        Assert.Equal(["archive", "lookup"], order);
        Assert.Equal(old.Id, shown!.Id);
        Assert.Equal("fresh", tabs.Find(old.Id)!.Session!.SessionId);
        Assert.Equal([old.Id], reloaded);
    }

    [Fact]
    public async Task Given_the_archive_fails_When_a_bot_chat_is_started_over_Then_no_new_chat_is_made()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["session.create"] = _ => Obj("""{"session_id":"r","stored_session_id":"fresh"}""");
        var opener = new BotChatOpener(Client(rpc), new TabStore(), _ => false, _ => Task.CompletedTask);

        // When
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => opener.StartOverAsync("local", "bot", () => throw new InvalidOperationException("refused")));

        // Then
        Assert.Equal("refused", error.Message);
        Assert.DoesNotContain(rpc.Calls, c => c.Method == "session.create");
    }

    [Fact]
    public async Task Given_no_bot_chat_yet_When_clicked_Then_it_is_created_and_opens_in_one_tab()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["session.list"] = _ => Obj("""{"sessions":[]}""");
        rpc.Answers["session.create"] = _ => Obj("""{"session_id":"r","stored_session_id":"fresh"}""");
        var tabs = new TabStore();
        var opener = new BotChatOpener(Client(rpc), tabs, _ => false, _ => Task.CompletedTask);

        // When
        var shown = await opener.OpenAsync("local", "bot", null);

        // Then
        Assert.Equal((new SessionRef("bot", "fresh"), "Bot Chat"), (shown!.Session, shown.Title));
        Assert.Single(tabs.Tabs);
    }

    [Fact]
    public async Task Given_the_chat_has_its_own_window_When_clicked_Then_that_window_is_focused_and_no_tab_opens()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["session.list"] = _ => Listed("root", "tip");
        var tabs = new TabStore();
        SessionRef? focused = null;
        var opener = new BotChatOpener(Client(rpc), tabs, s => { focused = s; return true; }, _ => Task.CompletedTask);

        // When
        var shown = await opener.OpenAsync("local", "bot", null);

        // Then
        Assert.Null(shown);
        Assert.Equal(new SessionRef("bot", "tip"), focused);
        Assert.Empty(tabs.Tabs);
    }

    // ---- it is a local chat: the messaging send guard never applies ----

    [Theory]
    [InlineData("local")]
    [InlineData("gui")]
    public void Given_the_sources_a_bot_chat_has_When_checked_Then_neither_is_a_messaging_platform(string source)
    {
        // Given / When / Then
        Assert.Null(ChatSources.MessagingPlatform(source));
    }

    [Fact]
    public void Given_search_results_with_a_bot_chat_When_parsed_Then_it_is_not_a_hit()
    {
        // Given
        var body = Obj("""{"results":[{"session_id":"a","title":"Bot Chat","snippet":"x"},{"session_id":"b","title":"Plans","snippet":"y"}]}""");

        // When
        var hits = Mercury.Core.CommandCenter.SessionSearch.Parse(body, "bot", "local");

        // Then
        Assert.Equal(["b"], hits.Select(h => h.SessionId));
    }

    // ---- unread ----

    [Fact]
    public void Given_a_bot_chat_active_after_it_was_seen_When_not_viewed_Then_it_reads_unread_until_it_is_shown()
    {
        // Given
        var watch = new BotChatWatch();
        BotChatRow Row(int day) => new("local", "bot", new BotChatInfo("a", "t", "x", DateTimeOffset.UnixEpoch.AddDays(day), 1));

        // When / Then
        Assert.False(watch.IsUnread(Row(100), viewing: false));
        Assert.False(watch.IsUnread(Row(100), viewing: false));
        Assert.True(watch.IsUnread(Row(101), viewing: false));
        Assert.False(watch.IsUnread(Row(101), viewing: true));
        Assert.False(watch.IsUnread(Row(101), viewing: false));
        Assert.False(watch.IsUnread(new BotChatRow("local", "bot", null), viewing: false));
    }

    private static async Task<(FakeSessionSource Source, SessionCatalog Catalog)> LoadedAsync(Action<FakeSessionSource> setup)
    {
        var source = new FakeSessionSource();
        setup(source);
        var catalog = new SessionCatalog(source, TimeSpan.FromMilliseconds(20));
        await catalog.LoadAsync();
        return (source, catalog);
    }

    // ---- what a tab calls the chat ----

    [Theory]
    [InlineData("Bot Chat")]
    [InlineData("  Bot Chat ")]
    public void Given_a_bot_chat_tab_When_labelled_Then_it_shows_the_agent_name(string title)
    {
        // Given
        const string agent = "kHost (mac)";

        // When
        var label = BotChat.TabLabel(title, agent);
        var tooltip = BotChat.TabTooltip(title, agent);

        // Then
        Assert.Equal("kHost (mac)", label);
        Assert.Equal("kHost (mac) · Bot Chat", tooltip);
    }

    [Fact]
    public void Given_an_ordinary_chat_tab_When_labelled_Then_its_own_title_stays()
    {
        // Given
        const string title = "Pull and smoke test";

        // When
        var label = BotChat.TabLabel(title, "kHost (mac)");
        var tooltip = BotChat.TabTooltip(title, "kHost (mac)");

        // Then
        Assert.Equal(title, label);
        Assert.Equal(title, tooltip);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Given_a_bot_chat_whose_agent_name_is_unknown_When_labelled_Then_it_falls_back_to_the_chat_title(string? agent)
    {
        // Given
        const string title = "Bot Chat";

        // When
        var label = BotChat.TabLabel(title, agent);
        var tooltip = BotChat.TabTooltip(title, agent);

        // Then
        Assert.Equal("Bot Chat", label);
        Assert.Equal("Bot Chat", tooltip);
    }
}
