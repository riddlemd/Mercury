using Mercury.Core.Gateway;
using Mercury.Core.Gateway.Health;
using Mercury.Core.Groups.Store;
using Mercury.Core.Plugin;
using Mercury.Core.Updates;
using static Mercury.Tests.PluginUpdateFlowTests;

namespace Mercury.Tests;

/// <summary>
/// The plugin update on a machine whose gateway is slow to come back: the reconnect is held for the whole restart, a sessions-only gateway
/// never counts as restarted, a dropped connection never fails or blocks a plugin check, and the Restart gateway button shows only when it
/// is the answer (never while a phase runs or between phases).
/// </summary>
public class RestartRobustPluginTests
{
    private static readonly IReadOnlyList<PluginFile> Package =
        [new("plugin.yaml", "name: mercury\nversion: \"0.2.0\"\n"), new("__init__.py", "VERSION = \"0.2.0\"\n")];

    private static ActiveWork Busy(params string[] titles) => new([.. titles.Select(t => new ActiveWorkUnit("chat", t, "default", false))]);

    private static PlatformFact Up() => new("api_server", "connected");

    private static GatewayFacts Full(int pid) => new() { GatewayPid = pid, Platforms = [Up()] };

    private static GatewayFacts Stand(int pid) => new() { GatewayPid = pid, SessionsOnly = true };

    private sealed class Rig
    {
        public FlowMachine Machine { get; } = new();
        public MachinePlugin Plugin { get; }
        public int Holds;
        public int Released;
        public bool Held => Holds > Released;

        /// <summary>Called when the machine's gateway goes down: what the relay starts if Mercury connects in the gap.</summary>
        public Func<bool, int, GatewayFacts> AfterRestart { get; set; }

        public List<(PluginPhase Phase, PluginState State, PluginGate Gate, bool Offered, bool Held)> Seen { get; } = [];

        public Rig(bool outdated = true, bool hold = true, Func<bool>? connected = null)
        {
            Machine.Install(outdated ? "0.1.0" : "0.2.0");
            Machine.Gateway = Full(1);
            // A slow machine: a connect in the gap (nothing held) makes the relay start the stand-in first.
            AfterRestart = (held, n) => held ? Full(10 + n) : Stand(10 + n);
            Machine.OnRestart = () => Machine.Gateway = AfterRestart(Held, Machine.Restarts);
            Plugin = new MachinePlugin("studio", "Studio", () => Machine, "0.2.0", Package, connected ?? (() => true))
            {
                RestartPoll = TimeSpan.FromSeconds(5), RestartMaxBackPolls = 3, Delay = (_, _) => Task.CompletedTask, DoneClearAfter = null,
                SlowRetryDelay = TimeSpan.Zero,
            };
            if (hold) Plugin.HoldReconnect = () => { Holds++; return new Release(this); };
            Plugin.Changed += () => Seen.Add((Plugin.Phase, Plugin.State, Plugin.Gate, Offered(Plugin), Held));
        }

        private sealed class Release(Rig rig) : IDisposable
        {
            private bool _done;
            public void Dispose() { if (_done) return; _done = true; rig.Released++; }
        }
    }

    private static UpdatesView View(MachinePlugin plugin) => UpdatesModel.Build([plugin], [], new PluginUpdateAll(() => [plugin]), "local");

    private static IEnumerable<ItemAction> Actions(MachinePlugin plugin) => View(plugin).Sections.SelectMany(s => s.Plugin?.Actions ?? []);

    private static bool Offered(MachinePlugin plugin) => Actions(plugin).Contains(ItemAction.RestartGateway);

    // ---- 1: the hold ----

    [Fact]
    public async Task Given_a_slow_machine_When_the_plugin_is_updated_Then_the_reconnect_is_held_at_the_restart_so_the_full_gateway_comes_back_first_time()
    {
        // Given: the machine answers sessions-only whenever something connects while its gateway is down
        var rig = new Rig();
        await rig.Plugin.CheckAsync();

        // When
        await rig.Plugin.InstallAsync();

        // Then
        Assert.Equal(1, rig.Machine.Restarts);
        Assert.Equal(1, rig.Holds);
        Assert.Equal(1, rig.Released);
        Assert.Equal(PluginPhase.Done, rig.Plugin.Phase);
        Assert.True(rig.Plugin.Restarted);
        Assert.DoesNotContain(rig.Seen, s => s.Phase == PluginPhase.PlatformDown);
        // Held through every restart phase, released once it is over
        Assert.All(rig.Seen.Where(s => s.Phase is PluginPhase.Restarting or PluginPhase.CheckingGateway), s => Assert.True(s.Held));
        Assert.False(rig.Held);
    }

