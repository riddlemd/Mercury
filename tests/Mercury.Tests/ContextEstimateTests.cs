using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

public class ContextEstimateTests
{
    private static JsonObject Breakdown(long used, long max, int percent, bool estimated = true, int categories = 2)
    {
        var rows = new JsonArray();
        for (var i = 0; i < categories; i++) rows.Add(new JsonObject { ["id"] = $"c{i}", ["label"] = $"C{i}", ["tokens"] = 100 * (i + 1) });
        return new JsonObject
        {
            ["categories"] = rows, ["context_used"] = used, ["context_max"] = max, ["context_percent"] = percent, ["context_estimated"] = estimated,
        };
    }

    private static JsonObject SnapshotWithUsage(JsonObject? usage)
    {
        var snapshot = FakeRpc.Snapshot();
        if (usage is not null) snapshot["info"] = new JsonObject { ["usage"] = usage };
        return snapshot;
    }

    private static async Task<(FakeRpc Rpc, ChatSession Session)> OpenAsync(Func<JsonObject, JsonNode?> breakdown, JsonObject? usage = null)
    {
        var rpc = new FakeRpc();
        rpc.Answers["session.resume"] = _ => SnapshotWithUsage(usage);
        rpc.Answers["session.transcript"] = _ => new JsonObject { ["rows"] = new JsonArray() };
        rpc.Answers["session.context_breakdown"] = breakdown;
        var session = new ChatSession(rpc, "default", "s1", true) { EstimateRetry = [TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(5)] };
        await session.OpenAsync();
        return (rpc, session);
    }

