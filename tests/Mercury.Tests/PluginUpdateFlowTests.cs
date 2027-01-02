using Mercury.Core.Gateway;
using Mercury.Core.Gateway.Health;
using Mercury.Core.Groups.Store;
using Mercury.Core.Plugin;
using Mercury.Core.Updates;

namespace Mercury.Tests;

/// <summary>The smooth plugin update: one confirm with the restart included, the restart waits until the machine's agents are idle,
/// Update all across out-of-date machines, and the opt-in automatic update.</summary>
public class PluginUpdateFlowTests
{
    internal sealed class FlowMachine(string home = "/u/.hermes") : IPluginMachine
    {
        public MemoryMachineFiles Memory { get; } = new(home);
        public IMachineFiles Files => Memory;
        public List<PluginProfile> Profiles { get; } = [new("default", home), new("scribe", home + "/profiles/scribe")];
        public List<string> Enabled { get; } = [];
        public GatewayFacts Gateway { get; set; } = new();
        public Queue<GatewayFacts> LaterFacts { get; } = new();
        public Queue<Func<ActiveWork?>> LaterWork { get; } = new();
        public Func<ActiveWork?> Work { get; set; } = () => new ActiveWork([]);
        public int Restarts { get; private set; }
        public Action? OnRestart { get; set; }
        public Func<Task>? BeforeEnable { get; set; }
        public int Reads { get; private set; }

        public string? ProfilesFail { get; set; }

        /// <summary>While set, listing the profiles (the first step of a plugin check) waits for it: a slow machine.</summary>
        public Task? ProfilesHold { get; set; }

        /// <summary>How many times the profiles were listed (every plugin check lists them once per try).</summary>
        public int ProfileReads { get; private set; }

        /// <summary>Runs on each listing with its 1-based number, before it answers (a call that waits, or fails in its own way).</summary>
        public Func<int, Task>? ProfilesStep { get; set; }

        public async Task<IReadOnlyList<PluginProfile>> ProfilesAsync(CancellationToken ct)
        {
            var call = ++ProfileReads;
            if (ProfilesStep is { } step) await step(call);
            if (ProfilesHold is { } hold) await hold;
            return ProfilesFail is { } why ? throw new MachineFilesException(why) : Profiles;
        }

        public Task<bool> IsOnAsync(string profile, CancellationToken ct) => Task.FromResult(true);

        public async Task<bool> EnableAsync(string profile, CancellationToken ct)
        {
            if (BeforeEnable is { } hook) await hook();
            Enabled.Add(profile);
            return false;
        }

        /// <summary>While set, a gateway read waits for it (a slow machine).</summary>
        public Task? GatewayHold { get; set; }

        public async Task<GatewayFacts> GatewayAsync(CancellationToken ct)
        {
            Reads++;
            if (GatewayHold is { } hold) await hold;
            return LaterFacts.Count > 0 ? LaterFacts.Dequeue() : Gateway;
        }

        public Task RestartAsync(CancellationToken ct)
        {
            Restarts++;
            OnRestart?.Invoke();
            return Task.CompletedTask;
        }

        public int Starts { get; private set; }

        public Action? OnStart { get; set; }

        public Task StartGatewayAsync(CancellationToken ct)
        {
            Starts++;
            OnStart?.Invoke();
            return Task.CompletedTask;
        }

        public Task<ActiveWork?> ActiveWorkAsync(CancellationToken ct) => Task.FromResult(LaterWork.Count > 0 ? LaterWork.Dequeue()() : Work());

        public void Install(string version)
        {
            foreach (var p in Profiles) InstallOn(p, version);
        }

        // A copy of the bundled version (0.2.0) is the whole test package, since the check also compares its other files.
        public void InstallOn(PluginProfile p, string version)
        {
            Memory.Put(PluginPaths.File(p.Home, "plugin.yaml"), $"name: mercury\nversion: \"{version}\"\n");
            if (version == "0.2.0") Memory.Put(PluginPaths.File(p.Home, "__init__.py"), "VERSION = \"0.2.0\"\n");
        }
    }

    private static readonly IReadOnlyList<PluginFile> Package =
        [new("plugin.yaml", "name: mercury\nversion: \"0.2.0\"\n"), new("__init__.py", "VERSION = \"0.2.0\"\n")];

    private static ActiveWork Busy(params string[] titles) => new([.. titles.Select(t => new ActiveWorkUnit("chat", t, "default", false))]);

    /// <summary>A clock that moves only when the flow waits, so a 30-minute cap passes in no real time.</summary>
    private sealed class FakeTime
    {
        public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public int Waits { get; private set; }

        public Task Delay(TimeSpan span, CancellationToken ct)
        {
            Waits++;
            Now += span;
            return Task.CompletedTask;
        }
    }

    private static async Task<(FlowMachine Machine, MachinePlugin Plugin, FakeTime Time)> OutdatedAsync(string label = "Studio", string id = "studio", FlowMachine? machine = null)
    {
        machine ??= new FlowMachine();
        machine.Install("0.1.0");
        var time = new FakeTime();
        var plugin = new MachinePlugin(id, label, () => machine, "0.2.0", Package)
        {
            RestartPoll = TimeSpan.FromSeconds(5), RestartMaxBackPolls = 3, Delay = time.Delay, Clock = () => time.Now, DoneClearAfter = null,
        };
        await plugin.CheckAsync();
        return (machine, plugin, time);
    }

    // ---- what counts as busy ----

    [Fact]
    public void Given_hermes_lists_two_running_units_When_combined_Then_the_machine_is_busy_with_both_named()
    {
        // Given / When
        var work = MachineWork.From(new GatewayFacts(), Busy("Fix login", "Nightly digest"), 0);
        // Then
        Assert.Equal(2, work.Count);
        Assert.Equal(["Fix login", "Nightly digest"], work.Labels);
        Assert.True(work.FromHermes);
        Assert.False(work.Idle);
    }