    [Fact]
    public async Task Given_no_hold_When_the_same_machine_is_updated_Then_the_stand_in_wins_the_race_which_is_what_the_hold_prevents()
    {
        // Given: the control run, with no way to hold
        var rig = new Rig(hold: false);
        await rig.Plugin.CheckAsync();

        // When
        await rig.Plugin.InstallAsync();

        // Then
        Assert.Equal(PluginPhase.PlatformDown, rig.Plugin.Phase);
    }

    [Fact]
    public async Task Given_the_machine_stays_sessions_only_When_the_update_finishes_Then_it_needs_you_in_plain_words_and_never_blames_the_api_server()
    {
        // Given
        var rig = new Rig();
        rig.Machine.OnRestart = () => rig.Machine.Gateway = Stand(10 + rig.Machine.Restarts);
        await rig.Plugin.CheckAsync();
        var notes = new List<string>();
        rig.Plugin.Note += notes.Add;

        // When
        await rig.Plugin.InstallAsync();

        // Then
        Assert.Equal(PluginPhase.PlatformDown, rig.Plugin.Phase);
        Assert.Equal((1, 1), (rig.Machine.Restarts, rig.Machine.Starts));
        Assert.True(rig.Plugin.SessionsOnly);
        Assert.Equal("Studio's gateway came back in sessions-only mode (no messaging, no api_server)", PluginWording.PlatformDown(rig.Plugin));
        Assert.Equal(PluginWording.PlatformDown(rig.Plugin), PluginWording.NeedsYou(rig.Plugin));
        Assert.DoesNotContain(notes, n => n.Contains("didn't start"));
        Assert.Contains(notes, n => n.Contains("sessions-only after restart"));
        var item = View(rig.Plugin).Sections.Single().Plugin!;
        Assert.Contains("sessions-only", item.Problem);
        Assert.Contains(ItemAction.RestartGateway, item.Actions);
    }

    [Fact]
    public async Task Given_the_restart_leaves_only_the_stand_in_When_the_update_finishes_Then_the_one_retry_is_a_start_of_the_full_gateway_and_the_machine_is_done()
    {
        // Given: the first restart ends with the stand-in answering; a start replaces it
        var rig = new Rig();
        rig.Machine.OnRestart = () => rig.Machine.Gateway = Stand(10 + rig.Machine.Restarts);
        rig.Machine.OnStart = () => rig.Machine.Gateway = Full(50);
        await rig.Plugin.CheckAsync();

        // When
        await rig.Plugin.InstallAsync();

        // Then: one restart, one start, one hold over both, and no needs-you at any step
        Assert.Equal((1, 1), (rig.Machine.Restarts, rig.Machine.Starts));
        Assert.Equal(1, rig.Holds);
        Assert.Equal(PluginPhase.Done, rig.Plugin.Phase);
        Assert.DoesNotContain(rig.Seen, s => s.Phase == PluginPhase.PlatformDown || s.Offered);
    }

    [Fact]
    public async Task Given_a_sessions_only_machine_When_the_person_presses_Restart_gateway_and_it_comes_back_whole_Then_it_is_done_and_the_note_is_gone()
    {
        // Given
        var rig = new Rig();
        rig.Machine.OnRestart = () => rig.Machine.Gateway = Stand(10 + rig.Machine.Restarts);
        await rig.Plugin.CheckAsync();
        await rig.Plugin.InstallAsync();
        Assert.Equal(PluginPhase.PlatformDown, rig.Plugin.Phase);
        rig.Machine.OnRestart = () => rig.Machine.Gateway = Full(10 + rig.Machine.Restarts);

        // When
        await rig.Plugin.RestartWhenIdleAsync();

        // Then
        Assert.Equal(PluginPhase.Done, rig.Plugin.Phase);
        Assert.False(rig.Plugin.SessionsOnly);
    }

    // ---- 3: checks across a restart ----

