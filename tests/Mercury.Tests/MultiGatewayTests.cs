using System.Text.Json;
using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;
using Mercury.Core.Sessions;
using Mercury.Core.Tabs;

namespace Mercury.Tests;

public class HermesConnectionsTests
{
    [Theory]
    [InlineData("gpubox:9119", "http://gpubox:9119")]
    [InlineData("  https://gpubox:9119/hermes/  ", "https://gpubox:9119/hermes")]
    [InlineData("http://gpubox:9119/?x=1#top", "http://gpubox:9119")]
    public void Given_a_pasted_address_When_normalized_Then_it_becomes_a_base_url(string raw, string url)
    {
        // Given / When / Then
        Assert.Equal(url, HermesConnections.NormalizeUrl(raw));
    }

    [Theory]
    [InlineData("")]
    [InlineData("ftp://gpubox")]
    [InlineData("http://user:pw@gpubox:9119")]
    public void Given_an_address_that_is_not_an_http_url_When_normalized_Then_there_is_none(string raw)
    {
        // Given / When / Then
        Assert.Null(HermesConnections.NormalizeUrl(raw));
    }

    private static JsonNode Registry(params JsonObject[] connections) =>
        new JsonObject { ["version"] = 2, ["connections"] = new JsonArray([.. connections]) };

    private static JsonObject Remote(string id, string? auth = "token", JsonNode? token = null, string url = "http://box:9119") => new()
    {
        ["id"] = id, ["kind"] = "remote", ["label"] = id.ToUpperInvariant(), ["url"] = url, ["authMode"] = auth,
        ["token"] = token ?? new JsonObject { ["encoding"] = "plain", ["value"] = "tok-" + id },
    };

    [Fact]
    public void Given_a_token_mode_remote_When_parsed_Then_it_carries_its_address_token_and_headers()
    {
        // Given
        var entry = Remote("studio");
        entry["headers"] = new JsonObject { ["CF-Access-Client-Id"] = new JsonObject { ["encoding"] = "plain", ["value"] = "abc" } };

        // When
        var remote = Assert.Single(HermesConnections.Parse(Registry(
            new JsonObject { ["id"] = "home", ["kind"] = "local", ["url"] = "http://box:1", ["token"] = "t" },
            Remote("local"),
            entry)));

        // Then
        Assert.Equal(("studio", "STUDIO", null), (remote.Id, remote.Label, remote.Problem));
        Assert.Equal(("http://box:9119/", "tok-studio", "abc"), (remote.Target!.BaseUrl.ToString(), remote.Target.SessionToken, remote.Target.Headers!["cf-access-client-id"]));
    }

    [Fact]
    public void Given_remotes_Mercury_cannot_use_When_parsed_Then_each_is_listed_with_its_reason()
    {
        // Given
        var registry = Registry(
            Remote("oauth", auth: "oauth"),
            Remote("sealed", token: new JsonObject { ["encoding"] = "safeStorage", ["value"] = "xx" }),
            Remote("none", token: new JsonObject { ["encoding"] = "plain", ["value"] = "" }),
            Remote("bad", url: "ftp://box"));

        // When
        var remotes = HermesConnections.Parse(registry);

        // Then
        Assert.All(remotes, r => Assert.Null(r.Target));
        Assert.Equal(
            ["oauth:It signs in through the browser, which Mercury doesn't support yet.",
             "sealed:Its session token is missing or stored encrypted by Hermes desktop.",
             "none:Its session token is missing or stored encrypted by Hermes desktop.",
             "bad:Its address is not an http(s) URL."],
            remotes.Select(r => $"{r.Id}:{r.Problem}"));
    }

    [Fact]
    public void Given_an_entry_without_a_label_or_auth_mode_When_parsed_Then_its_id_names_it_and_token_mode_is_assumed()
    {
        // Given
        var entry = Remote("box", auth: null);
        entry.Remove("label");

        // When
        var remote = Assert.Single(HermesConnections.Parse(Registry(entry)));

        // Then
        Assert.Equal(("box", true), (remote.Label, remote.Target is not null));
    }