    [Fact]
    public void Given_hermes_lists_nothing_but_the_status_counts_a_turn_When_combined_Then_the_machine_is_busy()
    {
        // Given / When
        var work = MachineWork.From(new GatewayFacts { Busy = true, ActiveAgents = 0 }, new ActiveWork([]), 0);
        // Then
        Assert.Equal(1, work.Count);
        Assert.False(work.Idle);
    }

    [Fact]
    public void Given_an_older_hermes_without_the_work_list_When_a_chat_mercury_follows_works_Then_the_machine_is_busy()
    {
        // Given / When
        var work = MachineWork.From(new GatewayFacts(), null, 1);
        // Then
        Assert.Equal(1, work.Count);
        Assert.False(work.FromHermes);
        Assert.Empty(work.Labels);
    }

    [Fact]
    public void Given_every_view_is_quiet_When_combined_Then_the_machine_is_idle()
    {
        // Given / When
        var work = MachineWork.From(new GatewayFacts { ActiveAgents = 3 }, new ActiveWork([]), 0);
        // Then
        Assert.True(work.Idle);
    }

    [Fact]
    public void Given_three_busy_turns_and_one_listed_unit_When_combined_Then_the_larger_count_wins()
    {
        // Given / When
        var work = MachineWork.From(new GatewayFacts { Busy = true, ActiveAgents = 3 }, Busy("A"), 2);
        // Then
        Assert.Equal(3, work.Count);
    }

    // ---- restart when idle ----

    private static IdleRestart Idle(FlowMachine machine, FakeTime time, Func<int>? mercury = null) =>
        new(machine.GatewayAsync, machine.ActiveWorkAsync, mercury ?? (() => 0), machine.RestartAsync, time.Delay, () => time.Now)
        { Poll = TimeSpan.FromSeconds(5), WaitCap = TimeSpan.FromMinutes(30), MaxBackPolls = 3 };

    [Fact]
    public async Task Given_a_busy_machine_that_goes_idle_When_restarting_Then_it_waits_then_restarts_once()
    {
        // Given
        var machine = new FlowMachine();
        var time = new FakeTime();
        machine.LaterWork.Enqueue(() => Busy("Fix login"));
        machine.LaterWork.Enqueue(() => Busy("Fix login"));
        var restart = Idle(machine, time);
        var seen = new List<MachineWork>();
        restart.Waiting = seen.Add;
        var restartsWhenAnnounced = -1;
        restart.Restarting = () => restartsWhenAnnounced = machine.Restarts;
        // When
        var outcome = await restart.RunAsync();
        // Then
        Assert.Equal(IdleRestartOutcome.Restarted, outcome);
        Assert.Equal(1, machine.Restarts);
        Assert.Equal(2, seen.Count);
        Assert.Equal(["Fix login"], seen[0].Labels);
        Assert.Equal(0, restartsWhenAnnounced);
    }

    [Fact]
    public async Task Given_an_idle_machine_When_restarting_Then_it_restarts_without_waiting()
    {
        // Given
        var machine = new FlowMachine();
        var time = new FakeTime();
        var restart = Idle(machine, time);
        var waited = 0;
        restart.Waiting = _ => waited++;
        // When
        var outcome = await restart.RunAsync();
        // Then
        Assert.Equal(IdleRestartOutcome.Restarted, outcome);
        Assert.Equal(0, waited);
        Assert.Equal(1, machine.Restarts);
    }

    [Fact]
    public async Task Given_a_machine_that_stays_busy_When_the_cap_passes_Then_it_stops_without_restarting_and_says_what_runs()
    {
        // Given
        var machine = new FlowMachine { Work = () => Busy("Long job") };
        var time = new FakeTime();
        var restart = Idle(machine, time);
        // When
        var outcome = await restart.RunAsync();
        // Then
        Assert.Equal(IdleRestartOutcome.StillBusy, outcome);
        Assert.Equal(0, machine.Restarts);
        Assert.Equal(["Long job"], restart.LastWork!.Labels);
        Assert.Equal(TimeSpan.FromMinutes(30) / TimeSpan.FromSeconds(5), time.Waits);
    }

    [Fact]
    public async Task Given_a_busy_machine_When_restart_now_is_pressed_during_the_wait_Then_it_restarts_without_waiting_for_idle()
    {
        // Given
        var machine = new FlowMachine { Work = () => Busy("Long job") };
        var time = new FakeTime();
        var restart = Idle(machine, time);
        restart.Waiting = _ => restart.RestartNow();
        // When
        var outcome = await restart.RunAsync();
        // Then
        Assert.Equal(IdleRestartOutcome.Restarted, outcome);
        Assert.Equal(1, machine.Restarts);
        Assert.True(time.Waits < 5);
    }

    [Fact]
    public async Task Given_a_busy_machine_When_the_wait_is_cancelled_Then_nothing_restarts()
    {
        // Given
        var machine = new FlowMachine { Work = () => Busy("Long job") };
        var time = new FakeTime();
        var restart = Idle(machine, time);
        restart.Waiting = _ => restart.Cancel();
        // When
        var outcome = await restart.RunAsync();
        // Then
        Assert.Equal(IdleRestartOutcome.Cancelled, outcome);
        Assert.Equal(0, machine.Restarts);
    }

