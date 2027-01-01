using Mercury.Core.Gateway.Health;
using Mercury.Core.Groups.Store;
using Mercury.Core.Plugin;
using Mercury.Core.Updates;
using static Mercury.Tests.PluginUpdateFlowTests;

namespace Mercury.Tests;

/// <summary>Update all that survives what went wrong on a real night: a machine still being checked when the person pressed it,
/// Mercury dying mid-run, This device's own gateway restart cutting the others short, and a platform (the API server) that didn't
/// bind again after a restart.</summary>
public class UpdateAllRobustTests
{
    private static readonly IReadOnlyList<PluginFile> Package =
        [new("plugin.yaml", "name: mercury\nversion: \"0.2.0\"\n"), new("__init__.py", "VERSION = \"0.2.0\"\n")];

    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private const string Bind = "Could not bind 192.0.2.10:8642: address already in use";

    private static PlatformFact Up(string name = "api_server") => new(name, "connected");

    private static PlatformFact Parked(string name = "api_server", string? error = Bind) => new(name, "fatal", "bind_error", error, NeedsAttention: true);

    // ---- the platform snapshot diff ----

    [Fact]
    public void Given_a_platform_was_up_before_and_is_parked_after_When_diffed_Then_the_restart_is_blamed_with_its_error()
    {
        // Given
        var before = new GatewayFacts { Platforms = [Up(), Up("telegram")] };
        var after = new GatewayFacts { Platforms = [Parked(), Up("telegram")] };
        // When
        var broken = RestartVerify.Broken(RestartVerify.UpBefore(before), after);
        // Then
        var one = Assert.Single(broken);
        Assert.Equal(("api_server", Bind), (one.Name, one.Error));
    }

    [Fact]
    public void Given_a_platform_was_already_parked_before_When_diffed_Then_the_restart_is_not_blamed()
    {
        // Given
        var before = new GatewayFacts { Platforms = [Parked()] };
        var after = new GatewayFacts { Platforms = [Parked()] };
        // When / Then
        Assert.Empty(RestartVerify.Broken(RestartVerify.UpBefore(before), after));
    }

    [Fact]
    public void Given_a_platform_that_is_still_connecting_or_missing_after_When_diffed_Then_it_is_pending_not_broken()
    {
        // Given
        var expected = RestartVerify.UpBefore(new GatewayFacts { Platforms = [Up(), Up("telegram")] });
        var after = new GatewayFacts { Platforms = [new PlatformFact("api_server", "connecting")] };
        // When / Then
        Assert.Empty(RestartVerify.Broken(expected, after));
        Assert.True(RestartVerify.Pending(expected, after));
        Assert.False(RestartVerify.Pending(expected, new GatewayFacts { Platforms = [Up(), Up("telegram")] }));
        Assert.False(RestartVerify.Pending(expected, new GatewayFacts { Platforms = [Parked(), Up("telegram")] }));
    }

    [Fact]
    public void Given_two_broken_platforms_When_summarised_Then_both_are_named_with_the_first_error_shortened()
    {
        // Given
        IReadOnlyList<PlatformBreak> broken = [new("api_server", Bind), new("telegram", null)];
        // When / Then
        Assert.Equal("api_server and telegram didn't start after the restart (address already in use)", RestartVerify.Summary(broken));
        Assert.Equal("api_server didn't start after the restart", RestartVerify.Summary([new("api_server", null)]));
    }

    [Fact]
    public void Given_two_broken_platforms_with_different_errors_and_a_long_one_When_summarised_Then_the_first_error_stands_and_is_cut_to_eighty_characters()
    {
        // Given
        var long_ = new string('x', 120);
        // When / Then
        Assert.Equal("a and b didn't start after the restart (first)", RestartVerify.Summary([new("a", "first"), new("b", "second")]));
        Assert.Equal("a didn't start after the restart (" + new string('x', 80) + "…)", RestartVerify.Summary([new("a", long_)]));
        Assert.Equal("a didn't start after the restart (" + new string('y', 80) + ")", RestartVerify.Summary([new("a", new string('y', 80))]));
    }

    // ---- verifying after a restart (IdleRestart) ----

    private sealed class Rig
    {
        /// <summary>The facts each gateway generation reports, in order; the last one sticks. Generation = restarts so far.</summary>
        public List<Queue<GatewayFacts>> Gens { get; } = [];
        public int Restarts { get; private set; }
        public List<TimeSpan> Delays { get; } = [];
        public int Busy { get; set; }
        public List<string> Log { get; } = [];

        public Rig Gen(params GatewayFacts[] facts)
        {
            Gens.Add(new Queue<GatewayFacts>(facts));
            return this;
        }

        public IdleRestart Make(Action<string>? log = null)
        {
            Task<GatewayFacts> Read(CancellationToken _)
            {
                var q = Gens[Math.Min(Restarts, Gens.Count - 1)];
                return Task.FromResult(q.Count > 1 ? q.Dequeue() : q.Peek());
            }
            return new IdleRestart(Read, _ => Task.FromResult<ActiveWork?>(new ActiveWork([.. Enumerable.Range(0, Busy).Select(i => new ActiveWorkUnit("chat", "c" + i, "default", false))])),
                () => 0, _ => { Restarts++; return Task.CompletedTask; }, (d, _) => { Delays.Add(d); if (Busy > 0 && d == TimeSpan.FromSeconds(5)) Busy--; return Task.CompletedTask; })
            {
                Poll = TimeSpan.FromSeconds(5), MaxBackPolls = 3, Log = log ?? Log.Add,
            };
        }
    }

