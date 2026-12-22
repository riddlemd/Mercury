using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;
using Mercury.Core.Shell;

namespace Mercury.Tests;

public class AccountUsageTests
{
    // The shape the gateway sent for a pooled Anthropic login (values changed).
    private const string PooledAnthropic = """
        {"providers":[
          {"slug":"anthropic","name":"Anthropic","usage":{"accounts":[
            {"id":"fp:1","label":"claude_code","windows":[],"state":"unavailable","resets_at":null},
            {"id":"fp:2","label":"oauth-a","windows":[{"label":"Current week","used_percent":35.0,"resets_at":"2026-12-17T03:00:00+00:00","scope":"account"}],"state":"ready"}
          ]}},
          {"slug":"openrouter","name":"OpenRouter"},
          {"slug":"codex","name":"Codex","usage":{"windows":[{"label":"Current session","used_percent":12.5},{"label":"Current week","used_percent":"x"}]}}
        ]}
        """;

    [Fact]
    public void Given_model_options_When_parsed_Then_each_provider_with_usage_brings_its_windows_and_logins()
    {
        // Given / When
        var usage = AccountUsage.Parse(JsonNode.Parse(PooledAnthropic));

        // Then
        Assert.Equal(["anthropic", "codex"], usage.Select(u => u.Slug));
        var anthropic = usage[0];
        Assert.Equal(["claude_code:unavailable:0", "oauth-a:ready:1"], anthropic.Accounts.Select(a => $"{a.Label}:{a.State}:{a.Windows.Count}"));
        Assert.Equal(new UsageWindow("Current week", 35.0, new DateTimeOffset(2026, 12, 17, 3, 0, 0, TimeSpan.Zero)), anthropic.Accounts[1].Windows[0]);
        Assert.Equal([new UsageWindow("Current session", 12.5, null)], usage[1].Windows);
    }

    [Fact]
    public void Given_a_pooled_provider_When_a_window_is_looked_up_Then_the_first_usable_login_that_has_it_answers()
    {
        // Given
        var anthropic = AccountUsage.Parse(JsonNode.Parse(PooledAnthropic))[0];

        // When
        var week = anthropic.Find(AccountUsage.Week);

        // Then
        Assert.Equal(("oauth-a", 35.0), (week!.Value.Account!.Label, week.Value.Window.UsedPercent));
        Assert.Null(anthropic.Find(AccountUsage.Session));
    }

    [Fact]
    public void Given_a_limited_login_and_an_unusable_one_with_the_window_When_looked_up_Then_the_limited_one_answers()
    {
        // Given
        var w = (double used) => new UsageWindow(AccountUsage.Week, used, null);
        var provider = new ProviderUsage("anthropic", "Anthropic", [],
            [new UsageAccount("dead", "unavailable", [w(1)]), new UsageAccount("unknown", "unknown", [w(2)]), new UsageAccount("capped", "limited", [w(100)])]);

        // When / Then
        Assert.Equal("capped", provider.Find(AccountUsage.Week)!.Value.Account!.Label);
    }

    [Fact]
    public void Given_a_provider_with_its_own_windows_When_looked_up_Then_those_win_over_any_login()
    {
        // Given
        var provider = new ProviderUsage("p", "P", [new UsageWindow(AccountUsage.Week, 7, null)],
            [new UsageAccount("a", "ready", [new UsageWindow(AccountUsage.Week, 50, null)])]);

        // When
        var found = provider.Find(AccountUsage.Week)!.Value;

        // Then
        Assert.Null(found.Account);
        Assert.Equal(7, found.Window.UsedPercent);
    }

    [Theory]
    [InlineData(-5, "now")]
    [InlineData(30, "1m")]
    [InlineData(45 * 60, "45m")]
    [InlineData(2 * 3600 + 10 * 60, "2h 10m")]
    [InlineData(86400, "1d 0h")]
    [InlineData(3 * 86400 + 4 * 3600 + 59, "3d 4h")]
    public void Given_a_reset_time_When_shown_Then_it_reads_as_the_time_left(int seconds, string text)
    {
        // Given
        var now = new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

        // When / Then
        Assert.Equal(text, AccountUsage.Until(now.AddSeconds(seconds), now));
    }
}

