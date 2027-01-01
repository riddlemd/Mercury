using Mercury.Core.Gateway;
using Mercury.Core.Gateway.Health;
using Mercury.Core.Plugin;
using Mercury.Core.Updates;

namespace Mercury.Tests;

/// <summary>
/// A machine whose gateway is slow to come back (a Windows scheduled task): Mercury's own reconnect during the gap makes Hermes's session
/// relay start a sessions-only gateway that then blocks the real one. So Mercury holds its socket while it restarts a gateway, polls the
/// REST status only, and never counts a sessions-only gateway as the restarted one.
/// </summary>
public class RestartHoldTests
{
    // ---- the hold on the reconnect supervisor ----

    [Fact]
    public async Task Given_a_connected_gateway_When_a_restart_holds_the_reconnect_and_the_socket_drops_Then_nothing_dials_until_it_is_released()
    {
        // Given
        var gateway = new ScriptedGateway();
        await using var service = gateway.Service();
        var lines = new List<string>();
        service.Logged += lines.Add;
        service.KeepConnected();
        Assert.True(await ScriptedGateway.UntilAsync(() => service.State == GatewayState.Connected));

        // When
        var hold = service.HoldReconnect();
        gateway.Peers[0].CloseFromPeer();
        Assert.True(await ScriptedGateway.UntilAsync(() => service.State == GatewayState.Disconnected));
        await Task.Delay(150);
        var dialedWhileHeld = gateway.Attempts;
        service.Nudge();
        await service.ConnectAsync();
        await Task.Delay(50);

        // Then: no dial while held, whatever asks (the supervisor, a nudge, a direct connect), and no retry pauses pile up meanwhile
        Assert.Equal(1, dialedWhileHeld);
        Assert.Equal(1, gateway.Attempts);
        Assert.Empty(gateway.Pauses);
        Assert.True(service.ReconnectHeld);

        // When it is released
        hold.Dispose();

        // Then it reconnects by itself
        Assert.True(await ScriptedGateway.UntilAsync(() => service.State == GatewayState.Connected && gateway.Attempts == 2));
        Assert.False(service.ReconnectHeld);
        Assert.Contains(lines, l => l.Contains("reconnect held for restart"));
        Assert.Contains(lines, l => l.Contains("reconnect released"));
        Assert.True(lines.IndexOf(lines.First(l => l.Contains("reconnect held"))) < lines.IndexOf(lines.First(l => l.Contains("reconnect released"))));
    }

    [Fact]
    public async Task Given_two_restarts_hold_the_same_machine_When_one_ends_Then_it_stays_held_until_both_end()
    {
        // Given
        var gateway = new ScriptedGateway();
        await using var service = gateway.Service();
        service.KeepConnected();
        Assert.True(await ScriptedGateway.UntilAsync(() => service.State == GatewayState.Connected));
        var a = service.HoldReconnect();
        var b = service.HoldReconnect();
        gateway.Peers[0].CloseFromPeer();
        Assert.True(await ScriptedGateway.UntilAsync(() => service.State == GatewayState.Disconnected));

        // When
        a.Dispose();
        a.Dispose(); // disposing twice releases once
        await Task.Delay(100);

        // Then
        Assert.True(service.ReconnectHeld);
        Assert.Equal(1, gateway.Attempts);
        b.Dispose();
        Assert.True(await ScriptedGateway.UntilAsync(() => service.State == GatewayState.Connected));
    }

    // ---- the restart flow holds, and only REST is read ----

    private static PlatformFact Up(string name = "api_server") => new(name, "connected");

    private static GatewayFacts Full(int pid) => new() { GatewayPid = pid, Platforms = [Up()] };

    private static GatewayFacts[] Rep(GatewayFacts f, int n) => [.. Enumerable.Repeat(f, n)];

    private static GatewayFacts Stand(int pid) => new() { GatewayPid = pid, SessionsOnly = true };