    [Fact]
    public void Given_a_file_that_is_not_json_When_loaded_Then_there_are_no_remotes()
    {
        // Given
        var path = Path.GetTempFileName();
        File.WriteAllText(path, "{ not json");

        // When / Then
        try { Assert.Empty(HermesConnections.Load(path)); }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(null, false, "/u/.hermes/gateway-connections.json")]
    [InlineData("/u/.hermes/profiles/coder", false, "/u/.hermes/gateway-connections.json")]
    [InlineData("/u/.hermes/profiles/coder", true, "/u/.hermes/profiles/coder/gateway-connections.json")]
    [InlineData("/srv/hermes", false, "/srv/hermes/gateway-connections.json")]
    public void Given_a_hermes_home_When_the_registry_is_located_Then_a_profiles_folder_defers_to_the_install_root(
        string? home, bool profileHasOwn, string expected)
    {
        // Given / When
        var path = HermesConnections.Resolve(home, "/u/.hermes", p => profileHasOwn && p.Contains("/profiles/", StringComparison.Ordinal));

        // Then
        Assert.Equal(expected, path);
    }
}

public class MultiGatewayTabTests
{
    [Fact]
    public void Given_the_same_session_id_on_two_machines_When_both_open_Then_they_are_two_tabs_each_on_its_gateway()
    {
        // Given
        var tabs = new TabStore();

        // When
        var local = tabs.OpenSession(new SessionRef("default", "s1"), "here");
        var remote = tabs.OpenSession(new SessionRef("default", "s1", "studio"), "there");

        // Then
        Assert.NotEqual(local.Id, remote.Id);
        Assert.Equal(("local", "studio"), (local.Gateway, remote.Gateway));
    }

    [Fact]
    public void Given_a_remote_When_a_new_chat_opens_on_it_Then_the_tab_belongs_to_that_gateway()
    {
        // Given
        var tabs = new TabStore();

        // When
        var tab = tabs.NewChat("default", gateway: "studio");

        // Then
        Assert.Equal("studio", tab.Gateway);
        Assert.Equal("local", tabs.NewChat("default").Gateway);
    }

    [Fact]
    public void Given_a_tab_When_a_session_is_bound_to_it_Then_the_tab_follows_the_sessions_gateway()
    {
        // Given
        var tabs = new TabStore();
        var tab = tabs.NewChat("default");

        // When
        tabs.BindSession(tab.Id, new SessionRef("default", "s9", "studio"));

        // Then
        Assert.Equal(("studio", "studio"), (tabs.Find(tab.Id)!.Gateway, tabs.Find(tab.Id)!.Session!.Gateway));
    }

    [Fact]
    public void Given_tabs_on_two_machines_When_one_machines_list_names_a_chat_Then_only_its_own_tab_is_retitled()
    {
        // Given
        var tabs = new TabStore();
        tabs.OpenSession(new SessionRef("default", "same"), "here");
        tabs.OpenSession(new SessionRef("default", "same", "studio"), "there");
        var row = new SessionRow("default", "same", "Named on Studio", null, null, DateTimeOffset.Now, 1, false, false) { Gateway = "studio" };

        // When
        var retitles = ChatsService.Retitles(tabs.Tabs, "studio", (profile, id) => profile == "default" && id == "same" ? row : null).ToList();

        // Then
        Assert.Equal([(new SessionRef("default", "same", "studio"), "Named on Studio")], retitles);
    }

    [Fact]
    public void Given_tabs_saved_before_remotes_existed_When_restored_Then_they_belong_to_this_device()
    {
        // Given
        var json = """{"Tabs":[{"Id":"8f4f0d6e-8d4b-4c3e-9b8e-0a6a2f6c3d11","Profile":"default","Session":{"Profile":"default","SessionId":"s1"},"Title":"t","Draft":""}],"ActiveId":null}""";

        // When
        var snapshot = JsonSerializer.Deserialize<TabSnapshot>(json)!;

        // Then
        Assert.Equal(("local", "local"), (snapshot.Tabs[0].Gateway, snapshot.Tabs[0].Session!.Gateway));
    }