    private static async Task<(FlowMachine Machine, MachinePlugin Plugin, List<(PluginState State, PluginGate Gate, string? Error)> Seen)> CurrentAsync(bool checkFirst = true)
    {
        var machine = new FlowMachine();
        machine.Install("0.2.0");
        var plugin = new MachinePlugin("studio", "Studio", () => machine, "0.2.0", Package) { SlowRetryDelay = TimeSpan.Zero, DoneClearAfter = null };
        if (checkFirst) await plugin.CheckAsync();
        var seen = new List<(PluginState, PluginGate, string?)>();
        plugin.Changed += () => seen.Add((plugin.State, plugin.Gate, plugin.Error));
        return (machine, plugin, seen);
    }

    public static TheoryData<string> Dropped => new()
    {
        "closed", "connect", "http", "wrapped",
    };

    private static Exception Drop(string kind) => kind switch
    {
        "closed" => new GatewayDisconnectedException("Gateway closed the connection"),
        "connect" => new GatewayConnectException("Gateway closed before gateway.ready"),
        "http" => new HttpRequestException("The response ended prematurely"),
        _ => new MachineFilesException("read failed", new GatewayDisconnectedException("Gateway closed the connection")),
    };

    [Theory]
    [MemberData(nameof(Dropped))]
    public async Task Given_a_ready_machine_When_the_connection_drops_during_a_check_Then_the_answer_is_kept_never_failed_or_blocked_and_it_is_tried_again(string kind)
    {
        // Given
        var (machine, plugin, seen) = await CurrentAsync();
        machine.ProfilesStep = n => n <= 3 ? throw Drop(kind) : Task.CompletedTask;
        var before = machine.ProfileReads;

        // When: two dropped tries, then the machine answers
        await plugin.CheckAsync();

        // Then
        Assert.Equal(3, machine.ProfileReads - before);
        Assert.All(seen, s => { Assert.NotEqual(PluginState.Failed, s.State); Assert.Equal(PluginGate.Open, s.Gate); Assert.Null(s.Error); });
        Assert.Equal(PluginState.Current, plugin.State);
    }

    [Fact]
    public async Task Given_a_ready_machine_When_every_try_is_dropped_Then_it_stays_ready_with_no_error_and_says_so_in_the_log()
    {
        // Given
        var (machine, plugin, seen) = await CurrentAsync();
        var notes = new List<string>();
        plugin.Note += notes.Add;
        machine.ProfilesStep = _ => throw Drop("closed");
        var before = machine.ProfileReads;

        // When
        await plugin.CheckAsync();

        // Then: three tries, then it stops and keeps the answer
        Assert.Equal(3, machine.ProfileReads - before);
        Assert.Equal(PluginState.Current, plugin.State);
        Assert.Equal(PluginGate.Open, plugin.Gate);
        Assert.Null(plugin.Error);
        Assert.All(seen, s => Assert.NotEqual(PluginState.Failed, s.State));
        Assert.Contains(notes, n => n.Contains("check try 1 dropped"));
    }

    [Fact]
    public async Task Given_a_first_check_that_is_dropped_on_every_try_When_it_ends_Then_the_machine_is_neither_failed_nor_blocked()
    {
        // Given
        var (machine, plugin, seen) = await CurrentAsync(checkFirst: false);
        machine.ProfilesStep = _ => throw Drop("closed");

        // When
        await plugin.CheckAsync();

        // Then
        Assert.NotEqual(PluginState.Failed, plugin.State);
        Assert.NotEqual(PluginGate.Blocked, plugin.Gate);
        Assert.All(seen, s => Assert.NotEqual(PluginState.Failed, s.State));
    }

    [Fact]
    public async Task Given_a_real_refusal_When_a_check_reads_Then_it_still_fails_at_once()
    {
        // Given
        var (machine, plugin, _) = await CurrentAsync();
        machine.ProfilesStep = _ => throw new MachineFilesException("403 forbidden");

        // When
        await plugin.CheckAsync();

        // Then
        Assert.Equal(PluginState.Failed, plugin.State);
        Assert.Equal(PluginGate.Blocked, plugin.Gate);
    }