    private static async Task WaitFor(Func<bool> done)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!done() && DateTime.UtcNow < until) await Task.Delay(10);
    }

    private static int Asked(FakeRpc rpc) => rpc.Calls.Count(c => c.Method == "session.context_breakdown");

    [Fact]
    public async Task Given_a_chat_that_has_not_spoken_When_opened_Then_the_footer_shows_the_estimate_marked_approximate()
    {
        // Given / When
        var (rpc, session) = await OpenAsync(_ => Breakdown(52_100, 1_000_000, 5));
        await WaitFor(() => session.Meter.ContextMax is not null);

        // Then
        Assert.Equal((5, "~52.1k/1M", true), (session.Meter.ContextPercent, session.Meter.ContextLabel, session.Meter.ContextEstimated));
        Assert.Equal("s1", rpc.Last("session.context_breakdown")["session_id"]!.GetValue<string>());
    }

    [Fact]
    public async Task Given_an_agentless_breakdown_When_opened_Then_the_chats_own_reading_stays_and_it_is_not_asked_again()
    {
        // Given
        var own = new JsonObject { ["context_used"] = 2000, ["context_max"] = 10_000 };

        // When
        var (rpc, session) = await OpenAsync(_ => Breakdown(0, 0, 0), own);
        await WaitFor(() => Asked(rpc) >= 1);
        await Task.Delay(100);

        // Then
        Assert.Equal((20, "2k/10k"), (session.Meter.ContextPercent, session.Meter.ContextLabel));
        Assert.Equal(1, Asked(rpc));
    }

    [Fact]
    public async Task Given_an_empty_answer_then_a_real_one_When_opened_Then_it_asks_again_and_shows_the_real_one()
    {
        // Given
        var answers = 0;

        // When
        var (rpc, session) = await OpenAsync(_ => answers++ == 0 ? new JsonObject { ["categories"] = new JsonArray(), ["context_max"] = 0 } : Breakdown(500, 1000, 50));
        await WaitFor(() => session.Meter.ContextMax is not null);

        // Then
        Assert.Equal(2, Asked(rpc));
        Assert.Equal(50, session.Meter.ContextPercent);
    }

    [Fact]
    public async Task Given_a_breakdown_that_keeps_failing_When_opened_Then_it_stops_after_the_ladder_and_shows_nothing()
    {
        // Given / When
        var (rpc, session) = await OpenAsync(_ => throw new GatewayRpcException("session.context_breakdown", 5000, "no_agent"));
        await WaitFor(() => Asked(rpc) >= 4);
        await Task.Delay(100);

        // Then
        Assert.Equal(4, Asked(rpc));
        Assert.Null(session.Meter.ContextPercent);
    }

    [Fact]
    public async Task Given_an_estimate_When_a_turn_runs_Then_its_streamed_usage_carries_the_gauge_and_the_old_estimate_never_returns()
    {
        // Given
        var gate = new TaskCompletionSource();
        var calls = 0;
        var (rpc, session) = await OpenAsync(_ => ++calls == 1 ? Breakdown(500, 1000, 50) : Breakdown(800, 1000, 80));
        await WaitFor(() => session.Meter.ContextPercent == 50);
        rpc.Gates["session.context_breakdown"] = gate;

        // When
        session.HandleEvent(new GatewayEvent("message.start", "s1", JsonNode.Parse("""{"turn_id":"t1"}""")));
        session.HandleEvent(new GatewayEvent("session.usage", "s1", JsonNode.Parse("""{"usage":{"context_used":700,"context_max":1000,"context_estimated":false}}""")));
        var during = (session.Meter.ContextPercent, session.Meter.ContextEstimated);
        session.HandleEvent(new GatewayEvent("message.complete", "s1", JsonNode.Parse("""{"turn_id":"t1","status":"complete","text":"ok"}""")));
        var afterBeforeRefresh = session.Meter.ContextPercent;
        await WaitFor(() => Asked(rpc) >= 2);
        gate.SetResult();
        await WaitFor(() => session.Meter.ContextPercent == 80);

        // Then
        Assert.Equal((70, false), during);
        Assert.Equal(70, afterBeforeRefresh);
        Assert.Equal(80, session.Meter.ContextPercent);
    }

    [Fact]
    public async Task Given_an_estimate_When_the_chat_is_compacted_Then_the_old_figure_is_dropped_and_it_is_measured_again()
    {
        // Given
        var gate = new TaskCompletionSource();
        var calls = 0;
        var own = new JsonObject { ["context_used"] = 100, ["context_max"] = 1000 };
        var (rpc, session) = await OpenAsync(_ => ++calls == 1 ? Breakdown(900, 1000, 90) : Breakdown(200, 1000, 20), own);
        await WaitFor(() => session.Meter.ContextPercent == 90);
        rpc.Gates["session.context_breakdown"] = gate;

        // When
        session.HandleEvent(new GatewayEvent("session.info", "s1", JsonNode.Parse("""{"usage":{"compressions":1}}""")));
        var stale = session.Meter.ContextPercent;
        await WaitFor(() => Asked(rpc) >= 2);
        gate.SetResult();
        await WaitFor(() => session.Meter.ContextPercent == 20);

        // Then
        Assert.Equal(10, stale);
        Assert.Equal(20, session.Meter.ContextPercent);
    }

    [Fact]
    public async Task Given_a_refresh_still_on_its_way_When_another_starts_Then_only_the_latest_answer_is_shown()
    {
        // Given: the older request hangs until released; the newer one answers at once
        var first = new TaskCompletionSource();
        var (rpc, session) = await OpenAsync(_ => Breakdown(100, 1000, 10));
        await WaitFor(() => session.Meter.ContextPercent == 10);
        rpc.Gates["session.context_breakdown"] = first;
        var older = session.RefreshContextEstimateAsync();
        await WaitFor(() => Asked(rpc) >= 2);
        rpc.Gates.Remove("session.context_breakdown");
        rpc.Answers["session.context_breakdown"] = _ => Breakdown(600, 1000, 60);
        await session.RefreshContextEstimateAsync();
        rpc.Answers["session.context_breakdown"] = _ => Breakdown(300, 1000, 30);

        // When
        first.SetResult();
        await older;

        // Then
        Assert.Equal(60, session.Meter.ContextPercent);
    }

    [Fact]
    public async Task Given_a_new_chat_without_a_session_When_refreshed_Then_nothing_is_asked_and_it_returns_at_once()
    {
        // Given
        var rpc = new FakeRpc();
        var session = new ChatSession(rpc, "default", null, true);
        var started = DateTime.UtcNow;

        // When
        await session.RefreshContextEstimateAsync();

        // Then
        Assert.Equal(0, Asked(rpc));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromMilliseconds(500));
    }

    [Fact]
    public async Task Given_an_estimate_When_measuring_again_keeps_failing_Then_the_old_figure_is_dropped_after_the_ladder()
    {
        // Given
        var (rpc, session) = await OpenAsync(_ => Breakdown(500, 1000, 50));
        await WaitFor(() => session.Meter.ContextPercent == 50);
        rpc.Answers["session.context_breakdown"] = _ => throw new GatewayRpcException("session.context_breakdown", 5000, "no_agent");
        var before = Asked(rpc);

        // When
        await session.RefreshContextEstimateAsync();

        // Then
        Assert.Equal(4, Asked(rpc) - before);
        Assert.Null(session.Meter.ContextPercent);
    }

    [Fact]
    public void Given_a_measured_breakdown_When_laid_over_Then_it_is_not_marked_approximate()
    {
        // Given
        var meter = new SessionMeter { ContextEstimated = true };

        // When
        var over = meter.WithEstimate(new ContextBreakdown([], 500, 1000, 50, false, 500));

        // Then
        Assert.False(over.ContextEstimated);
        Assert.Equal("500/1k", over.ContextLabel);
    }

    [Fact]
    public void Given_a_meter_When_an_estimate_is_laid_over_it_Then_only_a_breakdown_that_knows_the_window_replaces_the_figures()
    {
        // Given
        var meter = new SessionMeter { ContextUsed = 10, ContextMax = 100, Compressions = 2, CacheHitPercent = 40 };
        var known = new ContextBreakdown([], 500, 1000, 51, true, 500);
        var agentless = new ContextBreakdown([new ContextCategory("a", "A", "", 5)], 0, 0, 0, true, 5);

        // When
        var over = meter.WithEstimate(known);

        // Then
        Assert.Equal((500L, 1000L, 51, true, 2, 40), (over.ContextUsed!.Value, over.ContextMax!.Value, over.ContextPercent!.Value, over.ContextEstimated, over.Compressions!.Value, over.CacheHitPercent!.Value));
        Assert.Same(meter, meter.WithEstimate(agentless));
        Assert.Same(meter, meter.WithEstimate(null));
    }
}