    [Fact]
    public void Given_a_remotes_sidebar_When_parsed_Then_its_rows_name_their_gateway()
    {
        // Given
        var body = JsonNode.Parse("""{"recents":{"sessions":[{"id":"s1","profile":"default","title":"x"}]}}""");

        // When
        var row = Assert.Single(GatewaySessionSource.ParseSidebar(body, "default", "studio").Rows);

        // Then
        Assert.Equal(new SessionRef("default", "s1", "studio"), row.Ref);
    }
}

public class GatewayPoolTests
{
    private static GatewayEndpoint Endpoint() => new()
    {
        ApiOrigin = "http://127.0.0.1:1", InstanceId = "i", ProfileId = "/p", RuntimeProtocol = 1, Capabilities = ["session-authority-v1"],
    };

    /// <summary>A gateway whose connect attempts follow <paramref name="attempts"/>: an exception fails one, null succeeds.</summary>
    private static (GatewayService Service, List<FakeTransport> Transports) Scripted(params Exception?[] attempts)
    {
        var transports = new List<FakeTransport>();
        var queue = new Queue<Exception?>(attempts);
        var connector = new GatewayConnector(null,
            ensure: (_, _) => queue.Dequeue() is { } failure ? Task.FromException<GatewayEnsureResult>(failure)
                : Task.FromResult(new GatewayEnsureResult { State = "ready", Endpoint = Endpoint() }),
            dialLocal: (_, _) =>
            {
                var t = new FakeTransport();
                t.AutoAnswer();
                t.PushReady();
                transports.Add(t);
                return Task.FromResult<IMessageTransport>(t);
            });
        return (new GatewayService(new GatewayTarget.Local(), connector), transports);
    }

    private static GatewayPool Pool(IEnumerable<RemoteEndpoint> remotes)
    {
        var tabs = new TabStore();
        var (local, _) = Scripted();
        var hub = new ChatHub(local, tabs);
        return new GatewayPool(local, new ChatsService(local, tabs), hub, tabs, remotes);
    }

    [Fact]
    public void Given_registered_remotes_When_the_pool_is_built_Then_this_device_leads_and_each_remote_follows_in_order()
    {
        // Given
        var target = new GatewayTarget.Remote(new Uri("http://box:9119"), "t");
        var remotes = new[]
        {
            new RemoteEndpoint("studio", "Studio", target, null),
            new RemoteEndpoint("laptop", "Laptop", null, "Its session token is missing."),
            new RemoteEndpoint("studio", "Duplicate", target, null),
        };

        // When
        var pool = Pool(remotes);

        // Then
        Assert.Equal(["local:This device", "studio:Studio", "laptop:Laptop"], pool.Hosts.Select(h => $"{h.Id}:{h.Label}"));
        Assert.NotNull(pool.ChatsFor("studio"));
        Assert.Equal("studio", pool.ChatsFor("studio")!.GatewayId);
        Assert.Null(pool.ChatsFor("laptop"));
        Assert.Equal("Its session token is missing.", pool.Find("laptop")!.Problem);
        Assert.Null(pool.ChatsFor("nowhere"));
    }

    [Fact]
    public void Given_registered_remotes_When_the_pool_is_built_Then_each_machines_connection_log_names_it_as_the_panel_does()
    {
        // Given
        var target = new GatewayTarget.Remote(new Uri("http://box:9119/?token=t"), "t");

        // When
        var pool = Pool([new RemoteEndpoint("studio", "Studio", target, null)]);

        // Then
        Assert.Equal(["This device", "Studio"], pool.Hosts.Select(h => h.Service!.LogLabel));
    }