    [Fact]
    public async Task Given_an_http_answer_with_a_status_When_a_check_reads_Then_it_is_an_answer_not_a_drop_and_fails_at_once()
    {
        // Given
        var (machine, plugin, _) = await CurrentAsync();
        machine.ProfilesStep = _ => throw new HttpRequestException("forbidden", null, System.Net.HttpStatusCode.Forbidden);
        var before = machine.ProfileReads;

        // When
        await plugin.CheckAsync();

        // Then
        Assert.Equal(1, machine.ProfileReads - before);
        Assert.Equal(PluginState.Failed, plugin.State);
    }

    [Fact]
    public async Task Given_a_check_from_the_old_connection_still_in_flight_When_the_connection_is_replaced_Then_its_late_failure_is_dropped_and_the_gate_never_flips()
    {
        // Given: the check on the old connection waits, then fails; the new connection's check answers at once
        var connected = true;
        var machine = new FlowMachine();
        machine.Install("0.2.0");
        var plugin = new MachinePlugin("studio", "Studio", () => machine, "0.2.0", Package, () => connected) { SlowRetryDelay = TimeSpan.Zero };
        await plugin.CheckAsync();
        var gate = new TaskCompletionSource();
        machine.ProfilesStep = async n =>
        {
            if (n == 2) { await gate.Task; throw new MachineFilesException("gone"); }
        };
        var seen = new List<(PluginState, PluginGate)>();
        plugin.Changed += () => seen.Add((plugin.State, plugin.Gate));

        // When
        var old = plugin.CheckAsync();
        connected = false;
        plugin.Forget();
        connected = true;
        await plugin.CheckAsync();
        gate.SetResult();
        await old;

        // Then: one answer stands, and no moment showed both an open and a blocked gate
        Assert.Equal(PluginState.Current, plugin.State);
        Assert.Equal(PluginGate.Open, plugin.Gate);
        Assert.DoesNotContain(seen, s => s.Item1 == PluginState.Failed || s.Item2 == PluginGate.Blocked);
    }

    [Fact]
    public async Task Given_the_restart_flow_runs_When_the_machine_reconnects_Then_no_check_starts_until_the_flow_ends_and_then_exactly_one_does()
    {
        // Given: a busy machine parks the flow in its wait for agents
        var rig = new Rig();
        await rig.Plugin.CheckAsync();
        rig.Machine.Work = () => Busy("Fix login");
        var release = new TaskCompletionSource();
        rig.Plugin.Delay = (_, ct) => release.Task.WaitAsync(ct);
        var flow = rig.Plugin.InstallAsync();
        await Until(() => rig.Plugin.Phase == PluginPhase.WaitingForIdle && rig.Plugin.Work is not null);
        var reads = rig.Machine.ProfileReads;

        // When: the socket comes back (a reconnect) while the flow waits, twice
        Assert.True(rig.Plugin.RestartFlowActive);
        await rig.Plugin.ConnectionChanged(true);
        await rig.Plugin.ConnectionChanged(true);

        // Then: nothing was read, and the answer wasn't forgotten
        Assert.Equal(reads, rig.Machine.ProfileReads);
        Assert.Equal(PluginGate.Open, rig.Plugin.Gate);

        // When the flow ends
        rig.Machine.Work = () => new ActiveWork([]);
        release.SetResult();
        await flow;

        // Then: one check ran after it
        Assert.False(rig.Plugin.RestartFlowActive);
        Assert.Equal(reads + 1, rig.Machine.ProfileReads);
        Assert.Equal(PluginState.Current, rig.Plugin.State);
    }

    [Fact]
    public async Task Given_the_gateway_is_being_checked_after_the_restart_When_the_machine_reconnects_Then_that_is_still_the_flow_and_no_check_starts()
    {
        // Given: the restarted gateway's api_server is still connecting, so the flow parks in its check
        var rig = new Rig();
        rig.Machine.OnRestart = () => rig.Machine.Gateway = new GatewayFacts { GatewayPid = 10 + rig.Machine.Restarts, Platforms = [new PlatformFact("api_server", "connecting")] };
        await rig.Plugin.CheckAsync();
        var release = new TaskCompletionSource();
        rig.Plugin.Delay = (_, ct) => rig.Plugin.Phase == PluginPhase.CheckingGateway ? release.Task.WaitAsync(ct) : Task.CompletedTask;
        var flow = rig.Plugin.InstallAsync();
        await Until(() => rig.Plugin.Phase == PluginPhase.CheckingGateway);
        var reads = rig.Machine.ProfileReads;

        // When
        await rig.Plugin.ConnectionChanged(true);

        // Then
        Assert.Equal(reads, rig.Machine.ProfileReads);
        rig.Machine.Gateway = Full(11);
        release.SetResult();
        await flow;
        Assert.Equal(reads + 1, rig.Machine.ProfileReads);
        Assert.Equal(PluginPhase.Done, rig.Plugin.Phase);
    }