    private static GatewayFacts Gw(int generation, params PlatformFact[] platforms) => new() { GatewayPid = 100 + generation, Platforms = platforms };

    [Fact]
    public async Task Given_the_api_server_is_parked_after_a_restart_When_verified_Then_it_is_restarted_once_more_after_ten_seconds_and_comes_up()
    {
        // Given
        var rig = new Rig().Gen(Gw(0, Up(), Up("telegram"))).Gen(Gw(1, Parked(), Up("telegram"))).Gen(Gw(2, Up(), Up("telegram")));
        var restart = rig.Make();
        var verifying = 0;
        restart.Verifying = () => verifying++;
        // When
        var outcome = await restart.RunAsync();
        // Then
        Assert.Equal(IdleRestartOutcome.Restarted, outcome);
        Assert.Equal(2, rig.Restarts);
        Assert.Contains(TimeSpan.FromSeconds(10), rig.Delays);
        Assert.Empty(restart.Broken);
        Assert.True(verifying >= 2);
        Assert.Contains(rig.Log, l => l.Contains("api_server") && l.Contains("retry"));
    }

    [Fact]
    public async Task Given_the_api_server_stays_parked_after_the_retry_When_verified_Then_it_ends_as_platform_down_after_exactly_two_restarts()
    {
        // Given
        var rig = new Rig().Gen(Gw(0, Up())).Gen(Gw(1, Parked())).Gen(Gw(2, Parked()));
        var restart = rig.Make();
        // When
        var outcome = await restart.RunAsync();
        // Then
        Assert.Equal(IdleRestartOutcome.PlatformDown, outcome);
        Assert.Equal(2, rig.Restarts);
        Assert.Equal(["api_server"], restart.Broken.Select(b => b.Name));
        Assert.Equal(Bind, restart.Broken[0].Error);
    }

    [Fact]
    public async Task Given_a_platform_parked_before_the_restart_When_the_gateway_restarts_Then_it_is_neither_blamed_nor_retried()
    {
        // Given
        var rig = new Rig().Gen(Gw(0, Parked(), Up("telegram"))).Gen(Gw(1, Parked(), Up("telegram")));
        // When
        var outcome = await rig.Make().RunAsync();
        // Then
        Assert.Equal(IdleRestartOutcome.Restarted, outcome);
        Assert.Equal(1, rig.Restarts);
    }

    [Fact]
    public async Task Given_a_platform_still_connecting_after_the_restart_When_it_then_connects_Then_there_is_no_retry()
    {
        // Given
        var rig = new Rig().Gen(Gw(0, Up())).Gen(Gw(1, new PlatformFact("api_server", "connecting")), Gw(1, new PlatformFact("api_server", "connecting")), Gw(1, Up()));
        // When
        var outcome = await rig.Make().RunAsync();
        // Then
        Assert.Equal(IdleRestartOutcome.Restarted, outcome);
        Assert.Equal(1, rig.Restarts);
    }

    [Fact]
    public async Task Given_a_platform_connecting_after_the_restart_When_it_then_fails_Then_the_failure_is_seen_and_retried()
    {
        // Given
        var connecting = new PlatformFact("api_server", "connecting");
        var rig = new Rig().Gen(Gw(0, Up())).Gen(Gw(1, connecting), Gw(1, connecting), Gw(1, Parked())).Gen(Gw(2, Up()));
        // When
        var outcome = await rig.Make().RunAsync();
        // Then
        Assert.Equal(IdleRestartOutcome.Restarted, outcome);
        Assert.Equal(2, rig.Restarts);
    }

    [Fact]
    public async Task Given_agents_start_working_before_the_retry_When_verified_Then_the_retry_waits_until_the_machine_is_idle()
    {
        // Given
        var rig = new Rig().Gen(Gw(0, Up())).Gen(Gw(1, Parked())).Gen(Gw(2, Up()));
        var restart = rig.Make();
        var waits = 0;
        restart.Waiting = _ => waits++;
        // The work shows up only once the first restart is done, so the retry is the one that has to wait.
        restart.Retrying = _ => rig.Busy = 2;
        // When
        var outcome = await restart.RunAsync();
        // Then
        Assert.Equal(IdleRestartOutcome.Restarted, outcome);
        Assert.Equal(2, rig.Restarts);
        Assert.True(waits >= 1);
    }

    [Fact]
    public async Task Given_the_retry_cannot_run_because_the_gateway_lost_its_service_When_verified_Then_the_platform_is_reported_down_without_a_second_restart()
    {
        // Given
        var rig = new Rig().Gen(Gw(0, Up())).Gen(Gw(1, Parked()) with { Supervision = GatewaySupervision.None });
        // When
        var restart = rig.Make();
        var outcome = await restart.RunAsync();
        // Then
        Assert.Equal(IdleRestartOutcome.PlatformDown, outcome);
        Assert.Equal(1, rig.Restarts);
    }