    [Theory]
    [InlineData("The server returned status code '403' when status code '101' was expected.", true)]
    [InlineData("The server returned status code '401' when status code '101' was expected.", true)]
    [InlineData("The server returned status code '502' when status code '101' was expected.", false)]
    public void Given_a_refused_upgrade_When_classified_Then_only_401_and_403_are_auth_refusals(string message, bool auth)
    {
        // Given
        var error = new GatewayConnectException("Gateway connection failed", new System.Net.WebSockets.WebSocketException(message));

        // When / Then
        Assert.Equal(auth, GatewayService.IsAuthRefusal(error));
    }
}

public class MultiGatewayHubTests
{
    private static GatewayEndpoint Endpoint() => new()
    {
        ApiOrigin = "http://127.0.0.1:1", InstanceId = "i", ProfileId = "/p", RuntimeProtocol = 1, Capabilities = ["session-authority-v1"],
    };

    private static (GatewayService, FakeTransport) Gateway()
    {
        var transport = new FakeTransport();
        transport.AutoAnswer();
        transport.PushReady();
        var connector = new GatewayConnector(null,
            ensure: (_, _) => Task.FromResult(new GatewayEnsureResult { State = "ready", Endpoint = Endpoint() }),
            dialLocal: (_, _) => Task.FromResult<IMessageTransport>(transport));
        return (new GatewayService(new GatewayTarget.Local(), connector), transport);
    }

    [Fact]
    public async Task Given_a_remote_tab_When_only_this_device_is_connected_Then_it_waits_and_gets_its_session_once_the_remote_connects()
    {
        // Given
        var tabs = new TabStore();
        var (local, _) = Gateway();
        var (remote, _) = Gateway();
        await local.ConnectAsync();
        using var hub = new ChatHub(local, tabs);
        hub.AddGateway("studio", remote);
        var localTab = tabs.OpenSession(new SessionRef("default", "a"), "a");
        var remoteTab = tabs.OpenSession(new SessionRef("default", "b", "studio"), "b");
        var ready = new List<Guid>();
        hub.SessionReady += ready.Add;

        // When
        var before = hub.Get(remoteTab.Id);
        await remote.ConnectAsync();

        // Then
        Assert.NotNull(hub.Get(localTab.Id));
        Assert.Null(before);
        Assert.Contains(remoteTab.Id, ready);
        Assert.DoesNotContain(localTab.Id, ready.Take(1));
        Assert.NotNull(hub.Get(remoteTab.Id));
        Assert.True(hub.IsConnected("studio"));
        Assert.Same(remote, hub.GatewayFor("studio"));
    }

    [Fact]
    public async Task Given_a_group_tab_When_its_session_is_asked_for_Then_there_is_none_even_with_the_gateway_up()
    {
        // Given
        var tabs = new TabStore();
        var (local, _) = Gateway();
        await local.ConnectAsync();
        using var hub = new ChatHub(local, tabs);
        var group = tabs.OpenGroup("studio", "Studio");
        var chat = tabs.NewChat("default");

        // Then
        Assert.Null(hub.Get(group.Id));
        Assert.NotNull(hub.Get(chat.Id));
    }

