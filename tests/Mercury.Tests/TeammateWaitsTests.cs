using System.Text.Json.Nodes;
using Mercury.Core.Gateway;
using Mercury.Core.Groups;

namespace Mercury.Tests;

public class TeammateWaitsTests
{
    private static MemberView View(string profile, string? host, MemberState state = MemberState.Idle) =>
        new(new GroupMember(profile, host ?? "far", [], $"{host ?? "far"}/{profile}"), host, host, host is null ? null : profile, profile, "red", state, null);

    private static JsonObject Row(string id, string target, string state, double since = 1_800_000_000, string? reason = null, string? waitingOn = null, string? error = null)
    {
        var row = new JsonObject { ["delivery_id"] = id, ["target"] = target, ["target_handle"] = target, ["state"] = state, ["since"] = since, ["preview"] = "Run the tests" };
        if (reason is not null) row["reason"] = reason;
        if (waitingOn is not null) row["waiting_on"] = waitingOn;
        if (error is not null) row["error"] = error;
        return row;
    }

    private static JsonObject Result(string sender, params JsonObject[] rows) => new() { ["sender"] = sender, ["deliveries"] = new JsonArray([.. rows]) };

    [Fact]
    public void Given_a_bot_delivery_list_result_When_parsed_Then_every_known_state_reads_with_its_fields()
    {
        // Given
        var result = Result("mac",
            Row("d1", "bot", "queued"), Row("d2", "bot", "claimed"), Row("d3", "bot", "working"),
            Row("d4", "bot", "waiting_on_you", waitingOn: "approval"), Row("d5", "bot", "failed", reason: "unknown_outcome"),
            Row("d6", "bot", "exploded"));

        // When
        var rows = TeammateWaits.Parse(result);

        // Then
        Assert.Equal(["d1", "d2", "d3", "d4", "d5"], rows.Select(r => r.DeliveryId));
        Assert.Equal([TeammateWaitState.Queued, TeammateWaitState.Claimed, TeammateWaitState.Working, TeammateWaitState.WaitingOnYou, TeammateWaitState.Failed], rows.Select(r => r.State));
        Assert.Equal("approval", rows[3].WaitingOn);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000), rows[0].Since);
        Assert.Equal("Run the tests", rows[0].Preview);
    }

    [Theory]
    [InlineData("queued", null, null, null, "Queued")]
    [InlineData("working", null, null, null, "Working on it")]
    [InlineData("waiting_on_you", "clarify", null, null, "Waiting on you — answer its question")]
    [InlineData("waiting_on_you", "approval", null, null, "Waiting on you — approve or deny")]
    [InlineData("failed", null, "unknown_outcome", null, "Outcome unknown")]
    [InlineData("failed", null, "provider_quota_limit", null, "Failed: its provider is out of credits")]
    [InlineData("failed", null, "unknown", "boom: disk full", "Failed: boom: disk full")]
    [InlineData("failed", null, null, null, "Failed: unknown error")]
    public void Given_a_row_When_labelled_Then_it_says_where_the_delivery_stands_in_plain_words(string state, string? waitingOn, string? reason, string? error, string label)
    {
        // Given
        var row = TeammateWaits.Parse(Result("mac", Row("d1", "bot", state, reason: reason, waitingOn: waitingOn, error: error))).Single();

        // When
        var text = row.Label;

        // Then
        Assert.Equal(label, text);
        Assert.Equal(reason == "unknown_outcome", row.UnknownOutcome);
    }

    [Fact]
    public async Task Given_a_non_default_sender_When_listed_Then_the_call_names_the_sender_profile()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers[TeammateWaits.Method] = _ => Result("mac", Row("d1", "bot", "working"));

        // When
        var rows = await TeammateWaits.ListAsync(rpc, "mac");
        var launch = await TeammateWaits.ListAsync(rpc, "default");

        // Then
        Assert.Single(rows!);
        Assert.Equal("mac", rpc.Calls.First().Params["profile"]!.GetValue<string>());
        Assert.False(rpc.Last(TeammateWaits.Method).ContainsKey("profile"));
        Assert.NotNull(launch);
    }

    [Fact]
    public async Task Given_an_older_gateway_When_listed_Then_the_answer_is_unsupported_not_an_error()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Failures[TeammateWaits.Method] = new GatewayRpcException(TeammateWaits.Method, -32601, "method not found");

        // When
        var rows = await TeammateWaits.ListAsync(rpc, "mac");

        // Then
        Assert.Null(rows);
    }

    [Fact]
    public void Given_deliveries_to_members_and_outsiders_When_mapped_to_a_group_Then_only_local_members_are_kept_newest_first()
    {
        // Given: mac and bot share machine m1; far is on another machine but also has a profile named bot.
        IReadOnlyList<MemberView> members = [View("mac", "m1"), View("bot", "m1"), View("bot", "m2")];
        var rows = TeammateWaits.Parse(Result("mac",
            Row("old", "bot", "queued", since: 100), Row("outsider", "helper", "working", since: 300), Row("new", "BOT", "working", since: 200)));

        // When
        var waits = TeammateWaits.ForGroup(members, i => i == 0 ? rows : null);

        // Then
        Assert.Equal(["new", "old"], waits.Select(w => w.Wait.DeliveryId));
        Assert.All(waits, w => Assert.Equal((0, 1), (w.Sender, w.Target)));
    }

    [Fact]
    public async Task Given_members_with_and_without_local_teammates_When_refreshed_Then_only_senders_with_one_are_asked()
    {
        // Given
        IReadOnlyList<MemberView> members = [View("mac", "m1"), View("bot", "m1"), View("solo", "m2"), View("gone", "m1", MemberState.Offline)];
        var rpc = new FakeRpc();
        rpc.Answers[TeammateWaits.Method] = p => p["profile"]?.GetValue<string>() == "mac" ? Result("mac", Row("d1", "bot", "waiting_on_you", waitingOn: "clarify")) : Result("bot");
        var book = new TeammateWaitBook();

        // When
        var changed = await book.RefreshAsync(members, host => host is "m1" or "m2" ? rpc : null);

        // Then
        Assert.True(changed);
        Assert.Equal(["bot", "mac"], rpc.Calls.Select(c => c.Params["profile"]!.GetValue<string>()).Order());
        var wait = Assert.Single(book.For(members));
        Assert.Equal((0, 1, TeammateWaitState.WaitingOnYou), (wait.Sender, wait.Target, wait.Wait.State));
    }

    [Fact]
    public async Task Given_a_poll_that_fails_after_one_that_answered_When_refreshed_Then_the_last_rows_stay_marked_stale()
    {
        // Given
        IReadOnlyList<MemberView> members = [View("mac", "m1"), View("bot", "m1")];
        var rpc = new FakeRpc();
        rpc.Answers[TeammateWaits.Method] = p => p["profile"]?.GetValue<string>() == "mac" ? Result("mac", Row("d1", "bot", "failed", reason: "unknown_outcome")) : Result("bot");
        var book = new TeammateWaitBook();
        await book.RefreshAsync(members, _ => rpc);

        // When
        rpc.Failures[TeammateWaits.Method] = new GatewayRpcException(TeammateWaits.Method, 5000, "storage_unavailable");
        var changed = await book.RefreshAsync(members, _ => rpc);

        // Then
        Assert.True(changed);
        Assert.True(book.IsStale("m1", "mac"));
        Assert.True(Assert.Single(book.For(members)).Wait.UnknownOutcome);
    }

    [Fact]
    public async Task Given_an_unchanged_answer_When_refreshed_again_Then_nothing_is_reported_changed()
    {
        // Given
        IReadOnlyList<MemberView> members = [View("mac", "m1"), View("bot", "m1")];
        var rpc = new FakeRpc();
        rpc.Answers[TeammateWaits.Method] = p => p["profile"]?.GetValue<string>() == "mac" ? Result("mac", Row("d1", "bot", "working")) : Result("bot");
        var book = new TeammateWaitBook();
        await book.RefreshAsync(members, _ => rpc);

        // When
        var changed = await book.RefreshAsync(members, _ => rpc);

        // Then
        Assert.False(changed);
    }

    [Fact]
    public async Task Given_a_machine_whose_gateway_predates_the_method_When_refreshed_twice_Then_it_is_asked_once_and_shows_nothing()
    {
        // Given
        IReadOnlyList<MemberView> members = [View("mac", "m1"), View("bot", "m1")];
        var rpc = new FakeRpc();
        rpc.Failures[TeammateWaits.Method] = new GatewayRpcException(TeammateWaits.Method, -32601, "method not found");
        var book = new TeammateWaitBook();

        // When
        await book.RefreshAsync(members, _ => rpc);
        var asked = rpc.Calls.Count;
        await book.RefreshAsync(members, _ => rpc);

        // Then
        Assert.Equal(asked, rpc.Calls.Count);
        Assert.False(book.Supported("m1"));
        Assert.Empty(book.For(members));
    }
}