    [Fact]
    public async Task Given_cancel_and_restart_now_pressed_together_When_the_wait_ends_Then_cancel_wins_and_nothing_restarts()
    {
        // Given
        var machine = new FlowMachine { Work = () => Busy("Long job") };
        var restart = Idle(machine, new FakeTime());
        restart.Waiting = _ => { restart.Cancel(); restart.RestartNow(); };
        // When
        var outcome = await restart.RunAsync();
        // Then
        Assert.Equal(IdleRestartOutcome.Cancelled, outcome);
        Assert.Equal(0, machine.Restarts);
    }

    [Fact]
    public async Task Given_a_long_poll_When_restart_now_is_pressed_Then_the_wait_is_cut_short()
    {
        // Given: a look that would wait forever until the restart is asked for
        var machine = new FlowMachine { Work = () => Busy("Long job") };
        var restart = new IdleRestart(machine.GatewayAsync, machine.ActiveWorkAsync, () => 0, machine.RestartAsync,
            (_, ct) => machine.Restarts == 0 ? Task.Delay(Timeout.Infinite, ct) : Task.CompletedTask) { MaxBackPolls = 3 };
        restart.Waiting = _ => restart.RestartNow();
        // When
        var run = restart.RunAsync();
        var finished = await Task.WhenAny(run, Task.Delay(3000)) == run;
        // Then
        Assert.True(finished);
        Assert.Equal(1, machine.Restarts);
    }

    [Theory]
    [InlineData(GatewaySupervision.None, IdleRestartOutcome.NoService)]
    [InlineData(GatewaySupervision.Unknown, IdleRestartOutcome.ServiceUnknown)]
    public async Task Given_a_gateway_no_service_brings_back_When_asked_to_restart_now_Then_it_is_never_restarted(GatewaySupervision supervision, IdleRestartOutcome expected)
    {
        // Given
        var machine = new FlowMachine { Gateway = new GatewayFacts { Supervision = supervision } };
        var restart = Idle(machine, new FakeTime());
        // When
        var outcome = await restart.RunAsync(now: true);
        // Then
        Assert.Equal(expected, outcome);
        Assert.Equal(0, machine.Restarts);
    }

    [Fact]
    public async Task Given_the_service_is_removed_while_waiting_When_the_machine_goes_idle_Then_it_is_not_restarted()
    {
        // Given
        var machine = new FlowMachine();
        machine.LaterWork.Enqueue(() => Busy("Fix login"));
        machine.LaterFacts.Enqueue(new GatewayFacts());
        machine.Gateway = new GatewayFacts { Supervision = GatewaySupervision.None };
        var restart = Idle(machine, new FakeTime());
        // When
        var outcome = await restart.RunAsync();
        // Then
        Assert.Equal(IdleRestartOutcome.NoService, outcome);
        Assert.Equal(RestartPlan.NeedsService, restart.Plan);
        Assert.Equal(0, machine.Restarts);
    }

    [Fact]
    public async Task Given_the_work_list_fails_once_When_restarting_Then_that_look_counts_as_busy_and_the_next_decides()
    {
        // Given
        var machine = new FlowMachine();
        machine.LaterWork.Enqueue(() => throw new InvalidOperationException("reset"));
        var restart = Idle(machine, new FakeTime());
        var waited = 0;
        restart.Waiting = _ => waited++;
        // When
        var outcome = await restart.RunAsync();
        // Then
        Assert.Equal(1, waited);
        Assert.Equal(IdleRestartOutcome.Restarted, outcome);
    }

    [Fact]
    public async Task Given_a_gateway_that_keeps_its_old_pid_When_restarted_Then_it_is_not_back()
    {
        // Given
        var machine = new FlowMachine { Gateway = new GatewayFacts { GatewayPid = 7, ServiceKind = "windows" } };
        var restart = Idle(machine, new FakeTime());
        // When
        var outcome = await restart.RunAsync();
        // Then
        Assert.Equal(IdleRestartOutcome.NotBack, outcome);
        Assert.Equal("windows", restart.ServiceKind);
    }

    [Fact]
    public async Task Given_a_chat_mercury_follows_is_working_When_restarting_Then_it_waits_for_it()
    {
        // Given
        var machine = new FlowMachine();
        var working = 2;
        var restart = Idle(machine, new FakeTime(), () => working > 0 ? working-- : 0);
        var waited = 0;
        restart.Waiting = _ => waited++;
        // When
        await restart.RunAsync();
        // Then
        Assert.Equal(2, waited);
        Assert.Equal(1, machine.Restarts);
    }

    // ---- one confirm, restart included ----

    [Fact]
    public async Task Given_an_outdated_machine_with_a_service_When_the_update_is_confirmed_Then_it_installs_and_restarts_with_no_second_confirm()
    {
        // Given
        var (machine, plugin, _) = await OutdatedAsync();
        machine.OnRestart = () => machine.Gateway = new GatewayFacts { GatewayPid = 8 };
        var phases = new List<PluginPhase>();
        plugin.Changed += () => { if (phases.LastOrDefault() != plugin.Phase) phases.Add(plugin.Phase); };
        // When
        plugin.RequestInstall();
        await plugin.ConfirmAsync();
        // Then
        Assert.Equal(1, machine.Restarts);
        Assert.Equal(PluginPhase.Done, plugin.Phase);
        Assert.False(plugin.RestartNeeded);
        Assert.True(plugin.Restarted);
        Assert.Equal([PluginPhase.Installing, PluginPhase.WaitingForIdle, PluginPhase.Restarting, PluginPhase.CheckingGateway, PluginPhase.Done], phases.SkipWhile(p => p == PluginPhase.Confirm).ToList());
        Assert.Equal("Plugin v0.2.0 installed · gateway restarted", PluginWording.DoneText(plugin));
    }