    private sealed class Rig
    {
        public List<string> Events { get; } = [];
        public List<GatewayFacts> Facts { get; } = [];
        public int Restarts { get; private set; }
        public int Starts { get; private set; }
        public int Reads { get; private set; }

        /// <summary>The machine can start the full gateway in place of the stand-in (<c>POST /api/gateway/start</c>).</summary>
        public bool CanStart { get; set; }

        /// <summary>The facts a look sees: the script entry of the current restart generation, each held until the next look.</summary>
        public Rig Then(params GatewayFacts[] looks) { Facts.AddRange(looks); return this; }

        private int _at;

        public IdleRestart Idle()
        {
            Task<GatewayFacts> Read(CancellationToken _)
            {
                Reads++;
                return Task.FromResult(Facts[Math.Min(_at++, Facts.Count - 1)]);
            }
            return new IdleRestart(Read, _ => Task.FromResult<ActiveWork?>(new ActiveWork([])), () => 0,
                _ => { Restarts++; Events.Add("restart"); return Task.CompletedTask; }, (_, _) => Task.CompletedTask)
            {
                Poll = TimeSpan.FromSeconds(5), MaxBackPolls = 4, VerifyPolls = 3,
                HoldReconnect = () => { Events.Add("hold"); return new Release(Events); },
                StartGateway = CanStart ? _ => { Starts++; Events.Add("start"); return Task.CompletedTask; } : null,
            };
        }

        private sealed class Release(List<string> events) : IDisposable
        {
            private bool _done;
            public void Dispose() { if (_done) return; _done = true; events.Add("release"); }
        }
    }

    [Fact]
    public async Task Given_a_restart_When_the_gateway_comes_back_whole_Then_the_reconnect_is_held_from_the_ask_until_the_check_ends()
    {
        // Given: the look that finds the machine idle, then the old gateway winding down, then the new one up
        var rig = new Rig().Then(Full(1), Full(1), Full(2));
        var restart = rig.Idle();

        // When
        var outcome = await restart.RunAsync();

        // Then
        Assert.Equal(IdleRestartOutcome.Restarted, outcome);
        Assert.Equal(["hold", "restart", "release"], rig.Events);
    }

    [Fact]
    public async Task Given_a_retry_When_the_first_restart_left_the_gateway_sessions_only_Then_one_hold_covers_both_restarts()
    {
        // Given
        var rig = new Rig().Then(Full(1)).Then(Rep(Stand(2), 5)).Then(Full(3), Full(3));
        var restart = rig.Idle();

        // When
        var outcome = await restart.RunAsync();

        // Then: held across the pause before the retry too, or the relay could start its stand-in in that gap
        Assert.Equal(IdleRestartOutcome.Restarted, outcome);
        Assert.Equal(["hold", "restart", "restart", "release"], rig.Events);
    }

    [Fact]
    public async Task Given_a_restart_that_throws_When_it_ends_Then_the_hold_is_released()
    {
        // Given
        var events = new List<string>();
        var restart = new IdleRestart(_ => Task.FromResult(Full(1)), _ => Task.FromResult<ActiveWork?>(new ActiveWork([])), () => 0,
            _ => throw new HttpRequestException("refused"), (_, _) => Task.CompletedTask)
        {
            HoldReconnect = () => { events.Add("hold"); return new ReleaseProbe(events); },
        };

        // When
        await Assert.ThrowsAsync<HttpRequestException>(() => restart.RunAsync());

        // Then
        Assert.Equal(["hold", "release"], events);
    }

    private sealed class ReleaseProbe(List<string> events) : IDisposable
    {
        public void Dispose() => events.Add("release");
    }

