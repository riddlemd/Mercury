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

    // A throttled refresh: Hermes sends no live windows, only the last good reading, dated (values changed).
    private const string ThrottledAnthropic = """
        {"providers":[{"slug":"anthropic","name":"Anthropic","usage":{"windows":[],"last_known":{
          "windows":[{"label":"Current session","used_percent":40.0,"resets_at":"2026-12-16T11:30:00+00:00","scope":"account"},
                     {"label":"Current week","used_percent":62.0,"resets_at":"2026-12-19T03:00:00+00:00","scope":"account"}],
          "as_of":"2026-12-16T11:48:00+00:00","expires_at":"2026-12-16T17:48:00+00:00",
          "reason":"throttled","retry_at":"2026-12-16T12:01:00+00:00"}}}]}
        """;

    private static readonly DateTimeOffset Noon = new(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Given_a_throttled_refresh_When_the_week_is_looked_up_Then_the_last_reading_answers_marked_as_not_live()
    {
        // Given
        var anthropic = AccountUsage.Parse(JsonNode.Parse(ThrottledAnthropic))[0];

        // When
        var found = anthropic.Find(AccountUsage.Week, Noon);

        // Then
        Assert.NotNull(found);
        Assert.Equal(62.0, found!.Value.Window.UsedPercent);
        Assert.Equal("throttled", found.Value.Stale!.Reason);
        Assert.Equal(new DateTimeOffset(2026, 12, 16, 11, 48, 0, TimeSpan.Zero), found.Value.Stale.AsOf);
    }

    [Fact]
    public void Given_a_last_reading_whose_window_already_rolled_over_When_looked_up_Then_nothing_answers()
    {
        // Given
        var anthropic = AccountUsage.Parse(JsonNode.Parse(ThrottledAnthropic))[0];

        // When / Then
        Assert.Null(anthropic.Find(AccountUsage.Session, Noon));
    }

    [Fact]
    public void Given_a_last_reading_past_its_expiry_When_looked_up_Then_nothing_answers()
    {
        // Given
        var anthropic = AccountUsage.Parse(JsonNode.Parse(ThrottledAnthropic))[0];

        // When / Then
        Assert.Null(anthropic.Find(AccountUsage.Week, new DateTimeOffset(2026, 12, 16, 17, 48, 0, TimeSpan.Zero)));
    }

    [Fact]
    public void Given_live_windows_and_a_last_reading_When_looked_up_Then_the_live_window_wins()
    {
        // Given
        var last = new UsageLastKnown([new UsageWindow(AccountUsage.Week, 90, null)], Noon, Noon.AddHours(6), "failed", null);
        var provider = new ProviderUsage("anthropic", "Anthropic", [new UsageWindow(AccountUsage.Week, 10, null)], [], last);

        // When
        var found = provider.Find(AccountUsage.Week, Noon)!.Value;

        // Then
        Assert.Equal(10, found.Window.UsedPercent);
        Assert.Null(found.Stale);
    }

    [Fact]
    public void Given_a_pooled_provider_with_a_last_reading_When_looked_up_Then_the_reading_is_ignored()
    {
        // Given
        var last = new UsageLastKnown([new UsageWindow(AccountUsage.Week, 90, null)], Noon, Noon.AddHours(6), "failed", null);
        var provider = new ProviderUsage("anthropic", "Anthropic", [], [new UsageAccount("a", "unavailable", [])], last);

        // When / Then
        Assert.Null(provider.Find(AccountUsage.Week, Noon));
    }

    [Theory]
    [InlineData("throttled", "Last read 12m ago, not live. Usage reads are rate limited (next try in 1m).")]
    [InlineData("failed", "Last read 12m ago, not live. Usage could not be refreshed (next try in 1m).")]
    public void Given_a_last_reading_When_described_Then_it_says_its_age_why_and_the_next_try(string reason, string text)
    {
        // Given
        var last = new UsageLastKnown([], Noon.AddMinutes(-12), Noon.AddHours(6), reason, Noon.AddSeconds(40));

        // When / Then
        Assert.Equal(text, AccountUsage.StaleNote(last, Noon));
    }

    [Theory]
    [InlineData("""{"providers":[{"slug":"a","usage_pending":true}]}""", true)]
    [InlineData("""{"providers":[{"slug":"a","usage":{"accounts":[{"label":"x","state":"unknown"}]}}]}""", true)]
    [InlineData("""{"providers":[{"slug":"a","usage_pending":false,"usage":{"accounts":[{"label":"x","state":"ready"}]}}]}""", false)]
    public void Given_model_options_When_checked_for_pending_usage_Then_pending_rows_and_unknown_logins_count(string json, bool pending)
    {
        // Given / When / Then
        Assert.Equal(pending, AccountUsage.Pending(JsonNode.Parse(json)));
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

    private static readonly DateTimeOffset Then0 = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static UsageAccount Idle(string state, UsageLastKnown? remembered) => new("oauth-a", state, [], "fp:a", remembered);

    private static UsageLastKnown Memory(DateTimeOffset asOf, DateTimeOffset? resets, double used = 40) =>
        new([new UsageWindow(AccountUsage.Week, used, resets)], asOf, asOf + TimeSpan.FromHours(6), "failed", null, Remembered: true);

    [Fact]
    public void Given_an_unknown_login_with_a_remembered_reading_When_found_Then_it_answers_as_stale()
    {
        // Given
        var memory = Memory(Then0, Then0.AddDays(2));
        var usage = new ProviderUsage("anthropic", "Anthropic", [], [Idle("unknown", memory)]);

        // When
        var found = usage.Find(AccountUsage.Week, Then0.AddMinutes(12));

        // Then
        Assert.Equal(40, found!.Value.Window.UsedPercent);
        Assert.Same(memory, found.Value.Stale);
    }

    [Fact]
    public void Given_a_remembered_window_that_rolled_over_When_found_Then_nothing()
    {
        // Given
        var usage = new ProviderUsage("anthropic", "Anthropic", [], [Idle("unknown", Memory(Then0, Then0.AddMinutes(5)))]);

        // When
        var found = usage.Find(AccountUsage.Week, Then0.AddMinutes(12));

        // Then
        Assert.Null(found);
    }

    [Fact]
    public void Given_a_remembered_reading_past_its_expiry_When_found_Then_nothing()
    {
        // Given
        var usage = new ProviderUsage("anthropic", "Anthropic", [], [Idle("unknown", Memory(Then0, null))]);

        // When
        var found = usage.Find(AccountUsage.Week, Then0.AddHours(6));

        // Then
        Assert.Null(found);
    }

    [Fact]
    public void Given_a_live_login_after_a_remembered_one_When_found_Then_the_live_window_wins()
    {
        // Given
        var live = new UsageAccount("oauth-b", "ready", [new UsageWindow(AccountUsage.Week, 7, null)]);
        var usage = new ProviderUsage("anthropic", "Anthropic", [], [Idle("unknown", Memory(Then0, null)), live]);

        // When
        var found = usage.Find(AccountUsage.Week, Then0.AddMinutes(1));

        // Then
        Assert.Equal((7, null), (found!.Value.Window.UsedPercent, found.Value.Stale));
    }

    [Fact]
    public void Given_a_remembered_reading_without_a_retry_time_When_worded_Then_it_only_says_how_old_it_is()
    {
        // Given
        var memory = Memory(Then0, null);

        // When
        var note = AccountUsage.StaleNote(memory, Then0.AddMinutes(12));

        // Then
        Assert.Equal("Last read 12m ago, not live.", note);
    }

    [Fact]
    public void Given_a_login_id_in_the_listing_When_parsed_Then_it_is_kept()
    {
        // Given
        var options = JsonNode.Parse("""{"providers":[{"slug":"anthropic","usage":{"accounts":[{"id":"fp:a","label":"oauth-a","state":"unknown","windows":[]}]}}]}""");

        // When
        var account = AccountUsage.Parse(options)[0].Accounts[0];

        // Then
        Assert.Equal("fp:a", account.Id);
    }

    [Fact]
    public void Given_a_reading_sent_by_hermes_without_a_retry_time_When_worded_Then_it_still_says_why_and_to_try_now()
    {
        // Given
        var last = new UsageLastKnown([], Then0, Then0.AddHours(6), "failed", null);

        // When
        var note = AccountUsage.StaleNote(last, Then0.AddMinutes(12));

        // Then
        Assert.Equal("Last read 12m ago, not live. Usage could not be refreshed (next try now).", note);
    }

    [Fact]
    public void Given_a_remembered_reading_with_a_retry_time_When_worded_Then_the_why_stays()
    {
        // Given
        var last = new UsageLastKnown([], Then0, Then0.AddHours(6), "failed", Then0.AddMinutes(13), Remembered: true);

        // When
        var note = AccountUsage.StaleNote(last, Then0.AddMinutes(12));

        // Then
        Assert.Equal("Last read 12m ago, not live. Usage could not be refreshed (next try in 1m).", note);
    }

    [Fact]
    public void Given_a_remembered_window_resetting_this_instant_When_found_Then_it_is_gone()
    {
        // Given
        var usage = new ProviderUsage("anthropic", "Anthropic", [], [Idle("unknown", Memory(Then0, Then0.AddMinutes(12)))]);

        // When
        var found = usage.Find(AccountUsage.Week, Then0.AddMinutes(12));

        // Then
        Assert.Null(found);
    }

    [Fact]
    public void Given_a_remembered_week_When_the_session_window_is_asked_Then_nothing()
    {
        // Given
        var usage = new ProviderUsage("anthropic", "Anthropic", [], [Idle("unknown", Memory(Then0, null))]);

        // When
        var found = usage.Find(AccountUsage.Session, Then0.AddMinutes(1));

        // Then
        Assert.Null(found);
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
    public async Task Given_a_fresh_read_When_asked_again_Then_no_request_until_fifteen_minutes_pass()
    {
        // Given
        var now = DateTimeOffset.UnixEpoch;
        var rpc = new CountingRpc(() => Week(10));
        var monitor = new UsageMonitor(_ => rpc, () => now);
        var changed = new List<string>();
        monitor.Changed += changed.Add;
        await monitor.RefreshAsync("local");

        // When
        now += TimeSpan.FromMinutes(14);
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
    public async Task Given_a_turn_just_ended_When_forced_Then_it_reads_again_but_not_within_fifteen_minutes()
    {
        // Given
        var now = DateTimeOffset.UnixEpoch;
        var used = 10.0;
        var rpc = new CountingRpc(() => Week(used));
        var monitor = new UsageMonitor(_ => rpc, () => now);
        await monitor.RefreshAsync("local");

        // When
        now += TimeSpan.FromMinutes(14);
        await monitor.RefreshAsync("local", force: true);
        var tooSoon = rpc.Calls;
        now += TimeSpan.FromMinutes(1);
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
    public async Task Given_a_read_while_the_gateway_still_fetches_usage_When_it_answers_pending_Then_it_reads_again_shortly()
    {
        // Given
        var pending = true;
        var rpc = new CountingRpc(() => pending ? Pending() : Week(21));
        var waits = new List<TimeSpan>();
        var monitor = new UsageMonitor(_ => rpc, delay: d => { waits.Add(d); pending = false; return Task.CompletedTask; });

        // When
        await monitor.RefreshAsync("local");
        await monitor.CatchUpIdleAsync("local");

        // Then
        Assert.Equal([TimeSpan.FromSeconds(2)], waits);
        Assert.Equal(2, rpc.Calls);
        Assert.Equal(21, monitor.Get("local")![0].Windows[0].UsedPercent);
    }

    [Fact]
    public async Task Given_a_gateway_that_stays_pending_When_read_Then_it_retries_five_times_and_stops()
    {
        // Given
        var rpc = new CountingRpc(Pending);
        var waits = new List<TimeSpan>();
        var monitor = new UsageMonitor(_ => rpc, delay: d => { waits.Add(d); return Task.CompletedTask; });

        // When
        await monitor.RefreshAsync("local");
        await monitor.CatchUpIdleAsync("local");

        // Then
        Assert.Equal(6, rpc.Calls);
        Assert.Equal(new[] { 2, 3, 5, 8, 13 }.Select(s => TimeSpan.FromSeconds(s)), waits);
    }

    [Fact]
    public async Task Given_a_read_with_usage_ready_When_it_answers_Then_no_extra_read_is_scheduled()
    {
        // Given
        var rpc = new CountingRpc(() => Week(4));
        var waits = 0;
        var monitor = new UsageMonitor(_ => rpc, delay: _ => { waits++; return Task.CompletedTask; });

        // When
        await monitor.RefreshAsync("local");
        await monitor.CatchUpIdleAsync("local");

        // Then
        Assert.Equal((1, 0), (rpc.Calls, waits));
    }

    [Fact]
    public async Task Given_retries_used_up_When_a_ready_read_comes_between_Then_a_later_pending_read_catches_up_again()
    {
        // Given
        var now = DateTimeOffset.UnixEpoch;
        var pending = true;
        var rpc = new CountingRpc(() => pending ? Pending() : Week(4));
        var waits = 0;
        var monitor = new UsageMonitor(_ => rpc, () => now, _ => { waits++; return Task.CompletedTask; });
        await monitor.RefreshAsync("local");
        await monitor.CatchUpIdleAsync("local");
        pending = false;
        now += TimeSpan.FromMinutes(16);
        await monitor.RefreshAsync("local");

        // When
        pending = true;
        now += TimeSpan.FromMinutes(16);
        await monitor.RefreshAsync("local");
        await monitor.CatchUpIdleAsync("local");

        // Then
        Assert.Equal(10, waits);
    }

    private static JsonNode Pending() => new JsonObject
    {
        ["providers"] = new JsonArray(new JsonObject { ["slug"] = "anthropic", ["name"] = "Anthropic", ["usage_pending"] = true }),
    };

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
        now += TimeSpan.FromMinutes(16);
        await monitor.RefreshAsync("local");

        // Then
        Assert.Equal(2, rpc.Calls);
        Assert.Equal(9, monitor.Get("local")![0].Windows[0].UsedPercent);
    }

    private static JsonNode Pool(params (string Id, string Label, string State, double? Used)[] logins) => new JsonObject
    {
        ["providers"] = new JsonArray(new JsonObject
        {
            ["slug"] = "anthropic", ["name"] = "Anthropic",
            ["usage"] = new JsonObject
            {
                ["accounts"] = new JsonArray([.. logins.Select(l => (JsonNode)new JsonObject
                {
                    ["id"] = l.Id, ["label"] = l.Label, ["state"] = l.State,
                    ["windows"] = new JsonArray([.. l.Used is { } u ? new[] { (JsonNode)new JsonObject { ["label"] = "Current week", ["used_percent"] = u, ["resets_at"] = "2099-01-01T00:00:00Z" } } : []]),
                })]),
            },
        }),
    };

    private static async Task<(UsageMonitor Monitor, Func<DateTimeOffset> Now, Action<TimeSpan> Advance, Action<JsonNode> Answer)> PoolMonitor(JsonNode first)
    {
        var now = DateTimeOffset.UnixEpoch + TimeSpan.FromDays(30);
        var answer = first;
        var rpc = new CountingRpc(() => answer);
        var monitor = new UsageMonitor(_ => rpc, () => now);
        await monitor.RefreshAsync("local");
        return (monitor, () => now, d => now += d, a => answer = a);
    }

    [Fact]
    public async Task Given_a_pooled_login_that_goes_unknown_When_read_again_Then_its_last_windows_come_back_as_remembered()
    {
        // Given
        var (monitor, now, advance, answer) = await PoolMonitor(Pool(("fp:a", "oauth-a", "ready", 40)));
        answer(Pool(("fp:a", "oauth-a", "unknown", null)));

        // When
        advance(TimeSpan.FromMinutes(16));
        await monitor.RefreshAsync("local");

        // Then
        var found = monitor.Get("local")![0].Find(AccountUsage.Week, now());
        Assert.Equal(40, found!.Value.Window.UsedPercent);
        Assert.True(found.Value.Stale!.Remembered);
        Assert.Equal(DateTimeOffset.UnixEpoch + TimeSpan.FromDays(30), found.Value.Stale.AsOf);
        Assert.Equal("Last read 16m ago, not live.", AccountUsage.StaleNote(found.Value.Stale, now()));
    }

    [Fact]
    public async Task Given_a_ready_login_without_windows_When_read_Then_it_is_filled_from_memory_too()
    {
        // Given
        var (monitor, now, advance, answer) = await PoolMonitor(Pool(("fp:a", "oauth-a", "ready", 40)));
        answer(Pool(("fp:a", "oauth-a", "ready", null)));

        // When
        advance(TimeSpan.FromMinutes(16));
        await monitor.RefreshAsync("local");

        // Then
        Assert.Equal(40, monitor.Get("local")![0].Find(AccountUsage.Week, now())!.Value.Window.UsedPercent);
    }

    [Fact]
    public async Task Given_a_login_that_turns_unavailable_When_read_Then_it_is_not_filled()
    {
        // Given
        var (monitor, now, advance, answer) = await PoolMonitor(Pool(("fp:a", "oauth-a", "ready", 40)));
        answer(Pool(("fp:a", "oauth-a", "unavailable", null)));

        // When
        advance(TimeSpan.FromMinutes(16));
        await monitor.RefreshAsync("local");

        // Then
        Assert.Null(monitor.Get("local")![0].Find(AccountUsage.Week, now()));
    }

    [Fact]
    public async Task Given_a_login_gone_from_the_listing_When_another_comes_unknown_Then_nothing_is_borrowed()
    {
        // Given
        var (monitor, now, advance, answer) = await PoolMonitor(Pool(("fp:a", "oauth-a", "ready", 40)));
        answer(Pool(("fp:b", "oauth-b", "unknown", null)));

        // When
        advance(TimeSpan.FromMinutes(16));
        await monitor.RefreshAsync("local");

        // Then
        Assert.Null(monitor.Get("local")![0].Find(AccountUsage.Week, now()));
    }

    [Fact]
    public async Task Given_a_memory_older_than_six_hours_When_read_unknown_Then_it_is_not_used()
    {
        // Given
        var (monitor, now, advance, answer) = await PoolMonitor(Pool(("fp:a", "oauth-a", "ready", 40)));
        answer(Pool(("fp:a", "oauth-a", "unknown", null)));

        // When
        advance(TimeSpan.FromHours(6));
        await monitor.RefreshAsync("local");

        // Then
        Assert.Null(monitor.Get("local")![0].Find(AccountUsage.Week, now()));
    }

    [Fact]
    public async Task Given_a_new_good_reading_When_the_login_later_goes_unknown_Then_the_newer_numbers_are_remembered()
    {
        // Given
        var (monitor, now, advance, answer) = await PoolMonitor(Pool(("fp:a", "oauth-a", "ready", 40)));
        answer(Pool(("fp:a", "oauth-a", "ready", 55)));
        advance(TimeSpan.FromMinutes(16));
        await monitor.RefreshAsync("local");
        answer(Pool(("fp:a", "oauth-a", "unknown", null)));

        // When
        advance(TimeSpan.FromMinutes(16));
        await monitor.RefreshAsync("local");

        // Then
        Assert.Equal(55, monitor.Get("local")![0].Find(AccountUsage.Week, now())!.Value.Window.UsedPercent);
    }

    [Fact]
    public async Task Given_two_gateways_When_one_login_goes_unknown_Then_the_other_machines_memory_is_not_used()
    {
        // Given
        var now = DateTimeOffset.UnixEpoch + TimeSpan.FromDays(30);
        var rpcs = new Dictionary<string, CountingRpc>
        {
            ["laptop"] = new(() => Pool(("fp:a", "oauth-a", "ready", 40))),
            ["studio"] = new(() => Pool(("fp:a", "oauth-a", "unknown", null))),
        };
        var monitor = new UsageMonitor(gw => rpcs[gw], () => now);
        await monitor.RefreshAsync("laptop");

        // When
        await monitor.RefreshAsync("studio");

        // Then
        Assert.Null(monitor.Get("studio")![0].Find(AccountUsage.Week, now));
    }

    [Fact]
    public async Task Given_logins_without_ids_When_one_goes_unknown_Then_memory_is_matched_by_label()
    {
        // Given
        var (monitor, now, advance, answer) = await PoolMonitor(Pool(("", "oauth-a", "ready", 40)));
        answer(Pool(("", "oauth-a", "unknown", null)));

        // When
        advance(TimeSpan.FromMinutes(16));
        await monitor.RefreshAsync("local");

        // Then
        Assert.Equal(40, monitor.Get("local")![0].Find(AccountUsage.Week, now())!.Value.Window.UsedPercent);
    }

    [Fact]
    public async Task Given_a_memory_five_hours_old_When_found_after_the_six_hours_Then_it_is_gone()
    {
        // Given
        var (monitor, now, advance, answer) = await PoolMonitor(Pool(("fp:a", "oauth-a", "ready", 40)));
        answer(Pool(("fp:a", "oauth-a", "unknown", null)));
        advance(TimeSpan.FromHours(5.5));
        await monitor.RefreshAsync("local");
        var shown = monitor.Get("local")![0].Find(AccountUsage.Week, now()) is not null;

        // When
        advance(TimeSpan.FromMinutes(31));

        // Then
        Assert.True(shown);
        Assert.Null(monitor.Get("local")![0].Find(AccountUsage.Week, now()));
    }

    [Fact]
    public async Task Given_a_login_renamed_but_with_the_same_id_When_unknown_Then_memory_follows_the_id()
    {
        // Given
        var (monitor, now, advance, answer) = await PoolMonitor(Pool(("fp:a", "oauth-a", "ready", 40)));
        answer(Pool(("fp:a", "oauth-renamed", "unknown", null)));

        // When
        advance(TimeSpan.FromMinutes(16));
        await monitor.RefreshAsync("local");

        // Then
        Assert.Equal(40, monitor.Get("local")![0].Find(AccountUsage.Week, now())!.Value.Window.UsedPercent);
    }

    [Fact]
    public async Task Given_two_logins_without_ids_When_only_one_goes_unknown_Then_it_gets_its_own_numbers()
    {
        // Given
        var (monitor, now, advance, answer) = await PoolMonitor(Pool(("", "oauth-a", "ready", 40), ("", "oauth-b", "ready", 70)));
        answer(Pool(("", "oauth-a", "ready", 41), ("", "oauth-b", "unknown", null)));

        // When
        advance(TimeSpan.FromMinutes(16));
        await monitor.RefreshAsync("local");

        // Then
        var b = monitor.Get("local")![0].Accounts[1];
        Assert.Equal(70, b.Remembered!.Windows[0].UsedPercent);
    }

    [Fact]
    public async Task Given_another_provider_with_the_same_login_id_When_it_goes_unknown_Then_the_first_providers_memory_is_not_used()
    {
        // Given
        static JsonNode Rows(string slug, string state, double? used)
        {
            var node = Pool(("fp:a", "oauth-a", state, used));
            node["providers"]![0]!["slug"] = slug;
            return node;
        }
        var (monitor, _, advance, answer) = await PoolMonitor(Rows("anthropic", "ready", 40));
        answer(Rows("openai-codex", "unknown", null));

        // When
        advance(TimeSpan.FromMinutes(16));
        await monitor.RefreshAsync("local");

        // Then
        Assert.Null(monitor.Get("local")![0].Accounts[0].Remembered);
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
    public void Given_a_footer_with_the_machine_item_When_the_person_turns_it_off_and_restarts_Then_it_stays_off()
    {
        // Given
        var path = TempLayout(new ShellLayout { Footer = ["machine", "context", "cache"] });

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
    public void Given_a_footer_still_on_the_defaults_When_shown_Then_the_machine_item_leads()
    {
        // Given
        var layout = new ShellLayout();

        // When
        var shown = layout.FooterShown;

        // Then
        Assert.Null(layout.Footer);
        Assert.Equal(FooterItems.Machine, shown[0]);
        Assert.Contains((FooterItems.Machine, "Machine"), FooterItems.All);
    }

    [Fact]
    public void Given_a_layout_file_with_a_footer_seen_key_When_the_store_starts_Then_it_loads_and_the_footer_is_as_saved()
    {
        // Given
        var path = Path.Combine(Path.GetTempPath(), $"mercury-layout-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, "{\"Footer\":[\"context\",\"cache\"],\"FooterSeen\":[\"machine\"]}");

        try
        {
            // When
            var store = new ShellLayoutStore(path);

            // Then
            Assert.Equal(["context", "cache"], store.Layout.FooterShown);
        }
        finally
        {
            File.Delete(path);
        }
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
        Assert.Null(store.Layout.Footer);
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
        var host = new GatewayHost(GatewayPool.LocalId, "This device", null, null, null);

        // When
        var badge = MachineBadge.For(host, "coder");

        // Then
        Assert.Equal(new MachineBadge("This device", MachineBadge.Online, "This device · coder"), badge);
    }

    [Fact]
    public void Given_this_device_with_its_own_name_known_When_the_badge_is_built_Then_it_reads_that_name()
    {
        // Given
        var host = new GatewayHost(GatewayPool.LocalId, "This device", null, null, null);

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