    [Fact]
    public async Task Given_a_previous_platform_failure_When_the_person_restarts_again_Then_the_platform_must_come_up_this_time()
    {
        // Given
        var rig = new Rig().Gen(Gw(0, Parked())).Gen(Gw(1, Parked())).Gen(Gw(2, Parked()));
        // When
        var outcome = await rig.Make().RunAsync(expectedUp: new HashSet<string> { "api_server" });
        // Then
        Assert.Equal(IdleRestartOutcome.PlatformDown, outcome);
        Assert.Equal(2, rig.Restarts);
    }

    // ---- the machine's own flow and lines ----

    private static (FlowMachine Machine, MachinePlugin Plugin) Machine(string label, string id, bool local = false, Func<bool>? connected = null, bool outdated = true, IReadOnlyList<string>? currentProfiles = null)
    {
        var machine = new FlowMachine();
        machine.Install(outdated ? "0.1.0" : "0.2.0");
        if (currentProfiles is not null)
            foreach (var p in machine.Profiles.Where(p => currentProfiles.Contains(p.Name)))
                machine.Memory.Put(PluginPaths.File(p.Home, "plugin.yaml"), "name: mercury\nversion: \"0.2.0\"\n");
        machine.OnRestart = () => machine.Gateway = Gw(8);
        var plugin = new MachinePlugin(id, label, () => machine, "0.2.0", Package, connected ?? (() => true))
        {
            IsLocal = local, RestartPoll = TimeSpan.FromSeconds(5), RestartMaxBackPolls = 3, Delay = (_, _) => Task.CompletedTask, DoneClearAfter = null,
        };
        return (machine, plugin);
    }

    [Fact]
    public async Task Given_the_api_server_never_binds_after_the_update_restart_When_the_machine_is_updated_Then_it_reads_checking_the_gateway_then_needs_you_and_is_not_done()
    {
        // Given
        var (machine, plugin) = Machine("Studio", "studio");
        machine.Gateway = Gw(0, Up());
        machine.OnRestart = () => machine.Gateway = Gw(machine.Restarts, Parked());
        await plugin.CheckAsync();
        var seen = new List<(MachineStep, string)>();
        plugin.Changed += () => { var l = PluginUpdateAll.Line(plugin); if (seen.Count == 0 || seen[^1] != (l.Step, l.Text)) seen.Add((l.Step, l.Text)); };
        // When
        await plugin.InstallAsync();
        // Then
        Assert.Contains((MachineStep.CheckingGateway, "Checking the gateway…"), seen);
        Assert.DoesNotContain(seen, s => s.Item1 == MachineStep.Done);
        Assert.Equal(PluginPhase.PlatformDown, plugin.Phase);
        Assert.Equal(2, machine.Restarts);
        var line = PluginUpdateAll.Line(plugin);
        Assert.Equal(MachineStep.NeedsYou, line.Step);
        Assert.Equal("Needs you: api_server didn't start after the restart (address already in use)", line.Text);
    }

    [Fact]
    public async Task Given_a_platform_down_after_an_update_When_the_person_presses_restart_gateway_and_it_binds_Then_the_machine_is_done()
    {
        // Given
        var (machine, plugin) = Machine("Studio", "studio");
        machine.Gateway = Gw(0, Up());
        machine.OnRestart = () => machine.Gateway = Gw(machine.Restarts, machine.Restarts >= 3 ? Up() : Parked());
        await plugin.CheckAsync();
        await plugin.InstallAsync();
        // When
        await plugin.RestartWhenIdleAsync();
        // Then
        Assert.Equal(PluginPhase.Done, plugin.Phase);
        Assert.Equal(3, machine.Restarts);
    }

    [Fact]
    public async Task Given_a_platform_parked_after_the_update_restart_When_the_machine_retries_Then_it_waits_ten_seconds_by_default_and_the_setting_changes_it()
    {
        // Given
        var waits = new List<TimeSpan>();
        var (machine, plugin) = Machine("Studio", "studio");
        plugin.Delay = (d, _) => { waits.Add(d); return Task.CompletedTask; };
        machine.Gateway = Gw(0, Up());
        machine.OnRestart = () => machine.Gateway = Gw(machine.Restarts, Parked());
        await plugin.CheckAsync();
        // When
        await plugin.InstallAsync();
        plugin.RestartRetryDelay = TimeSpan.FromSeconds(3);
        await plugin.RestartWhenIdleAsync();
        // Then
        Assert.Contains(TimeSpan.FromSeconds(10), waits);
        Assert.Contains(TimeSpan.FromSeconds(3), waits);
    }