    [Fact]
    public async Task Given_a_busy_machine_When_the_restart_waits_for_idle_Then_the_reconnect_is_not_held_until_nothing_runs()
    {
        // Given: busy for two looks, then idle
        var events = new List<string>();
        var busy = 2;
        var busyWhenHeld = true;
        var restart = new IdleRestart(_ => Task.FromResult(Full(1) with { Busy = busy > 0 }),
            _ => Task.FromResult<ActiveWork?>(new ActiveWork([])), () => 0,
            _ => { events.Add("restart"); return Task.CompletedTask; }, (_, _) => { busy--; return Task.CompletedTask; })
        {
            MaxBackPolls = 3, VerifyPolls = 1,
            HoldReconnect = () => { busyWhenHeld = busy > 0; events.Add("hold"); return new ReleaseProbe(events); },
        };

        // When
        await restart.RunAsync();

        // Then
        Assert.False(busyWhenHeld);
        Assert.Equal("hold", events[0]);
    }

    // ---- a sessions-only gateway is not back ----

    [Fact]
    public async Task Given_a_sessions_only_gateway_with_a_new_pid_answers_first_When_the_full_one_follows_Then_the_restart_counts_once_and_no_retry_is_needed()
    {
        // Given
        var rig = new Rig().Then(Full(1), Stand(2), Stand(2), Full(3), Full(3));
        var restart = rig.Idle();
        var retried = false;
        restart.Retrying = _ => retried = true;

        // When
        var outcome = await restart.RunAsync();

        // Then
        Assert.Equal(IdleRestartOutcome.Restarted, outcome);
        Assert.Equal(1, rig.Restarts);
        Assert.False(retried);
    }

    [Fact]
    public async Task Given_the_machine_stays_sessions_only_after_the_restart_When_the_wait_ends_Then_it_is_retried_once_and_the_log_says_sessions_only_not_api_server()
    {
        // Given
        var rig = new Rig().Then(Full(1)).Then(Rep(Stand(2), 5)).Then(Full(3), Full(3));
        var restart = rig.Idle();
        var log = new List<string>();
        var retrying = new List<int>();
        restart.Log = log.Add;
        restart.Retrying = broken => retrying.Add(broken.Count);

        // When
        var outcome = await restart.RunAsync();

        // Then
        Assert.Equal(IdleRestartOutcome.Restarted, outcome);
        Assert.Equal(2, rig.Restarts);
        Assert.Equal([0], retrying);
        Assert.Contains(log, l => l.Contains("sessions-only after restart") && l.Contains("retry"));
        Assert.DoesNotContain(log, l => l.Contains("didn't start"));
    }

    [Fact]
    public async Task Given_only_the_stand_in_answers_When_the_machine_can_start_the_full_gateway_Then_the_retry_is_a_start_with_the_reconnect_still_held()
    {
        // Given
        var rig = new Rig { CanStart = true }.Then(Full(1)).Then(Rep(Stand(2), 5)).Then(Full(3), Full(3));
        var log = new List<string>();
        var restart = rig.Idle();
        restart.Log = log.Add;

        // When
        var outcome = await restart.RunAsync();

        // Then: one restart, one start that replaces the stand-in, one hold across both
        Assert.Equal(IdleRestartOutcome.Restarted, outcome);
        Assert.Equal(["hold", "restart", "start", "release"], rig.Events);
        Assert.Contains(log, l => l.Contains("sessions-only after restart") && l.Contains("starting the full gateway") && l.Contains("retry"));
    }

    [Fact]
    public async Task Given_the_stand_in_is_still_all_that_answers_after_the_start_When_the_wait_ends_Then_it_needs_you_after_exactly_one_restart_and_one_start()
    {
        // Given
        var rig = new Rig { CanStart = true }.Then(Full(1)).Then(Rep(Stand(2), 60));
        var restart = rig.Idle();

        // When
        var outcome = await restart.RunAsync();

        // Then
        Assert.Equal(IdleRestartOutcome.PlatformDown, outcome);
        Assert.True(restart.SessionsOnly);
        Assert.Equal((1, 1), (rig.Restarts, rig.Starts));
    }