    [Fact]
    public async Task Given_an_out_of_date_machine_When_its_connection_is_replaced_Then_the_old_answer_is_forgotten_while_the_new_read_runs()
    {
        // Given
        var machine = new FlowMachine();
        machine.Install("0.1.0");
        var plugin = new MachinePlugin("studio", "Studio", () => machine, "0.2.0", Package) { SlowRetryDelay = TimeSpan.Zero };
        await plugin.CheckAsync();
        Assert.Equal(PluginGate.Blocked, plugin.Gate);
        var gate = new TaskCompletionSource();
        machine.ProfilesStep = _ => gate.Task;

        // When
        var reading = plugin.ConnectionChanged(true);

        // Then: what the old connection said doesn't gate the new one while it is read
        Assert.Equal(PluginGate.Checking, plugin.Gate);
        gate.SetResult();
        await reading;
        Assert.Equal(PluginGate.Blocked, plugin.Gate);
    }

    [Fact]
    public async Task Given_a_check_in_flight_When_the_connection_goes_and_nothing_replaces_it_Then_the_old_checks_late_failure_is_dropped()
    {
        // Given
        var (machine, plugin, seen) = await CurrentAsync();
        var gate = new TaskCompletionSource();
        machine.ProfilesStep = async _ => { await gate.Task; throw new MachineFilesException("gone"); };
        var old = plugin.CheckAsync();

        // When: the connection is replaced by none (no new check), then the old read fails
        plugin.Forget();
        gate.SetResult();
        await old;

        // Then
        Assert.DoesNotContain(seen, s => s.State == PluginState.Failed);
        Assert.Equal(PluginState.Current, plugin.State);
        Assert.Equal(PluginGate.Open, plugin.Gate);
    }

    [Fact]
    public async Task Given_no_restart_flow_When_the_machine_reconnects_Then_the_check_runs_at_once()
    {
        // Given
        var (machine, plugin, _) = await CurrentAsync();
        var reads = machine.ProfileReads;

        // When
        await plugin.ConnectionChanged(true);

        // Then
        Assert.Equal(reads + 1, machine.ProfileReads);
    }