    [Fact]
    public async Task Given_an_update_all_cut_short_by_mercury_leaving_When_it_ends_Then_the_run_stays_saved_for_the_next_start()
    {
        // Given
        var path = TempFile();
        var (_, a) = await SettledOutdatedAsync("Studio", "studio");
        var (bm, b) = Machine("Laptop", "laptop");
        await b.CheckAsync();
        using var leaving = new CancellationTokenSource();
        bm.BeforeEnable = () => { leaving.Cancel(); leaving.Token.ThrowIfCancellationRequested(); return Task.CompletedTask; };
        var all = UpdateAllOf([a, b], new UpdateRunStore(path));
        all.Request();
        // When
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => all.ConfirmAsync(leaving.Token));
        // Then
        Assert.NotNull(new UpdateRunStore(path).Load());
    }

    [Fact]
    public async Task Given_the_restart_is_checking_the_gateway_When_the_person_dismisses_or_asks_for_another_install_Then_nothing_changes()
    {
        // Given
        var (machine, plugin) = Machine("Studio", "studio");
        machine.Gateway = Gw(0, Up());
        await plugin.CheckAsync();
        var phaseAfterDismiss = (PluginPhase?)null;
        plugin.Changed += () =>
        {
            if (plugin.Phase != PluginPhase.CheckingGateway || phaseAfterDismiss is not null) return;
            plugin.Dismiss();
            phaseAfterDismiss = plugin.Phase;
        };
        // When
        await plugin.InstallAsync();
        // Then
        Assert.Equal(PluginPhase.CheckingGateway, phaseAfterDismiss);
        Assert.Equal(PluginPhase.Done, plugin.Phase);
    }

    // ---- Update all: machines still being checked ----

    private static async Task<(FlowMachine Machine, MachinePlugin Plugin, TaskCompletionSource Release, Task Check)> CheckingAsync(string label, string id, string version = "0.1.0", Func<bool>? connected = null)
    {
        var (machine, plugin) = Machine(label, id, outdated: false, connected: connected);
        machine.Install(version);
        var release = new TaskCompletionSource();
        machine.ProfilesHold = release.Task;
        var check = plugin.CheckAsync();
        await Task.Yield();
        return (machine, plugin, release, check);
    }

    private static PluginUpdateAll UpdateAllOf(IEnumerable<MachinePlugin> plugins, UpdateRunStore? store = null, DateTimeOffset? now = null)
    {
        var list = plugins.ToList();
        return new PluginUpdateAll(() => list, store) { Clock = () => now ?? T0, Poll = TimeSpan.FromMilliseconds(5), ConnectWait = TimeSpan.FromMilliseconds(300) };
    }

    private static async Task<(FlowMachine Machine, MachinePlugin Plugin)> SettledOutdatedAsync(string label, string id, bool local = false)
    {
        var made = Machine(label, id, local);
        await made.Plugin.CheckAsync();
        return made;
    }

    [Fact]
    public async Task Given_two_outdated_machines_and_a_third_still_checking_When_update_all_is_requested_Then_it_counts_and_lists_all_three_with_the_third_marked()
    {
        // Given
        var (_, a) = await SettledOutdatedAsync("Studio", "studio");
        var (_, b) = await SettledOutdatedAsync("Laptop", "laptop");
        var (_, c, release, check) = await CheckingAsync("Tower", "tower");
        var all = UpdateAllOf([a, b, c]);
        // When
        all.Request();
        // Then
        Assert.Equal(UpdateAllPhase.Confirm, all.Phase);
        Assert.Equal(3, all.Offered.Count);
        Assert.Equal(["Studio: v0.1.0 → v0.2.0", "Laptop: v0.1.0 → v0.2.0", "Tower (still checking)"], all.Machines.Select(PluginWording.UpdateAllLine));
        Assert.Equal("Update all (3 machines)", PluginWording.UpdateAllButton(all.Offered.Count));
        release.SetResult();
        await check;
    }

    [Fact]
    public async Task Given_only_machines_still_checking_When_update_all_is_requested_Then_it_is_not_offered_until_one_is_outdated()
    {
        // Given
        var (_, c1, r1, k1) = await CheckingAsync("Tower", "tower");
        var (_, c2, r2, k2) = await CheckingAsync("Den", "den");
        var all = UpdateAllOf([c1, c2]);
        // When / Then
        Assert.Empty(all.Offered);
        var (_, a) = await SettledOutdatedAsync("Studio", "studio");
        Assert.Equal(3, UpdateAllOf([a, c1, c2]).Offered.Count);
        Assert.Equal(2, UpdateAllOf([a, c1]).Offered.Count);
        r1.SetResult(); r2.SetResult();
        await Task.WhenAll(k1, k2);
    }

    [Fact]
    public async Task Given_a_machine_not_connected_and_not_read_When_update_all_is_requested_Then_it_is_not_counted()
    {
        // Given
        var (_, a) = await SettledOutdatedAsync("Studio", "studio");
        var (_, b) = await SettledOutdatedAsync("Laptop", "laptop");
        var (_, away) = Machine("Den", "den", outdated: false, connected: () => false);
        // When / Then
        Assert.Equal(2, UpdateAllOf([a, b, away]).Offered.Count);
    }

    [Fact]
    public async Task Given_the_checking_machine_turns_out_outdated_When_update_all_runs_Then_it_joins_and_is_updated_like_the_others()
    {
        // Given
        var (_, a) = await SettledOutdatedAsync("Studio", "studio");
        var (_, b) = await SettledOutdatedAsync("Laptop", "laptop");
        var (machine, c, release, check) = await CheckingAsync("Tower", "tower");
        var all = UpdateAllOf([a, b, c]);
        all.Request();
        // When
        var run = all.ConfirmAsync();
        await Task.Delay(50);
        var midway = all.Lines.Single(l => l.Id == "tower");
        release.SetResult();
        await check;
        await run;
        // Then
        Assert.Equal((MachineStep.Checking, "Checking…"), (midway.Step, midway.Text));
        Assert.Equal(["default", "scribe"], machine.Enabled.Order());
        Assert.All(all.Lines, l => Assert.Equal(MachineStep.Done, l.Step));
        Assert.Equal("Updated 3 machines.", all.Summary);
    }

    [Fact]
    public async Task Given_the_checking_machine_turns_out_current_When_update_all_runs_Then_its_line_says_already_current_and_nothing_is_written()
    {
        // Given
        var (_, a) = await SettledOutdatedAsync("Studio", "studio");
        var (_, b) = await SettledOutdatedAsync("Laptop", "laptop");
        var (machine, c, release, check) = await CheckingAsync("Tower", "tower", version: "0.2.0");
        var all = UpdateAllOf([a, b, c]);
        all.Request();
        var run = all.ConfirmAsync();
        // When
        release.SetResult();
        await check;
        await run;
        // Then
        var line = all.Lines.Single(l => l.Id == "tower");
        Assert.Equal((MachineStep.Done, "Already current"), (line.Step, line.Text));
        Assert.Empty(machine.Enabled);
        Assert.Equal(0, machine.Restarts);
    }

    [Fact]
    public async Task Given_the_checking_machine_cannot_be_read_When_update_all_runs_Then_its_line_says_needs_you_offline()
    {
        // Given
        var (_, a) = await SettledOutdatedAsync("Studio", "studio");
        var (_, b) = await SettledOutdatedAsync("Laptop", "laptop");
        var (machine, c, release, check) = await CheckingAsync("Tower", "tower");
        machine.ProfilesFail = "no route";
        var all = UpdateAllOf([a, b, c]);
        all.Request();
        var run = all.ConfirmAsync();
        // When
        release.SetResult();
        await check;
        await run;
        // Then
        var line = all.Lines.Single(l => l.Id == "tower");
        Assert.Equal((MachineStep.NeedsYou, "Needs you: offline"), (line.Step, line.Text));
        Assert.Equal("Updated 2 of 3 machines. Tower needs you.", all.Summary);
    }

    [Fact]
    public async Task Given_the_checking_machine_drops_its_connection_and_never_answers_When_update_all_runs_Then_it_needs_you_offline_and_the_run_still_ends()
    {
        // Given
        var (_, a) = await SettledOutdatedAsync("Studio", "studio");
        var (_, b) = await SettledOutdatedAsync("Laptop", "laptop");
        var up = true;
        var (_, c, release, check) = await CheckingAsync("Tower", "tower", connected: () => up);
        var all = UpdateAllOf([a, b, c]);
        all.Request();
        up = false;
        // When
        await all.ConfirmAsync();
        // Then
        Assert.Equal(UpdateAllPhase.Finished, all.Phase);
        Assert.Equal("Needs you: offline", all.Lines.Single(l => l.Id == "tower").Text);
        release.SetResult();
        await check;
    }

    // ---- This device last ----

    [Fact]
    public async Task Given_this_device_and_two_others_When_update_all_runs_Then_this_devices_gateway_restart_waits_until_both_others_finished_installing()
    {
        // Given
        var (_local, local) = await SettledOutdatedAsync("This device", "local", local: true);
        var (sMachine, studio) = Machine("Studio", "studio");
        var (lMachine, laptop) = Machine("Laptop", "laptop");
        await Task.WhenAll(studio.CheckAsync(), laptop.CheckAsync());
        var localMachine = _local;
        var release = new TaskCompletionSource();
        sMachine.BeforeEnable = () => release.Task;
        lMachine.BeforeEnable = () => release.Task;
        var othersDoneAtLocalRestart = (-1, -1);
        localMachine.OnRestart = () =>
        {
            othersDoneAtLocalRestart = (sMachine.Enabled.Count, lMachine.Enabled.Count);
            localMachine.Gateway = Gw(8);
        };
        var all = UpdateAllOf([local, studio, laptop]);
        all.Request();
        // When
        var run = all.ConfirmAsync();
        await Task.Delay(150);
        var held = (local.Phase, local.Holding, localMachine.Restarts, all.Lines.Single(l => l.Id == "local"));
        release.SetResult();
        await run;
        // Then
        Assert.Equal((PluginPhase.WaitingForIdle, true, 0), (held.Item1, held.Item2, held.Item3));
        Assert.Equal(MachineStep.WaitingForOthers, held.Item4.Step);
        Assert.Equal("Waiting for the other machines to finish installing…", held.Item4.Text);
        Assert.Equal((2, 2), othersDoneAtLocalRestart);
        Assert.Equal(1, localMachine.Restarts);
        Assert.False(local.Holding);
        Assert.Equal("Updated 3 machines.", all.Summary);
    }

    [Fact]
    public async Task Given_another_machines_install_fails_When_update_all_runs_Then_this_device_is_not_held_forever()
    {
        // Given
        var (_local, local) = await SettledOutdatedAsync("This device", "local", local: true);
        var (sMachine, studio) = Machine("Studio", "studio");
        await studio.CheckAsync();
        sMachine.Memory.Fail = (op, _) => op == "write" ? "disk full" : null;
        var all = UpdateAllOf([local, studio]);
        all.Request();
        // When
        await all.ConfirmAsync();
        // Then
        Assert.Equal(1, _local.Restarts);
        Assert.Equal(MachineStep.NeedsYou, all.Lines.Single(l => l.Id == "studio").Step);
    }

    [Fact]
    public async Task Given_this_device_already_current_When_update_all_runs_Then_nothing_is_held_and_the_others_restart_normally()
    {
        // Given
        var (lm, local) = Machine("This device", "local", local: true, outdated: false);
        await local.CheckAsync();
        var (_a, a) = await SettledOutdatedAsync("Studio", "studio");
        var (_, b) = await SettledOutdatedAsync("Laptop", "laptop");
        var all = UpdateAllOf([local, a, b]);
        all.Request();
        // When
        await all.ConfirmAsync();
        // Then
        Assert.Equal(0, lm.Restarts);
        Assert.Equal(1, _a.Restarts);
    }

    // ---- surviving a Mercury restart ----

    private static string TempFile() => Path.Combine(Path.GetTempPath(), "mercury-run-" + Guid.NewGuid().ToString("N") + ".json");

    [Fact]
    public void Given_a_saved_run_When_loaded_by_a_new_store_Then_machines_targets_and_start_time_come_back()
    {
        // Given
        var path = TempFile();
        new UpdateRunStore(path).Save(new UpdateRun(T0, [new("studio", "0.2.0"), new("laptop", "0.2.0")]));
        // When
        var run = new UpdateRunStore(path).Load();
        // Then
        Assert.NotNull(run);
        Assert.Equal(T0, run.StartedAt);
        Assert.Equal([("studio", "0.2.0"), ("laptop", "0.2.0")], run.Machines.Select(m => (m.Id, m.Target)));
        new UpdateRunStore(path).Clear();
        Assert.Null(new UpdateRunStore(path).Load());
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Given_a_damaged_or_missing_file_When_loaded_Then_there_is_no_run_and_nothing_throws()
    {
        // Given
        var path = TempFile();
        File.WriteAllText(path, "{not json");
        // When / Then
        Assert.Null(new UpdateRunStore(path).Load());
        Assert.Null(new UpdateRunStore(TempFile()).Load());
        Assert.Null(new UpdateRunStore(null).Load());
    }

    [Fact]
    public async Task Given_update_all_is_confirmed_When_it_runs_Then_the_run_is_saved_while_it_runs_and_cleared_when_it_finishes()
    {
        // Given
        var path = TempFile();
        var (_, a) = await SettledOutdatedAsync("Studio", "studio");
        var (bm, b) = Machine("Laptop", "laptop");
        await b.CheckAsync();
        var hold = new TaskCompletionSource();
        bm.BeforeEnable = () => hold.Task;
        var all = UpdateAllOf([a, b], new UpdateRunStore(path), T0);
        all.Request();
        // When
        var run = all.ConfirmAsync();
        await Task.Delay(50);
        var saved = new UpdateRunStore(path).Load();
        hold.SetResult();
        await run;
        // Then
        Assert.Equal(T0, saved!.StartedAt);
        Assert.Equal([("studio", "0.2.0"), ("laptop", "0.2.0")], saved.Machines.Select(m => (m.Id, m.Target)));
        Assert.Null(new UpdateRunStore(path).Load());
    }

    [Fact]
    public async Task Given_checking_machines_joined_When_the_run_is_saved_Then_they_are_in_it_too()
    {
        // Given
        var path = TempFile();
        var (_, a) = await SettledOutdatedAsync("Studio", "studio");
        var (_, b) = await SettledOutdatedAsync("Laptop", "laptop");
        var (_, c, release, check) = await CheckingAsync("Tower", "tower");
        var all = UpdateAllOf([a, b, c], new UpdateRunStore(path));
        all.Request();
        // When
        var run = all.ConfirmAsync();
        await Task.Delay(50);
        var saved = new UpdateRunStore(path).Load();
        release.SetResult();
        await check;
        await run;
        // Then
        Assert.Equal(["studio", "laptop", "tower"], saved!.Machines.Select(m => m.Id));
    }

    [Fact]
    public async Task Given_a_run_left_by_a_dead_mercury_When_a_new_one_starts_Then_it_resumes_rechecks_updates_the_half_done_machine_and_clears_the_file()
    {
        // Given: the new Mercury finds one machine finished and one with only one of its two agents updated.
        var path = TempFile();
        new UpdateRunStore(path).Save(new UpdateRun(T0, [new("studio", "0.2.0"), new("laptop", "0.2.0")]));
        var (sm, studio) = Machine("Studio", "studio", outdated: false);
        var (lm, laptop) = Machine("Laptop", "laptop", currentProfiles: ["default"]);
        var all = UpdateAllOf([studio, laptop], new UpdateRunStore(path), T0.AddMinutes(10));
        var before = lm.Memory.Writes.Count;
        // When
        await all.ResumeAsync();
        // Then
        Assert.True(all.Resumed);
        Assert.Equal(UpdateAllPhase.Finished, all.Phase);
        Assert.All(all.Lines, l => Assert.Equal(MachineStep.Done, l.Step));
        Assert.Equal(["scribe"], lm.Enabled);
        Assert.Empty(sm.Enabled);
        Assert.All(lm.Memory.Writes.Skip(before), w => Assert.Contains("scribe", w.ToString()));
        Assert.Null(new UpdateRunStore(path).Load());
    }

    [Fact]
    public async Task Given_a_machine_the_memory_calls_ready_but_is_outdated_When_the_run_resumes_Then_it_is_read_again_and_updated()
    {
        // Given
        var path = TempFile();
        new UpdateRunStore(path).Save(new UpdateRun(T0, [new("studio", "0.2.0")]));
        var (sm, studio) = Machine("Studio", "studio");
        studio.Remember(true);
        var all = UpdateAllOf([studio], new UpdateRunStore(path), T0.AddMinutes(1));
        // When
        await all.ResumeAsync();
        // Then
        Assert.Equal(["default", "scribe"], sm.Enabled.Order());
    }

    [Fact]
    public async Task Given_a_run_older_than_two_hours_When_mercury_starts_Then_it_is_dropped_not_resumed()
    {
        // Given
        var path = TempFile();
        new UpdateRunStore(path).Save(new UpdateRun(T0, [new("studio", "0.2.0")]));
        var (sm, studio) = Machine("Studio", "studio");
        var all = UpdateAllOf([studio], new UpdateRunStore(path), T0.AddHours(2).AddSeconds(1));
        // When
        await all.ResumeAsync();
        // Then
        Assert.Equal(UpdateAllPhase.None, all.Phase);
        Assert.False(all.Resumed);
        Assert.Empty(sm.Enabled);
        Assert.Null(new UpdateRunStore(path).Load());
    }

    [Fact]
    public async Task Given_a_run_just_under_two_hours_old_When_mercury_starts_Then_it_still_resumes()
    {
        // Given
        var path = TempFile();
        new UpdateRunStore(path).Save(new UpdateRun(T0, [new("studio", "0.2.0")]));
        var (sm, studio) = Machine("Studio", "studio");
        var all = UpdateAllOf([studio], new UpdateRunStore(path), T0.AddHours(2));
        // When
        await all.ResumeAsync();
        // Then
        Assert.True(all.Resumed);
        Assert.NotEmpty(sm.Enabled);
    }

    [Fact]
    public async Task Given_a_saved_machine_that_is_gone_When_the_run_resumes_Then_only_known_machines_run_and_an_empty_run_is_dropped()
    {
        // Given
        var path = TempFile();
        new UpdateRunStore(path).Save(new UpdateRun(T0, [new("gone", "0.2.0")]));
        var (_, studio) = Machine("Studio", "studio");
        var all = UpdateAllOf([studio], new UpdateRunStore(path), T0);
        // When
        await all.ResumeAsync();
        // Then
        Assert.Equal(UpdateAllPhase.None, all.Phase);
        Assert.Null(new UpdateRunStore(path).Load());
    }

    [Fact]
    public async Task Given_a_resumed_run_whose_machine_never_connects_When_it_resumes_Then_the_line_needs_you_offline()
    {
        // Given
        var path = TempFile();
        new UpdateRunStore(path).Save(new UpdateRun(T0, [new("studio", "0.2.0"), new("den", "0.2.0")]));
        var (_, studio) = Machine("Studio", "studio");
        var (_, den) = Machine("Den", "den", connected: () => false);
        var all = UpdateAllOf([studio, den], new UpdateRunStore(path), T0);
        // When
        await all.ResumeAsync();
        // Then
        Assert.Equal("Needs you: offline", all.Lines.Single(l => l.Id == "den").Text);
        Assert.Equal(UpdateAllPhase.Finished, all.Phase);
    }

    [Fact]
    public async Task Given_a_resumed_run_finished_When_the_person_dismisses_it_Then_nothing_is_left_on_disk_and_it_is_not_resumed_again()
    {
        // Given
        var path = TempFile();
        new UpdateRunStore(path).Save(new UpdateRun(T0, [new("studio", "0.2.0")]));
        var (_, studio) = Machine("Studio", "studio");
        var all = UpdateAllOf([studio], new UpdateRunStore(path), T0);
        await all.ResumeAsync();
        // When
        all.Dismiss();
        // Then
        Assert.Equal(UpdateAllPhase.None, all.Phase);
        Assert.False(all.Resumed);
        Assert.Null(new UpdateRunStore(path).Load());
    }

    [Fact]
    public async Task Given_a_resume_and_a_normal_update_all_running_When_resume_is_called_again_Then_the_running_list_is_kept()
    {
        // Given
        var path = TempFile();
        var (_, a) = await SettledOutdatedAsync("Studio", "studio");
        var (bm, b) = Machine("Laptop", "laptop");
        await b.CheckAsync();
        var hold = new TaskCompletionSource();
        bm.BeforeEnable = () => hold.Task;
        var all = UpdateAllOf([a, b], new UpdateRunStore(path));
        all.Request();
        var run = all.ConfirmAsync();
        await Task.Delay(30);
        // When
        await all.ResumeAsync();
        // Then
        Assert.False(all.Resumed);
        Assert.Equal(UpdateAllPhase.Running, all.Phase);
        hold.SetResult();
        await run;
    }

    [Fact]
    public async Task Given_update_all_runs_When_it_logs_Then_started_joined_held_and_finished_lines_name_each_machine()
    {
        // Given
        var (_, local) = await SettledOutdatedAsync("This device", "local", local: true);
        var (_, studio) = Machine("Studio", "studio");
        await studio.CheckAsync();
        var (_, c, release, check) = await CheckingAsync("Tower", "tower", version: "0.2.0");
        var all = UpdateAllOf([local, studio, c]);
        var log = new List<string>();
        all.Logged += (machine, line) => log.Add($"machine={machine} {line}");
        all.Request();
        var run = all.ConfirmAsync();
        // When
        release.SetResult();
        await check;
        await run;
        // Then
        Assert.Contains(log, l => l.StartsWith("machine=mercury ") && l.Contains("update-all started") && l.Contains("Tower"));
        Assert.Contains(log, l => l.StartsWith("machine=Tower ") && l.Contains("already current"));
        Assert.Contains(log, l => l.StartsWith("machine=This device ") && l.Contains("holding its restart"));
        Assert.Contains(log, l => l.StartsWith("machine=mercury ") && l.Contains("update-all finished"));
    }
    [Fact]
    public void Given_no_file_path_When_a_run_is_saved_Then_it_lasts_for_the_session()
    {
        // Given
        var store = new UpdateRunStore(null);
        // When
        store.Save(new UpdateRun(T0, [new("studio", "0.2.0")]));
        // Then
        Assert.Equal(T0, store.Load()!.StartedAt);
        store.Clear();
        Assert.Null(store.Load());
    }

    [Fact]
    public async Task Given_a_cut_short_run_When_the_person_dismisses_its_summary_Then_the_saved_run_is_cleared()
    {
        // Given
        var path = TempFile();
        var (_, a) = await SettledOutdatedAsync("Studio", "studio");
        var (bm, b) = Machine("Laptop", "laptop");
        await b.CheckAsync();
        using var leaving = new CancellationTokenSource();
        bm.BeforeEnable = () => { leaving.Cancel(); leaving.Token.ThrowIfCancellationRequested(); return Task.CompletedTask; };
        var all = UpdateAllOf([a, b], new UpdateRunStore(path));
        all.Request();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => all.ConfirmAsync(leaving.Token));
        // When
        all.Dismiss();
        // Then
        Assert.Null(new UpdateRunStore(path).Load());
    }

    [Fact]
    public async Task Given_the_other_machines_finished_installing_before_this_devices_restart_When_it_restarts_Then_it_logs_no_holding()
    {
        // Given
        var (lm, local) = Machine("This device", "local", local: true);
        var (_, a) = await SettledOutdatedAsync("Studio", "studio");
        await local.CheckAsync();
        var othersDone = new TaskCompletionSource();
        lm.BeforeEnable = () => othersDone.Task;
        var all = UpdateAllOf([local, a]);
        var log = new List<string>();
        all.Logged += (_, line) => log.Add(line);
        all.Request();
        var run = all.ConfirmAsync();
        await Task.Delay(100);
        // When
        othersDone.SetResult();
        await run;
        // Then
        Assert.DoesNotContain(log, l => l.Contains("holding"));
        Assert.Equal(1, lm.Restarts);
    }

    [Fact]
    public async Task Given_a_checking_machine_that_failed_an_earlier_install_When_its_check_ends_Then_this_device_still_waits_for_its_new_install()
    {
        // Given
        var (lm, local) = Machine("This device", "local", local: true);
        await local.CheckAsync();
        var (_, a) = await SettledOutdatedAsync("Studio", "studio");
        var (tm, tower) = Machine("Tower", "tower");
        await tower.CheckAsync();
        tm.Memory.Fail = (op, _) => op == "write" ? "disk full" : null;
        await tower.InstallAsync();
        tm.Memory.Fail = null;
        tower.Forget();
        var read = new TaskCompletionSource();
        tm.ProfilesHold = read.Task;
        var check = tower.CheckAsync();
        await Task.Yield();
        var installing = new TaskCompletionSource();
        tm.BeforeEnable = () => installing.Task;
        var all = UpdateAllOf([local, a, tower]);
        all.Request();
        var run = all.ConfirmAsync();
        // When
        read.SetResult();
        await check;
        await Task.Delay(200);
        var restartsWhileTowerInstalls = lm.Restarts;
        installing.SetResult();
        await run;
        // Then
        Assert.Equal(0, restartsWhileTowerInstalls);
        Assert.Equal(1, lm.Restarts);
    }

    [Fact]
    public async Task Given_a_checking_machine_that_drops_off_briefly_When_it_reconnects_before_the_wait_ends_Then_it_is_still_updated()
    {
        // Given
        var (_, a) = await SettledOutdatedAsync("Studio", "studio");
        var (_, b) = await SettledOutdatedAsync("Laptop", "laptop");
        var up = true;
        var (machine, c, release, check) = await CheckingAsync("Tower", "tower", connected: () => up);
        var all = UpdateAllOf([a, b, c]);
        all.Request();
        up = false;
        var run = all.ConfirmAsync();
        await Task.Delay(60);
        // When
        up = true;
        release.SetResult();
        await check;
        await run;
        // Then
        Assert.Equal(["default", "scribe"], machine.Enabled.Order());
    }
}