    [Fact]
    public async Task Given_agents_working_When_the_update_is_confirmed_Then_it_shows_the_wait_and_restarts_once_they_finish()
    {
        // Given
        var (machine, plugin, _) = await OutdatedAsync();
        machine.LaterWork.Enqueue(() => Busy("Fix login"));
        var waitingTexts = new List<string>();
        var workWhileRestarting = false;
        plugin.Changed += () =>
        {
            if (plugin.Phase == PluginPhase.WaitingForIdle && plugin.Work is not null) waitingTexts.Add(PluginWording.WaitingText(plugin) + " / " + PluginWording.WorkDetail(plugin.Work));
            if (plugin.Phase == PluginPhase.Restarting && plugin.Work is not null) workWhileRestarting = true;
        };
        // When
        plugin.RequestInstall();
        await plugin.ConfirmAsync();
        // Then
        Assert.Contains("Waiting for agents on Studio to finish… / Still running: Fix login", waitingTexts);
        Assert.False(workWhileRestarting);
        Assert.Equal(1, machine.Restarts);
        Assert.Null(plugin.Work);
    }

    [Theory]
    [InlineData(GatewaySupervision.None, RestartPlan.NeedsService)]
    [InlineData(GatewaySupervision.Unknown, RestartPlan.Unknown)]
    public async Task Given_a_gateway_no_service_brings_back_When_the_update_is_confirmed_Then_it_is_held_with_the_commands_and_never_restarted(GatewaySupervision supervision, RestartPlan plan)
    {
        // Given
        var machine = new FlowMachine { Gateway = new GatewayFacts { Supervision = supervision } };
        var (_, plugin, _) = await OutdatedAsync(machine: machine);
        var phases = new HashSet<PluginPhase>();
        plugin.Changed += () => phases.Add(plugin.Phase);
        // When
        plugin.RequestInstall();
        await plugin.ConfirmAsync();
        var reads = machine.Reads;
        await plugin.RestartWhenIdleAsync();
        await plugin.RestartNow();
        // Then: no wait starts, and asking again reads nothing
        Assert.DoesNotContain(PluginPhase.WaitingForIdle, phases);
        Assert.DoesNotContain(PluginPhase.Restarting, phases);
        Assert.Equal(reads, machine.Reads);
        Assert.Equal(0, machine.Restarts);
        Assert.Equal(PluginPhase.Done, plugin.Phase);
        Assert.True(plugin.RestartNeeded);
        Assert.Equal(plan, plugin.RestartPlan);
    }

    [Fact]
    public async Task Given_the_restart_waits_When_the_person_cancels_Then_nothing_restarts_and_the_restart_stays_owed_until_asked_again()
    {
        // Given
        var (machine, plugin, _) = await OutdatedAsync();
        machine.Work = () => Busy("Long job");
        var stayed = false;
        plugin.Changed += () =>
        {
            if (plugin.Phase != PluginPhase.WaitingForIdle || plugin.Work is null) return;
            plugin.Dismiss();
            plugin.RequestInstall();
            stayed = plugin.Phase == PluginPhase.WaitingForIdle;
            plugin.CancelWait();
        };
        plugin.RequestInstall();
        // When
        await plugin.ConfirmAsync();
        // Then
        Assert.True(stayed);
        Assert.Equal(0, machine.Restarts);
        Assert.Equal(PluginPhase.Done, plugin.Phase);
        Assert.True(plugin.RestartNeeded);
        Assert.Equal(PluginWording.RestartSkipped("Studio"), plugin.RestartNote);
        // And asked again once the agents are done
        machine.Work = () => new ActiveWork([]);
        await plugin.RestartWhenIdleAsync();
        Assert.Equal(1, machine.Restarts);
        Assert.False(plugin.RestartNeeded);
        Assert.Null(plugin.RestartNote);
    }

    [Fact]
    public async Task Given_the_restart_waits_When_the_person_presses_restart_now_Then_it_restarts_at_once()
    {
        // Given
        var (machine, plugin, time) = await OutdatedAsync();
        machine.Work = () => Busy("Long job");
        plugin.Changed += () => { if (plugin.Phase == PluginPhase.WaitingForIdle && plugin.Work is not null) _ = plugin.RestartNow(); };
        plugin.RequestInstall();
        // When
        await plugin.ConfirmAsync();
        // Then
        Assert.Equal(1, machine.Restarts);
        Assert.Equal(PluginPhase.Done, plugin.Phase);
        Assert.True(time.Waits < 10);
    }

    [Fact]
    public async Task Given_agents_still_working_at_the_cap_When_the_wait_ends_Then_the_person_is_asked_and_can_keep_waiting_or_restart_now()
    {
        // Given
        var (machine, plugin, _) = await OutdatedAsync();
        machine.Work = () => Busy("Long job");
        plugin.RequestInstall();
        // When
        await plugin.ConfirmAsync();
        // Then
        Assert.Equal(PluginPhase.StillBusy, plugin.Phase);
        Assert.Equal(0, machine.Restarts);
        Assert.True(plugin.RestartNeeded);
        Assert.Equal(["Long job"], plugin.Work!.Labels);
        Assert.Equal("Agents on Studio are still working after 30 minutes.", PluginWording.StillBusyAfter("Studio", plugin.WaitCap));
        // And keeping waiting starts a new wait that restarts once idle
        machine.LaterWork.Enqueue(() => Busy("Long job"));
        machine.Work = () => new ActiveWork([]);
        await plugin.RestartWhenIdleAsync();
        Assert.Equal(1, machine.Restarts);
        Assert.Equal(PluginPhase.Done, plugin.Phase);
    }

    [Fact]
    public async Task Given_agents_still_working_at_the_cap_When_restart_now_is_pressed_Then_it_restarts()
    {
        // Given
        var (machine, plugin, _) = await OutdatedAsync();
        machine.Work = () => Busy("Long job");
        plugin.RequestInstall();
        await plugin.ConfirmAsync();
        // When
        await plugin.RestartNow();
        // Then
        Assert.Equal(1, machine.Restarts);
        Assert.Equal(PluginPhase.Done, plugin.Phase);
        Assert.False(plugin.RestartNeeded);
    }