    [Fact]
    public async Task Given_a_remote_tab_When_its_session_is_opened_Then_its_requests_go_to_the_remotes_socket_only()
    {
        // Given
        var tabs = new TabStore();
        var (local, localWire) = Gateway();
        var (remote, remoteWire) = Gateway();
        await local.ConnectAsync();
        await remote.ConnectAsync();
        using var hub = new ChatHub(local, tabs);
        hub.AddGateway("studio", remote);
        var tab = tabs.OpenSession(new SessionRef("default", "remote-session", "studio"), "b");
        var localBefore = localWire.AllSent.Count;

        // When
        await hub.Get(tab.Id)!.OpenAsync();

        // Then
        Assert.Contains(remoteWire.AllSent, f => f.ToJsonString().Contains("remote-session", StringComparison.Ordinal));
        Assert.DoesNotContain(localWire.AllSent.Skip(localBefore), f => f.ToJsonString().Contains("remote-session", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Given_an_open_chat_When_only_a_background_process_runs_Then_the_panel_lists_it_as_working_until_it_exits()
    {
        // Given
        var tabs = new TabStore();
        var (local, _) = Gateway();
        await local.ConnectAsync();
        using var hub = new ChatHub(local, tabs);
        var tab = tabs.OpenSession(new SessionRef("default", "parent"), "p");
        var session = hub.Get(tab.Id)!;
        var raised = 0;
        hub.SubagentsChanged += () => raised++;
        static JsonArray Proc(string status) =>
            (JsonArray)JsonNode.Parse($$"""[{"session_id":"proc_aaaaaaaaaaaa","command":"sleep 60","status":"{{status}}","exit_code":0,"uptime_seconds":5}]""")!;

        // When
        session.ApplySyntheticProcesses(Proc("running"));
        var whileRunning = hub.WithSubagentsWorking().Contains(new SessionRef("default", "parent"));
        session.ApplySyntheticProcesses(Proc("exited"));

        // Then
        Assert.True(whileRunning);
        Assert.Empty(hub.WithSubagentsWorking());
        Assert.Equal(2, raised);
    }

    [Fact]
    public async Task Given_a_chat_whose_turn_is_over_When_a_child_starts_and_finishes_Then_it_reads_busy_until_the_child_is_done()
    {
        // Given
        var tabs = new TabStore();
        var (local, localWire) = Gateway();
        await local.ConnectAsync();
        using var hub = new ChatHub(local, tabs);
        var tab = tabs.OpenSession(new SessionRef("default", "parent"), "p");
        var session = hub.Get(tab.Id)!;
        await session.OpenAsync();
        var raised = 0;
        hub.SubagentsChanged += () => raised++;
        void Push(string type, string payload) => localWire.Push(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["method"] = "event",
            ["params"] = new JsonObject { ["type"] = type, ["session_id"] = "parent", ["payload"] = JsonNode.Parse(payload) },
        });

        // When
        Push("subagent.start", """{"goal":"g","subagent_id":"sa-1"}""");
        for (var i = 0; i < 100 && !session.SubagentsWorking; i++) await Task.Delay(10);
        var busyWithoutTurn = (session.Busy, session.TurnLive);
        // A change that leaves the children as they were (the parent starts a turn) raises nothing.
        Push("message.start", """{"turn_id":"t1"}""");
        for (var i = 0; i < 100 && !session.TurnLive; i++) await Task.Delay(10);
        var duringBusy = (session.Busy, hub.WithSubagentsWorking().Contains(new SessionRef("default", "parent")), raised);
        Push("subagent.complete", """{"goal":"g","subagent_id":"sa-1","status":"completed"}""");
        for (var i = 0; i < 100 && session.SubagentsWorking; i++) await Task.Delay(10);

        // Then
        Assert.Equal((true, false), busyWithoutTurn);
        Assert.Equal((true, true, 1), duringBusy);
        Assert.False(session.SubagentsWorking);
        Assert.Empty(hub.WithSubagentsWorking());
        Assert.Equal(2, raised);
    }

    [Fact]
    public async Task Given_an_open_tab_When_reloaded_Then_a_fresh_session_takes_its_events_and_the_old_one_does_not()
    {
        // Given
        var tabs = new TabStore();
        var (local, localWire) = Gateway();
        await local.ConnectAsync();
        using var hub = new ChatHub(local, tabs);
        var tab = tabs.OpenSession(new SessionRef("default", "same"), "a");
        var old = hub.Get(tab.Id)!;
        await old.OpenAsync();
        var ready = new List<Guid>();
        hub.SessionReady += ready.Add;

        // When
        await hub.ReloadAsync(tab.Id);
        var readyOnReload = ready.ToList();
        var fresh = hub.Get(tab.Id)!;
        await fresh.OpenAsync();
        localWire.Push(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["method"] = "event",
            ["params"] = new JsonObject { ["type"] = "message.start", ["session_id"] = "same", ["payload"] = new JsonObject { ["turn_id"] = "t1" } },
        });
        for (var i = 0; i < 100 && !fresh.TurnLive; i++) await Task.Delay(10);

        // Then
        Assert.NotSame(old, fresh);
        Assert.Equal([tab.Id], readyOnReload);
        Assert.True(fresh.TurnLive);
        Assert.False(old.TurnLive);
    }

    [Fact]
    public async Task Given_a_session_id_on_both_machines_When_one_machine_sends_an_event_Then_only_that_machines_tab_takes_it()
    {
        // Given
        var tabs = new TabStore();
        var (local, localWire) = Gateway();
        var (remote, _) = Gateway();
        await local.ConnectAsync();
        await remote.ConnectAsync();
        using var hub = new ChatHub(local, tabs);
        hub.AddGateway("studio", remote);
        var here = hub.Get(tabs.OpenSession(new SessionRef("default", "same"), "a").Id)!;
        var there = hub.Get(tabs.OpenSession(new SessionRef("default", "same", "studio"), "b").Id)!;
        await here.OpenAsync();
        await there.OpenAsync();

        // When
        localWire.Push(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["method"] = "event",
            ["params"] = new JsonObject { ["type"] = "message.start", ["session_id"] = "same", ["payload"] = new JsonObject { ["turn_id"] = "t1" } },
        });
        for (var i = 0; i < 100 && !here.TurnLive; i++) await Task.Delay(10);

        // Then
        Assert.True(here.TurnLive);
        Assert.False(there.TurnLive);
    }