public class FooterLayoutTests
{
    [Fact]
    public void Given_no_choice_yet_When_the_footer_renders_Then_the_defaults_show()
    {
        // Given / When / Then
        Assert.Equal(["machine", "anthropic-week", "context", "cache", "approvals"], new ShellLayout().FooterShown);
    }

    [Fact]
    public void Given_the_defaults_When_items_are_toggled_Then_a_shown_one_hides_and_a_hidden_one_joins_at_the_right()
    {
        // Given
        var layout = new ShellLayout();

        // When
        var next = layout.ToggleFooterItem(FooterItems.Cache).ToggleFooterItem(FooterItems.AnthropicSession).ToggleFooterItem("nonsense");

        // Then
        Assert.Equal(["machine", "anthropic-week", "context", "approvals", "anthropic-session"], next.FooterShown);
    }

    [Fact]
    public void Given_a_saved_footer_with_unknown_or_repeated_items_When_read_Then_only_known_items_show_once()
    {
        // Given / When
        var layout = new ShellLayout { Footer = ["context", "gone", "context", "cache"] };

        // Then
        Assert.Equal(["context", "cache"], layout.FooterShown);
    }

    [Fact]
    public void Given_an_item_with_nothing_to_show_When_the_others_are_dragged_Then_it_keeps_its_slot()
    {
        // Given: the 5-hour meter is shown but has no data, so the drag saw only the other three
        var layout = new ShellLayout { Footer = ["anthropic-week", "anthropic-session", "context", "cache"] };

        // When
        var next = layout.WithFooterOrder(["cache", "anthropic-week", "context"]);

        // Then
        Assert.Equal(["cache", "anthropic-session", "anthropic-week", "context"], next.FooterShown);
    }

    [Fact]
    public void Given_a_drag_naming_an_item_that_is_not_shown_When_applied_Then_it_does_not_appear()
    {
        // Given
        var layout = new ShellLayout { Footer = ["context", "cache"] };

        // When
        var next = layout.WithFooterOrder(["approvals", "cache", "context", "cache"]);

        // Then
        Assert.Equal(["cache", "context"], next.FooterShown);
    }

    [Fact]
    public void Given_a_changed_footer_When_the_app_restarts_Then_it_comes_back()
    {
        // Given
        var path = Path.Combine(Path.GetTempPath(), $"mercury-layout-{Guid.NewGuid():N}.json");
        try
        {
            new ShellLayoutStore(path).Update(l => l.ToggleFooterItem(FooterItems.Cache).WithFooterOrder(["context", "anthropic-week"]));

            // When
            var reloaded = new ShellLayoutStore(path);

            // Then
            Assert.Equal(["machine", "context", "anthropic-week", "approvals"], reloaded.Layout.FooterShown);
        }
        finally
        {
            File.Delete(path);
        }
    }
}

public class UsageMonitorTests
{
    private sealed class CountingRpc(Func<JsonNode?> answer) : IGatewayRpc
    {
        public int Calls;

        public Task<JsonNode?> RequestAsync(string method, JsonObject? parameters = null, TimeSpan? timeout = null, CancellationToken ct = default)
        {
            Calls++;
            Assert.Equal("model.options", method);
            return Task.FromResult(answer());
        }
    }

    private static JsonNode Week(double used) => new JsonObject
    {
        ["providers"] = new JsonArray(new JsonObject
        {
            ["slug"] = "anthropic", ["name"] = "Anthropic",
            ["usage"] = new JsonObject { ["windows"] = new JsonArray(new JsonObject { ["label"] = "Current week", ["used_percent"] = used }) },
        }),
    };