    [Fact]
    public async Task Given_agents_still_working_at_the_cap_When_the_person_chooses_later_Then_the_restart_stays_owed()
    {
        // Given
        var (machine, plugin, _) = await OutdatedAsync();
        machine.Work = () => Busy("Long job");
        plugin.RequestInstall();
        await plugin.ConfirmAsync();
        // When
        plugin.CancelWait();
        // Then
        Assert.Equal(PluginPhase.Done, plugin.Phase);
        Assert.True(plugin.RestartNeeded);
        Assert.Equal(PluginWording.RestartSkipped("Studio"), plugin.RestartNote);
        Assert.Equal(0, machine.Restarts);
    }

    [Fact]
    public async Task Given_nothing_to_wait_for_When_restart_now_or_cancel_is_pressed_Then_nothing_happens()
    {
        // Given
        var (machine, plugin, _) = await OutdatedAsync();
        // When
        await plugin.RestartNow();
        plugin.CancelWait();
        await plugin.RestartWhenIdleAsync();
        // Then
        Assert.Equal(0, machine.Restarts);
        Assert.Equal(PluginPhase.None, plugin.Phase);
        Assert.Equal(0, machine.Reads);
    }

    [Fact]
    public async Task Given_an_update_is_requested_When_its_confirm_shows_Then_it_says_up_front_the_gateway_restarts_once_idle()
    {
        // Given
        var (_, plugin, _) = await OutdatedAsync();
        // When
        plugin.RequestInstall();
        await plugin.ReadPlanAsync();
        // Then
        Assert.Equal(PluginPhase.Confirm, plugin.Phase);
        Assert.Equal("Update the Mercury plugin on Studio to v0.2.0?", PluginWording.ConfirmTitle(plugin));
        Assert.Equal("Its gateway restarts once no agent there is working.", PluginWording.ConfirmRestart(plugin));
    }

    [Theory]
    [InlineData(GatewaySupervision.None, "Its gateway can't restart by itself, so you restart it on Studio afterwards.")]
    [InlineData(GatewaySupervision.Unknown, "Mercury can't tell how its gateway runs, so you restart it on Studio afterwards.")]
    public async Task Given_a_gateway_no_service_brings_back_When_its_update_confirm_shows_Then_it_says_the_person_restarts_it(GatewaySupervision supervision, string expected)
    {
        // Given
        var machine = new FlowMachine { Gateway = new GatewayFacts { Supervision = supervision } };
        var (_, plugin, _) = await OutdatedAsync(machine: machine);
        // When
        plugin.RequestInstall();
        await plugin.ReadPlanAsync();
        // Then
        Assert.Equal(expected, PluginWording.ConfirmRestart(plugin));
    }

    [Fact]
    public async Task Given_a_fresh_install_When_its_confirm_shows_Then_no_restart_is_promised_and_the_gateway_is_not_read()
    {
        // Given
        var machine = new FlowMachine();
        var plugin = new MachinePlugin("studio", "Studio", () => machine, "0.2.0", Package);
        await plugin.CheckAsync();
        // When
        plugin.RequestInstall();
        // Then
        Assert.Null(PluginWording.ConfirmRestart(plugin));
        Assert.Equal("Install the Mercury plugin on Studio?", PluginWording.ConfirmTitle(plugin));
        Assert.Equal(0, machine.Reads);
    }

    [Fact]
    public async Task Given_a_finished_update_with_nothing_owed_When_a_few_seconds_pass_Then_the_result_clears_itself()
    {
        // Given
        var (machine, plugin, _) = await OutdatedAsync();
        machine.OnRestart = () => machine.Gateway = new GatewayFacts { GatewayPid = 8 };
        plugin.DoneClearAfter = TimeSpan.FromMilliseconds(20);
        plugin.RequestInstall();
        // When
        await plugin.ConfirmAsync();
        var done = plugin.Phase;
        for (var i = 0; i < 100 && plugin.Phase != PluginPhase.None; i++) await Task.Delay(10);
        // Then
        Assert.Equal(PluginPhase.Done, done);
        Assert.Equal(PluginPhase.None, plugin.Phase);
    }

    [Fact]
    public async Task Given_a_held_restart_or_a_failure_When_a_few_seconds_pass_Then_the_result_stays()
    {
        // Given
        var held = new FlowMachine { Gateway = new GatewayFacts { Supervision = GatewaySupervision.None } };
        var (_, heldPlugin, _) = await OutdatedAsync(machine: held);
        var stuck = new FlowMachine { Gateway = new GatewayFacts { GatewayPid = 7 } };
        var (_, failedPlugin, _) = await OutdatedAsync(machine: stuck);
        heldPlugin.DoneClearAfter = failedPlugin.DoneClearAfter = TimeSpan.FromMilliseconds(10);
        heldPlugin.RequestInstall();
        failedPlugin.RequestInstall();
        // When
        await heldPlugin.ConfirmAsync();
        await failedPlugin.ConfirmAsync();
        await Task.Delay(80);
        // Then
        Assert.Equal(PluginPhase.Done, heldPlugin.Phase);
        Assert.Equal(PluginPhase.Failed, failedPlugin.Phase);
        // And a gateway that didn't come back isn't asked to restart again from the card
        await failedPlugin.RestartWhenIdleAsync();
        Assert.Equal(1, stuck.Restarts);
    }