    [Fact]
    public async Task Given_a_reconnect_owed_during_the_flow_When_the_machine_is_gone_again_at_its_end_Then_no_check_is_made_into_the_void()
    {
        // Given: the socket comes back during the restart and is gone again when the flow ends
        var connected = true;
        var rig = new Rig(connected: () => connected);
        rig.Machine.OnRestart = () =>
        {
            rig.Machine.Gateway = Full(10 + rig.Machine.Restarts);
            _ = rig.Plugin.ConnectionChanged(true);
            connected = false;
        };
        await rig.Plugin.CheckAsync();
        var reads = rig.Machine.ProfileReads;

        // When
        await rig.Plugin.InstallAsync();

        // Then: only the install's own read after writing; the next connection's own check does the rest
        Assert.Equal(reads + 1, rig.Machine.ProfileReads);
    }

    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 400 && !done(); i++) await Task.Delay(5);
        Assert.True(done(), "timed out waiting");
    }

    // ---- 4: the Restart gateway button ----

    [Fact]
    public async Task Given_a_sessions_only_race_with_a_failed_check_in_the_middle_When_the_flow_is_walked_Then_the_button_shows_only_at_the_settled_end()
    {
        // Given: the log's sequence: the restart, a sessions-only answer, a reconnect check that fails, the retry, the same again
        var rig = new Rig(hold: false);
        rig.Machine.OnRestart = () =>
        {
            rig.Machine.Gateway = Stand(10 + rig.Machine.Restarts);
            // the reconnect-driven check fails right as the phase changes
            rig.Machine.ProfilesStep = _ => throw new MachineFilesException("Couldn't read: Gateway closed the connection");
            _ = rig.Plugin.CheckAsync();
        };
        await rig.Plugin.CheckAsync();
        rig.Seen.Clear();

        // When
        await rig.Plugin.InstallAsync();

        // Then: at every step the button is offered only once the flow settled on Needs you
        Assert.NotEmpty(rig.Seen);
        foreach (var step in rig.Seen)
        {
            var settled = step.Phase == PluginPhase.PlatformDown;
            if (!settled) Assert.False(step.Offered, $"offered during {step.Phase}/{step.State}/{step.Gate}");
        }
        Assert.Equal(PluginPhase.PlatformDown, rig.Plugin.Phase);
        Assert.True(Offered(rig.Plugin));
        Assert.True(PluginWording.RestartOffered(rig.Plugin));
        var phases = rig.Seen.Select(s => s.Phase).Distinct().ToList();
        Assert.Contains(PluginPhase.Installing, phases);
        Assert.Contains(PluginPhase.Restarting, phases);
        Assert.Contains(PluginPhase.WaitingForIdle, phases);
    }

    [Fact]
    public async Task Given_a_clean_update_When_the_flow_is_walked_Then_the_button_is_never_offered()
    {
        // Given
        var rig = new Rig();
        await rig.Plugin.CheckAsync();

        // When
        await rig.Plugin.InstallAsync();

        // Then
        Assert.All(rig.Seen, s => Assert.False(s.Offered, $"offered during {s.Phase}"));
        Assert.DoesNotContain(rig.Seen, s => s.Gate == PluginGate.Blocked && s.Phase is PluginPhase.WaitingForIdle or PluginPhase.Restarting or PluginPhase.CheckingGateway);
    }

    [Fact]
    public async Task Given_a_cancelled_wait_When_the_restart_is_still_owed_Then_the_button_is_offered_and_a_failed_check_withdraws_it_for_Check_again()
    {
        // Given: owed restart: the wait was cancelled
        var rig = new Rig();
        await rig.Plugin.CheckAsync();
        rig.Machine.Work = () => Busy("Fix login");
        var release = new TaskCompletionSource();
        rig.Plugin.Delay = (_, ct) => release.Task.WaitAsync(ct);
        var flow = rig.Plugin.InstallAsync();
        await Until(() => rig.Plugin.Phase == PluginPhase.WaitingForIdle && rig.Plugin.Work is not null);
        Assert.False(Offered(rig.Plugin));
        rig.Plugin.CancelWait();
        release.SetResult();
        await flow;

        // Then
        Assert.Equal(PluginPhase.Done, rig.Plugin.Phase);
        Assert.True(Offered(rig.Plugin));
        Assert.True(PluginWording.RestartOffered(rig.Plugin));

        // When a real failed check lands
        rig.Machine.ProfilesStep = _ => throw new MachineFilesException("403 forbidden");
        await rig.Plugin.CheckAsync();

        // Then: the answer is Check again, not a restart
        Assert.False(PluginWording.RestartOffered(rig.Plugin));
        Assert.False(Offered(rig.Plugin));
        Assert.Contains(ItemAction.CheckAgain, Actions(rig.Plugin));
    }

    [Fact]
    public async Task Given_the_flow_is_in_each_running_phase_When_a_check_fails_Then_no_phase_offers_the_button()
    {
        // Given
        var rig = new Rig();
        await rig.Plugin.CheckAsync();
        rig.Machine.Work = () => Busy("Fix login");
        var release = new TaskCompletionSource();
        rig.Plugin.Delay = (_, ct) => release.Task.WaitAsync(ct);
        var flow = rig.Plugin.InstallAsync();
        await Until(() => rig.Plugin.Phase == PluginPhase.WaitingForIdle && rig.Plugin.Work is not null);

        // When: a failed check lands in the waiting phase
        rig.Machine.ProfilesStep = _ => throw new MachineFilesException("read failed");
        await rig.Plugin.CheckAsync();

        // Then
        Assert.Equal(PluginPhase.WaitingForIdle, rig.Plugin.Phase);
        Assert.False(Offered(rig.Plugin));
        Assert.DoesNotContain(ItemAction.RestartGateway, Actions(rig.Plugin));

        rig.Machine.ProfilesStep = null;
        rig.Machine.Work = () => new ActiveWork([]);
        release.SetResult();
        await flow;
    }
}