    [Fact]
    public async Task Given_a_read_still_running_When_asked_again_Then_it_joins_that_read_instead_of_sending_another()
    {
        // Given
        var pending = new TaskCompletionSource<JsonNode?>();
        var calls = 0;
        var rpc = new SlowRpc(() => { calls++; return pending.Task; });
        var monitor = new UsageMonitor(_ => rpc);
        var first = monitor.RefreshAsync("local", force: true);

        // When
        var second = monitor.RefreshAsync("local", force: true);
        pending.SetResult(Week(3));
        await Task.WhenAll(first, second);

        // Then
        Assert.Equal(1, calls);
        Assert.Same(first, second);
        Assert.Equal(3, monitor.Get("local")![0].Windows[0].UsedPercent);
    }

    private sealed class SlowRpc(Func<Task<JsonNode?>> answer) : IGatewayRpc
    {
        public Task<JsonNode?> RequestAsync(string method, JsonObject? parameters = null, TimeSpan? timeout = null, CancellationToken ct = default) => answer();
    }

    [Fact]
    public async Task Given_a_fresh_read_When_asked_again_Then_no_request_until_five_minutes_pass()
    {
        // Given
        var now = DateTimeOffset.UnixEpoch;
        var rpc = new CountingRpc(() => Week(10));
        var monitor = new UsageMonitor(_ => rpc, () => now);
        var changed = new List<string>();
        monitor.Changed += changed.Add;
        await monitor.RefreshAsync("local");

        // When
        now += TimeSpan.FromMinutes(4);
        await monitor.RefreshAsync("local");
        var afterFour = rpc.Calls;
        now += TimeSpan.FromMinutes(1);
        await monitor.RefreshAsync("local");

        // Then
        Assert.Equal((1, 2), (afterFour, rpc.Calls));
        Assert.Equal(["local", "local"], changed);
        Assert.Equal(10, monitor.Get("local")![0].Windows[0].UsedPercent);
    }

    [Fact]
    public async Task Given_a_turn_just_ended_When_forced_Then_it_reads_again_but_not_within_half_a_minute()
    {
        // Given
        var now = DateTimeOffset.UnixEpoch;
        var used = 10.0;
        var rpc = new CountingRpc(() => Week(used));
        var monitor = new UsageMonitor(_ => rpc, () => now);
        await monitor.RefreshAsync("local");

        // When
        now += TimeSpan.FromSeconds(20);
        await monitor.RefreshAsync("local", force: true);
        var tooSoon = rpc.Calls;
        now += TimeSpan.FromSeconds(10);
        used = 12;
        await monitor.RefreshAsync("local", force: true);

        // Then
        Assert.Equal((1, 2), (tooSoon, rpc.Calls));
        Assert.Equal(12, monitor.Get("local")![0].Windows[0].UsedPercent);
    }

    [Fact]
    public async Task Given_two_machines_When_each_is_read_Then_their_limits_stay_apart()
    {
        // Given
        var rpcs = new Dictionary<string, CountingRpc> { ["local"] = new(() => Week(1)), ["studio"] = new(() => Week(2)) };
        var monitor = new UsageMonitor(gw => rpcs[gw]);

        // When
        await monitor.RefreshAsync("local");
        await monitor.RefreshAsync("studio");

        // Then
        Assert.Equal((1.0, 2.0), (monitor.Get("local")![0].Windows[0].UsedPercent, monitor.Get("studio")![0].Windows[0].UsedPercent));
    }

    [Fact]
    public async Task Given_a_machine_not_connected_yet_When_asked_Then_nothing_is_recorded_so_the_next_ask_reads_at_once()
    {
        // Given
        IGatewayRpc? channel = null;
        var rpc = new CountingRpc(() => Week(5));
        var monitor = new UsageMonitor(_ => channel);
        await monitor.RefreshAsync("local");

        // When
        channel = rpc;
        await monitor.RefreshAsync("local");

        // Then
        Assert.Equal(1, rpc.Calls);
        Assert.NotNull(monitor.Get("local"));
    }