    [Fact]
    public async Task Given_one_agent_refuses_the_write_When_an_update_is_confirmed_Then_it_fails_and_the_gateway_is_not_restarted()
    {
        // Given
        var (machine, plugin, _) = await OutdatedAsync();
        machine.Memory.Fail = (op, path) => op == "write" && path.Contains("scribe", StringComparison.Ordinal) ? "disk full" : null;
        plugin.RequestInstall();
        // When
        await plugin.ConfirmAsync();
        // Then
        Assert.Equal(PluginPhase.Failed, plugin.Phase);
        Assert.Equal(0, machine.Restarts);
        Assert.Contains("scribe", plugin.Error);
    }

    [Fact]
    public async Task Given_a_gate_card_for_an_update_When_it_shows_Then_the_restart_plan_is_read_once_and_a_fresh_install_reads_none()
    {
        // Given
        var (outdated, updating, _) = await OutdatedAsync();
        var fresh = new FlowMachine();
        var installing = new MachinePlugin("laptop", "Laptop", () => fresh, "0.2.0", Package);
        await installing.CheckAsync();
        // When
        updating.EnsurePlanRead();
        updating.EnsurePlanRead();
        installing.EnsurePlanRead();
        // Then
        Assert.Equal(1, outdated.Reads);
        Assert.Equal(RestartPlan.Ready, updating.RestartPlan);
        Assert.Equal(0, fresh.Reads);
    }

    [Fact]
    public async Task Given_a_slow_machine_When_the_gate_card_redraws_before_its_plan_arrives_Then_the_plan_is_still_read_once()
    {
        // Given
        var (machine, plugin, _) = await OutdatedAsync();
        var slow = new TaskCompletionSource();
        machine.GatewayHold = slow.Task;
        // When
        plugin.EnsurePlanRead();
        plugin.EnsurePlanRead();
        var reads = machine.Reads;
        slow.SetResult();
        for (var i = 0; i < 100 && plugin.RestartPlan == RestartPlan.Unread; i++) await Task.Delay(10);
        // Then
        Assert.Equal(1, reads);
        Assert.Equal(RestartPlan.Ready, plugin.RestartPlan);
    }

    [Fact]
    public async Task Given_a_fresh_install_that_needs_no_restart_When_confirmed_Then_the_gateway_is_never_read()
    {
        // Given
        var machine = new FlowMachine();
        var plugin = new MachinePlugin("studio", "Studio", () => machine, "0.2.0", Package) { DoneClearAfter = null };
        await plugin.CheckAsync();
        plugin.RequestInstall();
        // When
        await plugin.ConfirmAsync();
        // Then
        Assert.Equal(0, machine.Reads);
        Assert.Equal(0, machine.Restarts);
        Assert.Equal("Plugin v0.2.0 installed", PluginWording.DoneText(plugin));
    }

    // ---- update all ----

    private static async Task<(List<(FlowMachine Machine, MachinePlugin Plugin)> All, PluginUpdateAll UpdateAll)> FleetAsync(int outdated, int current = 0)
    {
        var all = new List<(FlowMachine, MachinePlugin)>();
        string[] names = ["Studio", "Laptop", "Tower", "Den"];
        for (var i = 0; i < outdated + current; i++)
        {
            var machine = new FlowMachine();
            machine.OnRestart = () => machine.Gateway = new GatewayFacts { GatewayPid = 8 };
            if (i < outdated)
            {
                var (_, plugin, _) = await OutdatedAsync(names[i], names[i].ToLowerInvariant(), machine);
                all.Add((machine, plugin));
            }
            else
            {
                machine.Install("0.2.0");
                var plugin = new MachinePlugin(names[i].ToLowerInvariant(), names[i], () => machine, "0.2.0", Package);
                await plugin.CheckAsync();
                all.Add((machine, plugin));
            }
        }
        var plugins = all.Select(a => a.Item2).ToList();
        return (all, new PluginUpdateAll(() => plugins));
    }

    [Fact]
    public async Task Given_one_outdated_machine_When_update_all_is_offered_Then_it_is_not_since_its_own_update_does_it()
    {
        // Given
        var (_, updateAll) = await FleetAsync(outdated: 1, current: 1);
        // When
        updateAll.Request();
        // Then
        Assert.Empty(updateAll.Offered);
        Assert.Equal(UpdateAllPhase.None, updateAll.Phase);
    }

    [Fact]
    public async Task Given_two_outdated_machines_When_update_all_is_requested_Then_one_confirm_lists_both_and_nothing_is_written()
    {
        // Given
        var (all, updateAll) = await FleetAsync(outdated: 2, current: 1);
        // When
        updateAll.Request();
        // Then
        Assert.Equal(2, updateAll.Offered.Count);
        Assert.Equal(UpdateAllPhase.Confirm, updateAll.Phase);
        Assert.Equal(["Studio: v0.1.0 → v0.2.0", "Laptop: v0.1.0 → v0.2.0"], updateAll.Machines.Select(PluginWording.UpdateAllLine));
        Assert.Equal("Update the Mercury plugin on 2 machines to v0.2.0?", PluginWording.UpdateAllTitle(2, "0.2.0"));
        Assert.Equal("Update all (2 machines)", PluginWording.UpdateAllButton(2));
        Assert.All(all, a => Assert.Empty(a.Machine.Enabled));
    }

    [Fact]
    public async Task Given_the_update_all_confirm_When_cancelled_Then_nothing_runs()
    {
        // Given
        var (all, updateAll) = await FleetAsync(outdated: 2);
        updateAll.Request();
        // When
        updateAll.Cancel();
        await updateAll.ConfirmAsync();
        // Then
        Assert.Equal(UpdateAllPhase.None, updateAll.Phase);
        Assert.All(all, a => Assert.Equal(0, a.Machine.Restarts));
    }