public class BotLoopLimitTests
{
    private static JsonObject Config(JsonObject? guard) =>
        new() { ["gateway"] = guard is null ? new JsonObject { ["allow_all_users"] = false } : new JsonObject { ["bot_loop_guard"] = guard } };

    [Fact]
    public void Given_a_config_with_the_default_guard_When_read_Then_the_cap_is_its_max_hops()
    {
        // Given
        var config = Config(new JsonObject { ["enabled"] = true, ["max_events"] = 20, ["max_hops"] = 4 });

        // When
        var hops = BotLoopLimit.MaxHops(config);

        // Then
        Assert.Equal(4, hops);
    }

    [Fact]
    public void Given_an_older_hermes_without_the_key_When_read_Then_there_is_no_cap()
    {
        // Given: no guard at all, and a guard that predates max_hops.
        var none = Config(null);
        var older = Config(new JsonObject { ["enabled"] = true, ["max_events"] = 20 });

        // When
        var (a, b) = (BotLoopLimit.MaxHops(none), BotLoopLimit.MaxHops(older));

        // Then
        Assert.Null(a);
        Assert.Null(b);
    }

    [Theory]
    [InlineData("false")]
    [InlineData("\"off\"")]
    [InlineData("\"No\"")]
    public void Given_the_guard_turned_off_When_read_Then_there_is_no_cap(string enabled)
    {
        // Given
        var config = Config(new JsonObject { ["enabled"] = JsonNode.Parse(enabled), ["max_hops"] = 2 });

        // When
        var hops = BotLoopLimit.MaxHops(config);

        // Then
        Assert.Null(hops);
    }

