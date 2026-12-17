using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

public class SessionMeterTests
{
    private static JsonObject J(string json) => (JsonObject)JsonNode.Parse(json)!;

    // The shape of a real session.usage tick from the gateway (trimmed).
    private const string UsageTick = """{"usage":{"model":"claude-opus-5-5","context_used":52147,"context_max":1000000,"context_percent":5,"context_estimated":false,"cache_hit_pct":46,"cache_warm_until":1797467688.834},"input_tokens":4}""";

    [Fact]
    public void Given_a_usage_tick_When_applied_Then_context_and_cache_read_from_it()
    {
        // Given
        var meter = new SessionMeter();

        // When
        var next = meter.Apply("session.usage", J(UsageTick));

        // Then
        Assert.Equal((52147L, 1000000L, 5, 46), (next.ContextUsed!.Value, next.ContextMax!.Value, next.ContextPercent!.Value, next.CacheHitPercent!.Value));
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1797467688834), next.CacheWarmUntil);
    }

    [Fact]
    public void Given_a_tick_with_only_the_flat_fields_When_applied_Then_they_fill_in()
    {
        // Given
        var meter = new SessionMeter();

        // When
        var next = meter.Apply("session.usage", J("""{"context_tokens":250000,"context_length":1000000,"prompt_cache_warm_until":1797467000}"""));

        // Then
        Assert.Equal((250000L, 1000000L, 25), (next.ContextUsed!.Value, next.ContextMax!.Value, next.ContextPercent!.Value));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1797467000), next.CacheWarmUntil);
    }

    [Fact]
    public void Given_a_known_percent_When_a_new_count_arrives_without_one_Then_the_percent_follows_the_count()
    {
        // Given
        var meter = new SessionMeter().Apply("session.usage", J(UsageTick));

        // When
        var next = meter.Apply("session.usage", J("""{"usage":{"context_used":800000,"context_max":1000000}}"""));

        // Then
        Assert.Equal(80, next.ContextPercent);
    }

    [Fact]
    public void Given_a_meter_When_a_frame_carries_no_usage_Then_every_gauge_keeps_its_value()
    {
        // Given
        var meter = new SessionMeter().Apply("session.usage", J(UsageTick)).Apply("session.info", J("""{"approval_mode":"smart"}"""));

        // When
        var next = meter.Apply("message.complete", J("""{"text":"done"}""")).Apply("session.info", J("""{"running":false}""")).Apply("message.delta", J("""{"text":"x"}"""));

        // Then
        Assert.Equal(meter, next);
    }

    [Fact]
    public void Given_a_turn_ending_When_its_final_usage_arrives_Then_the_meter_takes_it()
    {
        // Given
        var meter = new SessionMeter().Apply("session.usage", J(UsageTick));

        // When
        var next = meter.Apply("message.complete", J("""{"text":"done","usage":{"context_used":60000,"context_max":1000000,"context_percent":6}}"""));

        // Then
        Assert.Equal((60000L, 6), (next.ContextUsed!.Value, next.ContextPercent!.Value));
    }

    [Fact]
    public void Given_session_info_carrying_usage_When_applied_Then_a_chat_just_opened_paints_its_gauges()
    {
        // Given
        var meter = new SessionMeter();

        // When
        var next = meter.Apply("session.info", J("""{"approval_mode":"manual","usage":{"context_used":1000,"context_max":4000,"cache_warm_until":0}}"""));

        // Then
        Assert.Equal((25, 0, "manual"), (next.ContextPercent!.Value, next.CacheSecondsLeft(DateTimeOffset.Now)!.Value, next.ApprovalMode));
    }

    [Fact]
    public void Given_a_known_count_When_a_tick_carries_only_cache_figures_Then_the_count_is_kept()
    {
        // Given
        var meter = new SessionMeter().Apply("session.usage", J(UsageTick));

        // When
        var next = meter.Apply("session.usage", J("""{"usage":{"cache_hit_pct":80},"prompt_cache_warm_until":0}"""));

        // Then
        Assert.Equal((52147L, 1000000L, 80), (next.ContextUsed!.Value, next.ContextMax!.Value, next.CacheHitPercent!.Value));
    }

    [Fact]
    public void Given_session_info_When_applied_Then_approval_mode_and_this_chats_yolo_read_from_it()
    {
        // Given
        var meter = new SessionMeter();

        // When
        var manual = meter.Apply("session.info", J("""{"approval_mode":"manual","yolo":false}"""));
        var yolo = manual.Apply("session.info", J("""{"yolo":true}"""));

        // Then
        Assert.Equal(("manual", false), (manual.ApprovalMode, manual.Yolo));
        Assert.Equal(("manual", true), (yolo.ApprovalMode, yolo.Yolo));
    }

    [Theory]
    [InlineData(90, 30)]
    [InlineData(0.4, 1)]
    [InlineData(-5, 0)]
    public void Given_a_warm_until_time_When_asked_how_long_is_left_Then_whole_seconds_rounded_up_never_negative(double secondsAhead, int left)
    {
        // Given
        var now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);
        var meter = new SessionMeter { CacheWarmUntil = now.AddSeconds(secondsAhead) };

        // When
        var result = meter.CacheSecondsLeft(now.AddSeconds(secondsAhead > 60 ? 60 : 0));

        // Then
        Assert.Equal(left, result);
    }

    [Fact]
    public void Given_no_cache_time_When_asked_Then_it_is_unknown()
    {
        // Given / When / Then
        Assert.Null(new SessionMeter().CacheSecondsLeft(DateTimeOffset.Now));
    }

    [Theory]
    [InlineData(950, "950")]
    [InlineData(999, "999")]
    [InlineData(1000, "1k")]
    [InlineData(1230, "1.2k")]
    [InlineData(52147, "52.1k")]
    [InlineData(999_400, "999.4k")]
    [InlineData(999_999, "1M")]
    [InlineData(1000000, "1M")]
    [InlineData(1250000, "1.3M")]
    [InlineData(0, "0")]
    [InlineData(-5, "0")]
    public void Given_a_token_count_When_shortened_Then_it_reads_as_the_reference_client_writes_it(long n, string said)
    {
        // Given / When / Then
        Assert.Equal(said, SessionMeter.Tokens(n));
    }

    [Fact]
    public void Given_used_and_max_When_labelled_Then_it_reads_used_over_max()
    {
        // Given
        var meter = new SessionMeter().Apply("session.usage", J(UsageTick));

        // When
        var label = meter.ContextLabel;

        // Then
        Assert.Equal("52.1k/1M", label);
    }

    [Fact]
    public void Given_an_estimated_count_When_labelled_Then_it_says_so_with_a_tilde()
    {
        // Given
        var meter = new SessionMeter { ContextUsed = 42_000, ContextMax = 200_000, ContextEstimated = true };

        // When
        var label = meter.ContextLabel;

        // Then
        Assert.Equal("~42k/200k", label);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0L)]
    public void Given_no_known_window_size_When_labelled_Then_there_is_no_size(long? max)
    {
        // Given
        var meter = new SessionMeter { ContextUsed = 1000, ContextMax = max };

        // When / Then
        Assert.Null(meter.ContextLabel);
    }

    [Fact]
    public async Task Given_an_open_chat_When_usage_and_info_frames_arrive_Then_the_sessions_meter_follows_and_listeners_hear_it()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["session.resume"] = _ => { var s = FakeRpc.Snapshot(); s["info"] = J("""{"approval_mode":"manual","usage":{"context_used":10,"context_max":100}}"""); return s; };
        rpc.Answers["session.transcript"] = _ => FakeRpc.Page(null, "q", "a");
        var session = new ChatSession(rpc, "default", "s1", true);
        await session.OpenAsync();
        var opened = session.Meter.ContextPercent;
        var heard = 0;
        session.Changed += _ => heard++;

        // When
        session.HandleEvent(new GatewayEvent("session.usage", "s1", JsonNode.Parse(UsageTick), new JsonObject { ["seq"] = 50 }));

        // Then
        Assert.Equal(("manual", 5), (session.Meter.ApprovalMode, session.Meter.ContextPercent!.Value));
        Assert.Equal(1, heard);
        Assert.Equal(10, opened);
    }

    [Fact]
    public async Task Given_an_open_chat_When_the_approval_mode_is_picked_Then_config_set_writes_it_and_a_refusal_puts_it_back()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["session.resume"] = _ => { var s = FakeRpc.Snapshot(); s["info"] = J("""{"approval_mode":"manual"}"""); return s; };
        rpc.Answers["session.transcript"] = _ => FakeRpc.Page(null, "q", "a");
        var session = new ChatSession(rpc, "default", "s1", true);
        await session.OpenAsync();

        // When
        await session.SetApprovalModeAsync("smart");
        var afterPick = session.Meter.ApprovalMode;
        rpc.Failures["config.set"] = new GatewayRpcException("config.set", 4003, "permission_denied", null);
        await session.SetApprovalModeAsync("off");

        // Then
        var sent = rpc.Calls.First(c => c.Method == "config.set").Params;
        Assert.Equal(("approvals.mode", "smart"), (sent["key"]!.GetValue<string>(), sent["value"]!.GetValue<string>()));
        Assert.Equal("smart", afterPick);
        Assert.Equal("smart", session.Meter.ApprovalMode);
        Assert.Contains("permission_denied", session.Error);
    }

    [Fact]
    public void Given_usage_reporting_compressions_When_applied_Then_the_count_is_kept_until_a_frame_carries_a_new_one()
    {
        // Given
        var meter = new SessionMeter();

        // When
        var counted = meter.Apply("session.usage", J("""{"usage":{"context_used":120000,"context_max":1000000,"compressions":3}}"""));
        var later = counted.Apply("session.usage", J("""{"usage":{"context_used":130000,"context_max":1000000}}"""));

        // Then
        Assert.Equal((3, 3), (counted.Compressions, later.Compressions));
    }
}