    [Fact]
    public async Task Given_a_read_that_fails_When_asked_Then_the_last_good_limits_stay()
    {
        // Given
        var now = DateTimeOffset.UnixEpoch;
        var fail = false;
        var rpc = new CountingRpc(() => fail ? throw new GatewayRpcException("model.options", 500, "boom") : Week(9));
        var monitor = new UsageMonitor(_ => rpc, () => now);
        await monitor.RefreshAsync("local");

        // When
        fail = true;
        now += TimeSpan.FromMinutes(6);
        await monitor.RefreshAsync("local");

        // Then
        Assert.Equal(2, rpc.Calls);
        Assert.Equal(9, monitor.Get("local")![0].Windows[0].UsedPercent);
    }
}

/// <summary>The footer's machine item, and how an item introduced later reaches footers people had already saved.</summary>
public class FooterMachineTests
{
    private static string TempLayout(ShellLayout saved)
    {
        var path = Path.Combine(Path.GetTempPath(), $"mercury-layout-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(saved));
        return path;
    }

    [Fact]
    public void Given_a_footer_saved_before_the_machine_item_existed_When_the_app_starts_Then_it_joins_at_the_front_once_and_that_is_saved()
    {
        // Given
        var path = TempLayout(new ShellLayout { Footer = ["context", "cache"] });

        try
        {
            // When
            var store = new ShellLayoutStore(path);
            var onDisk = System.Text.Json.JsonSerializer.Deserialize<ShellLayout>(File.ReadAllText(path))!;

            // Then
            Assert.Equal(["machine", "context", "cache"], store.Layout.FooterShown);
            Assert.Contains(FooterItems.Machine, onDisk.FooterSeen);
            Assert.Equal(["machine", "context", "cache"], onDisk.FooterShown);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Given_the_machine_item_was_offered_When_the_person_turns_it_off_and_restarts_Then_it_stays_off()
    {
        // Given
        var path = TempLayout(new ShellLayout { Footer = ["context", "cache"] });

        try
        {
            new ShellLayoutStore(path).Update(l => l.ToggleFooterItem(FooterItems.Machine));

            // When
            var reloaded = new ShellLayoutStore(path);

            // Then
            Assert.Equal(["context", "cache"], reloaded.Layout.FooterShown);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Given_a_saved_footer_that_already_shows_the_machine_When_offered_Then_it_is_not_added_twice()
    {
        // Given
        var layout = new ShellLayout { Footer = ["context", "machine"] };

        // When
        var next = layout.WithIntroducedFooterItems();

        // Then
        Assert.Equal(["context", "machine"], next.Footer!);
        Assert.Contains(FooterItems.Machine, next.FooterSeen);
        Assert.Same(next, next.WithIntroducedFooterItems());
    }

    [Fact]
    public void Given_a_footer_still_on_the_defaults_When_offered_Then_only_the_offer_is_remembered()
    {
        // Given
        var layout = new ShellLayout();

        // When
        var next = layout.WithIntroducedFooterItems();

        // Then
        Assert.Null(next.Footer);
        Assert.Contains(FooterItems.Machine, next.FooterSeen);
        Assert.Equal(FooterItems.Machine, next.FooterShown[0]);
        Assert.Contains((FooterItems.Machine, "Machine"), FooterItems.All);
    }

    [Fact]
    public void Given_no_layout_file_When_the_store_starts_Then_none_is_written_until_something_changes()
    {
        // Given
        var path = Path.Combine(Path.GetTempPath(), $"mercury-layout-{Guid.NewGuid():N}.json");

        // When
        var store = new ShellLayoutStore(path);

        // Then
        Assert.False(File.Exists(path));
        Assert.Contains(FooterItems.Machine, store.Layout.FooterSeen);
    }

    [Fact]
    public void Given_no_chat_When_the_machine_badge_is_asked_for_Then_there_is_none()
    {
        // Given / When
        var badge = MachineBadge.For(null, "default");

        // Then
        Assert.Null(badge);
    }

    [Fact]
    public void Given_this_device_When_the_badge_is_built_Then_it_reads_this_device_and_names_the_agent_in_the_tooltip()
    {
        // Given
        var host = new GatewayHost(GatewayRegistry.LocalId, "This device", null, null, null);

        // When
        var badge = MachineBadge.For(host, "coder");

        // Then
        Assert.Equal(new MachineBadge("This device", MachineBadge.Online, "This device · coder"), badge);
    }

    [Fact]
    public void Given_this_device_with_its_own_name_known_When_the_badge_is_built_Then_it_reads_that_name()
    {
        // Given
        var host = new GatewayHost(GatewayRegistry.LocalId, "This device", null, null, null);

        // When
        var badge = MachineBadge.For(host, "coder", "Tower");

        // Then
        Assert.Equal(new MachineBadge("Tower", MachineBadge.Online, "Tower · coder"), badge);
    }

    [Fact]
    public async Task Given_remotes_in_each_state_When_badges_are_built_Then_the_dot_follows_the_chats_panel_header()
    {
        // Given
        var refused = new GatewayHost("studio", "Studio", null, null, "token refused");
        // A dial in flight reads Connecting from its first moment; it is cancelled after the read.
        using var stop = new CancellationTokenSource();
        var dialingService = new GatewayService(new GatewayTarget.Remote(new Uri("http://10.255.255.1:9"), "t"));
        var dialTask = dialingService.ConnectAsync(stop.Token);
        var dialing = new GatewayHost("studio", "Studio", dialingService, null, null);
        // Nothing listens on port 1: the dial is refused at once and the service reads Failed.
        var failed = new GatewayService(new GatewayTarget.Remote(new Uri("http://127.0.0.1:1"), "t"));
        await failed.ConnectAsync();
        var down = new GatewayHost("studio", "Studio", failed, null, null);

        // When
        var states = new[] { refused, dialing, down }.Select(h => MachineBadge.For(h, "default")!.State).ToList();

        await stop.CancelAsync();
        try { await dialTask; } catch (OperationCanceledException) { }

        // Then
        Assert.Equal([MachineBadge.Offline, MachineBadge.Connecting, MachineBadge.Offline], states);
        Assert.Equal(GatewayState.Failed, failed.State);
    }

    [Fact]
    public async Task Given_a_connected_machine_listing_the_agent_When_the_badge_is_built_Then_it_is_online_and_uses_the_agents_label()
    {
        // Given
        var transport = new FakeTransport();
        transport.AutoAnswer(f => f["method"]?.GetValue<string>() == "profiles.list"
            ? System.Text.Json.Nodes.JsonNode.Parse("""{"profiles":[{"name":"default","path":"/h","is_default":true,"ui_meta":{"hermes-bots":{"title":"Helper"}}}]}""")
            : new System.Text.Json.Nodes.JsonObject());
        transport.PushReady();
        var connector = new GatewayConnector(null,
            ensure: (_, _) => Task.FromResult(new GatewayEnsureResult
            {
                State = "ready",
                Endpoint = new GatewayEndpoint { ApiOrigin = "http://127.0.0.1:1", InstanceId = "i", ProfileId = "/p", RuntimeProtocol = 1, Capabilities = ["session-authority-v1"] },
            }),
            dialLocal: (_, _) => Task.FromResult<IMessageTransport>(transport));
        var service = new GatewayService(new GatewayTarget.Local(), connector);
        await using var chats = new Mercury.Core.Sessions.ChatsService(service, new Mercury.Core.Tabs.TabStore(), gatewayId: "studio");
        await service.ConnectAsync();
        for (var i = 0; i < 200 && chats.Catalog?.Find("default") is null; i++) await Task.Delay(10);
        var host = new GatewayHost("studio", "Studio", service, chats, null);

        // When
        var badge = MachineBadge.For(host, "default");

        // Then
        Assert.Equal(new MachineBadge("Studio", MachineBadge.Online, "Studio · Helper"), badge);
    }
}