    [Fact]
    public async Task Given_a_stand_in_that_does_not_hand_over_When_ninety_seconds_of_looks_pass_Then_the_wait_gives_up_on_it_and_starts_the_full_gateway()
    {
        // Given: without the cap the look after the stand-ins would find the full gateway and no start would be needed; with it the wait
        // ends at three looks (15 s here) and the start is the recovery
        var rig = new Rig { CanStart = true }.Then(Full(1)).Then(Rep(Stand(2), 4)).Then(Full(3), Full(3));
        var restart = rig.Idle();
        restart.MaxBackPolls = 36;
        restart.SessionsOnlyWait = TimeSpan.FromSeconds(15);

        // When
        var outcome = await restart.RunAsync();

        // Then
        Assert.Equal(IdleRestartOutcome.Restarted, outcome);
        Assert.Equal(1, rig.Starts);
    }

    [Theory]
    [InlineData(90, 5, 18)]
    [InlineData(1, 5, 1)]
    [InlineData(90, 0, int.MaxValue)]
    public void Given_a_wait_and_a_poll_When_counted_Then_the_stand_in_gets_that_many_looks_and_at_least_one(int seconds, int poll, int looks) =>
        Assert.Equal(looks, SafeGatewayRestart.StandInLooks(TimeSpan.FromSeconds(seconds), TimeSpan.FromSeconds(poll)));

    [Fact]
    public async Task Given_only_the_stand_in_answers_the_safe_restart_When_it_can_start_the_full_gateway_Then_it_starts_it_with_the_reconnect_held_and_ends_restarted()
    {
        // Given
        var events = new List<string>();
        var looks = new Queue<GatewayFacts>(new[] { Full(1) }.Concat(Rep(Stand(2), 4)).Concat(Rep(Full(3), 5)));
        var safe = new SafeGatewayRestart(_ => Task.FromResult(looks.Count > 1 ? looks.Dequeue() : looks.Peek()),
            _ => { events.Add("restart"); return Task.CompletedTask; }, (_, _) => Task.CompletedTask)
        {
            MaxBackPolls = 4,
            HoldReconnect = () => { events.Add("hold"); return new ReleaseProbe(events); },
            StartGateway = _ => { events.Add("start"); return Task.CompletedTask; },
        };

        // When
        var outcome = await safe.RunAsync();

        // Then
        Assert.Equal(RestartOutcome.Restarted, outcome);
        Assert.Equal(["hold", "restart", "start", "release"], events);
    }

    [Fact]
    public async Task Given_the_machine_is_sessions_only_after_the_retry_too_When_the_wait_ends_Then_it_ends_as_needs_you_with_sessions_only_named()
    {
        // Given
        var rig = new Rig().Then(Full(1)).Then(Rep(Stand(2), 40));
        var restart = rig.Idle();
        var log = new List<string>();
        restart.Log = log.Add;

        // When
        var outcome = await restart.RunAsync();

        // Then
        Assert.Equal(IdleRestartOutcome.PlatformDown, outcome);
        Assert.True(restart.SessionsOnly);
        Assert.Empty(restart.Broken);
        Assert.Equal(2, rig.Restarts);
        Assert.DoesNotContain(log, l => l.Contains("didn't start"));
    }

    [Fact]
    public async Task Given_the_stand_in_is_all_that_answers_while_the_platforms_are_read_When_the_look_budget_ends_Then_it_is_not_reported_restarted_and_is_retried()
    {
        // Given: the new gateway answers full, then every verification look finds the stand-in (a late relay start); the retry is whole
        var rig = new Rig().Then(Full(1), Full(2), Stand(2), Stand(2), Stand(2), Stand(2), Full(3), Full(3));

        // When
        var outcome = await rig.Idle().RunAsync();

        // Then
        Assert.Equal(IdleRestartOutcome.Restarted, outcome);
        Assert.Equal(2, rig.Restarts);
    }