    [Theory]
    [InlineData("7", 7)]
    [InlineData("7.0", 7)]
    [InlineData("\"9\"", 9)]
    [InlineData("0", 4)]
    [InlineData("2.5", 4)]
    [InlineData("true", 4)]
    [InlineData("\"many\"", 4)]
    public void Given_a_max_hops_value_When_read_Then_unusable_values_keep_hermes_default(string value, int expected)
    {
        // Given
        var config = Config(new JsonObject { ["max_hops"] = JsonNode.Parse(value) });

        // When
        var hops = BotLoopLimit.MaxHops(config);

        // Then
        Assert.Equal(expected, hops);
    }

    [Fact]
    public void Given_members_with_caps_around_the_group_limit_When_warned_Then_one_warning_per_machine_and_cap_below_it()
    {
        // Given
        (string, string, int?)[] hops =
        [
            ("tower/a", "Tower", 4), ("tower/b", "Tower", 4), ("tower/c", "Tower", 10),
            ("mac/d", "Mac", 3), ("mac/e", "Mac", null), ("far/f", "Far", 6),
        ];

        // When
        var warnings = BotLoopLimit.Warnings(6, hops);

        // Then
        Assert.Equal([("Mac", 3), ("Tower", 4)], warnings.Select(w => (w.Machine, w.MaxHops)));
        Assert.Equal(["tower/a", "tower/b"], warnings[1].Members);
        Assert.Contains("after 4 agent-to-agent messages", warnings[1].Text);
        Assert.Contains("fewer than this group's 6", warnings[1].Text);
    }

    [Fact]
    public void Given_no_group_limit_When_warned_Then_nothing_is_said()
    {
        // Given
        (string, string, int?)[] hops = [("tower/a", "Tower", 1)];

        // When
        var warnings = BotLoopLimit.Warnings(null, hops);

        // Then
        Assert.Empty(warnings);
    }
}