    [Fact]
    public async Task Given_two_outdated_machines_When_update_all_is_confirmed_Then_they_update_side_by_side_and_end_with_one_summary()
    {
        // Given
        var (all, updateAll) = await FleetAsync(outdated: 2);
        var entered = 0;
        var release = new TaskCompletionSource();
        var bothInside = new TaskCompletionSource();
        foreach (var (machine, _) in all)
            machine.BeforeEnable = async () =>
            {
                if (Interlocked.Increment(ref entered) == 2) bothInside.TrySetResult();
                await release.Task;
            };
        updateAll.Request();
        // When
        var run = updateAll.ConfirmAsync();
        var parallel = await Task.WhenAny(bothInside.Task, Task.Delay(2000)) == bothInside.Task;
        var midway = updateAll.Lines.Select(l => l.Step).ToList();
        updateAll.Request();
        var stillRunning = updateAll.Phase;
        release.SetResult();
        await run;
        // Then
        Assert.True(parallel);
        Assert.Equal(UpdateAllPhase.Running, stillRunning);
        Assert.All(midway, s => Assert.Equal(MachineStep.Updating, s));
        Assert.Equal(UpdateAllPhase.Finished, updateAll.Phase);
        Assert.All(all, a => Assert.Equal(1, a.Machine.Restarts));
        Assert.All(updateAll.Lines, l => Assert.Equal((MachineStep.Done, "Done"), (l.Step, l.Text)));
        Assert.Equal("Updated 2 machines.", updateAll.Summary);
        // And dismissing clears it
        updateAll.Dismiss();
        Assert.Equal(UpdateAllPhase.None, updateAll.Phase);
    }

    [Fact]
    public async Task Given_more_machines_go_out_of_date_while_update_all_runs_When_it_is_asked_again_Then_the_running_list_is_kept()
    {
        // Given
        var (all, updateAll) = await FleetAsync(outdated: 2, current: 2);
        var release = new TaskCompletionSource();
        foreach (var (machine, _) in all.Take(2)) machine.BeforeEnable = () => release.Task;
        updateAll.Request();
        var run = updateAll.ConfirmAsync();
        foreach (var (machine, plugin) in all.Skip(2))
        {
            machine.Install("0.1.0");
            await plugin.CheckAsync();
        }
        // When
        updateAll.Request();
        // Then
        Assert.Equal(UpdateAllPhase.Running, updateAll.Phase);
        Assert.Equal(["Studio", "Laptop"], updateAll.Machines.Select(m => m.Label));
        release.SetResult();
        await run;
    }

    [Fact]
    public async Task Given_one_machine_without_a_service_When_update_all_finishes_Then_its_line_and_the_summary_say_it_needs_the_person()
    {
        // Given
        var (all, updateAll) = await FleetAsync(outdated: 2);
        all[1].Machine.Gateway = new GatewayFacts { Supervision = GatewaySupervision.None };
        all[1].Machine.OnRestart = null;
        updateAll.Request();
        // When
        await updateAll.ConfirmAsync();
        // Then
        Assert.Equal(1, all[0].Machine.Restarts);
        Assert.Equal(0, all[1].Machine.Restarts);
        var line = updateAll.Lines[1];
        Assert.Equal(MachineStep.NeedsYou, line.Step);
        Assert.StartsWith("Needs you: ", line.Text);
        Assert.Contains("hermes gateway install", line.Text);
        Assert.Equal("Updated 1 of 2 machines. Laptop needs you.", updateAll.Summary);
    }

    [Fact]
    public async Task Given_each_phase_of_a_machine_When_its_line_is_made_Then_it_reads_in_plain_words()
    {
        // Given
        var (machine, plugin, _) = await OutdatedAsync();
        machine.Work = () => Busy("Long job");
        var lines = new List<(MachineStep, string)>();
        plugin.Changed += () =>
        {
            var line = PluginUpdateAll.Line(plugin);
            if (lines.Count == 0 || lines[^1] != (line.Step, line.Text)) lines.Add((line.Step, line.Text));
        };
        // When
        await plugin.InstallAsync();
        // Then
        Assert.Contains((MachineStep.Updating, "Updating…"), lines);
        Assert.Contains((MachineStep.WaitingForAgents, "Waiting for agents to finish"), lines);
        Assert.Equal((MachineStep.NeedsYou, "Needs you: agents still working after 30 minutes"), lines[^1]);
    }

    [Fact]
    public async Task Given_a_machine_whose_install_fails_When_its_line_is_made_Then_it_needs_the_person_with_the_reason()
    {
        // Given
        var (machine, plugin, _) = await OutdatedAsync();
        machine.Memory.Fail = (op, _) => op == "write" ? "disk full" : null;
        // When
        await plugin.InstallAsync();
        var line = PluginUpdateAll.Line(plugin);
        // Then
        Assert.Equal(MachineStep.NeedsYou, line.Step);
        Assert.StartsWith("Needs you: Not installed for", line.Text);
        Assert.Contains("disk full", line.Text);
    }

    // ---- automatic updates (off by default) ----

    [Fact]
    public async Task Given_automatic_updates_are_off_by_default_When_an_outdated_machine_is_considered_Then_nothing_is_written()
    {
        // Given
        var (machine, plugin, _) = await OutdatedAsync();
        var auto = new PluginAutoUpdate();
        // When
        await auto.ConsiderAsync(plugin);
        // Then
        Assert.False(auto.Enabled);
        Assert.Empty(machine.Enabled);
        Assert.Equal(0, machine.Reads);
    }