    [Fact]
    public async Task Given_a_gateway_that_was_sessions_only_from_the_start_When_it_is_still_after_the_restart_Then_it_is_not_reported_restarted()
    {
        // Given: nothing was serving before, so no platform can be blamed; only the mode tells
        var rig = new Rig().Then(Stand(1)).Then(Rep(Stand(2), 40));

        // When
        var outcome = await rig.Idle().RunAsync();

        // Then
        Assert.Equal(IdleRestartOutcome.PlatformDown, outcome);
    }

    [Fact]
    public async Task Given_a_stand_in_that_still_lists_platforms_from_a_past_life_When_verified_Then_it_is_pending_and_no_platform_is_blamed()
    {
        // Given: a sessions-only gateway's status can carry the last full gateway's platform snapshot (a parked api_server)
        var parked = new PlatformFact("api_server", "fatal", "bind_error", "Could not bind 192.0.2.10:8642: address already in use", true);
        var rig = new Rig().Then(Full(1), Full(2)).Then(Rep(Stand(2) with { Platforms = [parked] }, 6)).Then(Full(3), Full(3));
        var restart = rig.Idle();
        var log = new List<string>();
        var retrying = new List<int>();
        restart.Log = log.Add;
        restart.Retrying = broken => retrying.Add(broken.Count);

        // When
        var outcome = await restart.RunAsync();

        // Then
        Assert.Equal(IdleRestartOutcome.Restarted, outcome);
        Assert.Equal([0], retrying);
        Assert.Contains(log, l => l.Contains("sessions-only after restart"));
        Assert.DoesNotContain(log, l => l.Contains("didn't start"));
    }

    [Fact]
    public async Task Given_nothing_was_serving_before_When_the_stand_in_answers_during_verification_and_the_full_gateway_follows_Then_it_waits_for_it()
    {
        // Given: no platform to compare, so only the mode says the late stand-in isn't the result
        var bare = new GatewayFacts { GatewayPid = 1 };
        var rig = new Rig().Then(bare, bare with { GatewayPid = 2 }, Stand(2), bare with { GatewayPid = 2 });

        // When
        var outcome = await rig.Idle().RunAsync();

        // Then
        Assert.Equal(IdleRestartOutcome.Restarted, outcome);
        Assert.Equal(1, rig.Restarts);
    }

    [Fact]
    public async Task Given_only_the_stand_in_after_the_restart_When_the_retry_cannot_run_because_the_service_is_gone_Then_it_still_reads_sessions_only()
    {
        // Given
        var rig = new Rig().Then(Full(1)).Then(Rep(Stand(2), 4)).Then(Stand(2) with { Supervision = GatewaySupervision.None });
        var restart = rig.Idle();

        // When
        var outcome = await restart.RunAsync();

        // Then
        Assert.Equal(IdleRestartOutcome.PlatformDown, outcome);
        Assert.True(restart.SessionsOnly);
        Assert.Equal(1, rig.Restarts);
    }

    // ---- the safe restart (Settings, peer links, the health popover) ----

    [Fact]
    public async Task Given_the_safe_restart_When_the_gateway_comes_back_sessions_only_Then_it_holds_the_reconnect_and_ends_as_sessions_only_not_restarted()
    {
        // Given
        var events = new List<string>();
        var looks = new Queue<GatewayFacts>(new[] { Full(1) }.Concat(Rep(Stand(2), 10)));
        var safe = new SafeGatewayRestart(_ => Task.FromResult(looks.Count > 1 ? looks.Dequeue() : looks.Peek()),
            _ => { events.Add("restart"); return Task.CompletedTask; }, (_, _) => Task.CompletedTask)
        {
            MaxBackPolls = 4,
            HoldReconnect = () => { events.Add("hold"); return new ReleaseProbe(events); },
        };

        // When
        var outcome = await safe.RunAsync();

        // Then
        Assert.Equal(RestartOutcome.SessionsOnly, outcome);
        Assert.Equal(["hold", "restart", "release"], events);
        Assert.Contains("sessions-only", PluginWording.OutcomeNote(outcome, "Studio", null)!);
    }
}