    [Fact]
    public async Task Given_an_approval_on_this_device_When_only_a_remote_tab_shows_that_session_id_Then_the_remote_tab_does_not_take_it()
    {
        // Given
        var tabs = new TabStore();
        var (local, localWire) = Gateway();
        var (remote, _) = Gateway();
        await local.ConnectAsync();
        await remote.ConnectAsync();
        using var hub = new ChatHub(local, tabs);
        hub.AddGateway("studio", remote);
        var there = hub.Get(tabs.OpenSession(new SessionRef("default", "same", "studio"), "b").Id)!;
        await there.OpenAsync();

        // When
        localWire.Push(new JsonObject
        {
            ["jsonrpc"] = "2.0", ["id"] = "srv-1", ["method"] = "approval",
            ["params"] = new JsonObject { ["session_id"] = "same", ["request_id"] = "q1", ["command"] = "rm x" },
        });
        for (var i = 0; i < 100 && !localWire.AllSent.Any(f => f["id"]?.ToString() == "srv-1"); i++) await Task.Delay(10);

        // Then
        Assert.Empty(there.Prompts);
        Assert.Contains(localWire.AllSent, f => f["id"]?.ToString() == "srv-1" && f["error"] is not null);
    }

    [Fact]
    public async Task Given_a_new_chat_on_a_remote_When_its_first_message_creates_the_session_Then_the_tab_is_bound_to_that_machines_session()
    {
        // Given
        var tabs = new TabStore();
        var (local, _) = Gateway();
        var (remote, remoteWire) = Gateway();
        remoteWire.AutoAnswer(f => f["method"]?.ToString() == "session.create"
            ? new JsonObject { ["session_id"] = "rt1", ["stored_session_id"] = "st1" }
            : new JsonObject());
        await local.ConnectAsync();
        await remote.ConnectAsync();
        using var hub = new ChatHub(local, tabs);
        hub.AddGateway("studio", remote);
        var tab = tabs.NewChat("default", gateway: "studio");

        // When
        await hub.Get(tab.Id)!.SendAsync("hi");

        // Then
        Assert.Equal(new SessionRef("default", "st1", "studio"), tabs.Find(tab.Id)!.Session);
    }
}