    [Fact]
    public async Task Given_automatic_updates_on_When_an_outdated_machine_with_a_service_is_considered_Then_it_is_updated_and_restarted_once_idle()
    {
        // Given
        var (machine, plugin, _) = await OutdatedAsync();
        machine.OnRestart = () => machine.Gateway = new GatewayFacts { GatewayPid = 8 };
        machine.LaterWork.Enqueue(() => Busy("Fix login"));
        var auto = new PluginAutoUpdate { Enabled = true };
        var log = new List<string>();
        auto.Logged += (p, line) => log.Add($"{p.Label}: {line}");
        // When
        await auto.ConsiderAsync(plugin);
        // Then
        Assert.Equal(["default", "scribe"], machine.Enabled);
        Assert.Equal(1, machine.Restarts);
        Assert.Equal(PluginState.Current, plugin.State);
        Assert.Equal(["Studio: updating the Mercury plugin to v0.2.0 automatically", "Studio: Mercury plugin updated automatically: Done"], log);
    }

    [Fact]
    public async Task Given_automatic_updates_on_When_the_update_fails_and_the_machine_is_considered_again_Then_it_is_not_retried_for_that_version()
    {
        // Given
        var (machine, plugin, _) = await OutdatedAsync();
        var tries = 0;
        machine.Memory.Fail = (op, _) => op == "write" && ++tries > 0 ? "disk full" : null;
        var auto = new PluginAutoUpdate { Enabled = true };
        await auto.ConsiderAsync(plugin);
        var triesAfterFirst = tries;
        plugin.Dismiss();
        // When
        await auto.ConsiderAsync(plugin);
        await auto.ConsiderAsync(plugin);
        // Then
        Assert.True(triesAfterFirst > 0);
        Assert.Equal(triesAfterFirst, tries);
        Assert.Equal(PluginState.Outdated, plugin.State);
    }

    [Fact]
    public async Task Given_a_machine_tried_once_When_a_later_read_finds_it_current_and_then_out_of_date_again_Then_it_is_tried_again()
    {
        // Given
        var (machine, plugin, _) = await OutdatedAsync();
        machine.OnRestart = () => machine.Gateway = new GatewayFacts { GatewayPid = 8 };
        var auto = new PluginAutoUpdate { Enabled = true };
        await auto.ConsiderAsync(plugin);
        plugin.Dismiss();
        await auto.ConsiderAsync(plugin);
        // When: someone puts the old copy back
        machine.Install("0.1.0");
        await plugin.CheckAsync();
        await auto.ConsiderAsync(plugin);
        // Then
        Assert.Equal(2, machine.Restarts);
        Assert.Equal(PluginState.Current, plugin.State);
    }

    [Theory]
    [InlineData(GatewaySupervision.None)]
    [InlineData(GatewaySupervision.Unknown)]
    public async Task Given_automatic_updates_on_When_no_service_brings_the_gateway_back_Then_the_machine_is_left_to_the_person(GatewaySupervision supervision)
    {
        // Given
        var machine = new FlowMachine { Gateway = new GatewayFacts { Supervision = supervision } };
        var (_, plugin, _) = await OutdatedAsync(machine: machine);
        var auto = new PluginAutoUpdate { Enabled = true };
        var log = new List<string>();
        auto.Logged += (_, line) => log.Add(line);
        // When
        await auto.ConsiderAsync(plugin);
        // Then
        Assert.Empty(machine.Enabled);
        Assert.Equal(0, machine.Restarts);
        Assert.Equal(PluginPhase.None, plugin.Phase);
        Assert.Single(log);
        Assert.StartsWith("not updated automatically:", log[0]);
    }

    [Fact]
    public async Task Given_automatic_updates_on_When_the_person_already_opened_the_confirm_Then_it_is_not_started_behind_them()
    {
        // Given
        var (machine, plugin, _) = await OutdatedAsync();
        var auto = new PluginAutoUpdate { Enabled = true };
        plugin.RequestInstall();
        var reads = machine.Reads;
        // When
        await auto.ConsiderAsync(plugin);
        // Then
        Assert.Empty(machine.Enabled);
        Assert.Equal(PluginPhase.Confirm, plugin.Phase);
        Assert.Equal(reads, machine.Reads);
        // And once the person closes the confirm, the automatic update still gets its one try
        plugin.Dismiss();
        await auto.ConsiderAsync(plugin);
        Assert.Equal(["default", "scribe"], machine.Enabled);
    }

    [Fact]
    public async Task Given_a_failed_automatic_update_When_a_later_read_fails_Then_that_proves_nothing_and_it_is_still_not_retried()
    {
        // Given
        var (machine, plugin, _) = await OutdatedAsync();
        var tries = 0;
        machine.Memory.Fail = (op, _) => op == "write" && ++tries > 0 ? "disk full" : null;
        var auto = new PluginAutoUpdate { Enabled = true };
        await auto.ConsiderAsync(plugin);
        plugin.Dismiss();
        var first = tries;
        machine.ProfilesFail = "no answer";
        await plugin.CheckAsync();
        await auto.ConsiderAsync(plugin);
        machine.ProfilesFail = null;
        await plugin.CheckAsync();
        // When
        await auto.ConsiderAsync(plugin);
        // Then
        Assert.Equal(PluginState.Outdated, plugin.State);
        Assert.Equal(first, tries);
    }

    [Fact]
    public async Task Given_automatic_updates_on_When_a_current_machine_is_considered_Then_nothing_happens()
    {
        // Given
        var machine = new FlowMachine();
        machine.Install("0.2.0");
        var plugin = new MachinePlugin("studio", "Studio", () => machine, "0.2.0", Package);
        await plugin.CheckAsync();
        var auto = new PluginAutoUpdate { Enabled = true };
        // When
        await auto.ConsiderAsync(plugin);
        // Then
        Assert.Equal(0, machine.Reads);
        Assert.Empty(machine.Enabled);
    }
}
