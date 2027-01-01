using Mercury.Core.Gateway.Health;
using Mercury.Core.Plugin;
using Mercury.Core.Updates;
using static Mercury.Tests.PluginUpdateFlowTests;

namespace Mercury.Tests;

/// <summary>The Updates window's model: which machines have anything update-related, in what order, the pane's one mark, one line and
/// count for each, and the items in the window, built from the machines' plugin and Hermes state.</summary>
public class UpdatesModelTests
{
    private static readonly IReadOnlyList<PluginFile> Package =
        [new("plugin.yaml", "name: mercury\nversion: \"0.2.0\"\n"), new("__init__.py", "VERSION = \"0.2.0\"\n")];

    private sealed record Hermes(string Id, string Label, MachineVersionStatus Version, UpdateFlowState Flow) : IHermesUpdateFacts;

    private static Hermes Behind(string id = "studio", string label = "Studio", int behind = 14) =>
        new(id, label, new(VersionState.Available, "0.11.2", "0.12.0", behind, "stable"), UpdateFlowState.Idle);

    private static Hermes Fine(string id, string label) => new(id, label, new(VersionState.UpToDate, "0.12.0"), UpdateFlowState.Idle);

    private static GatewayFacts Gw(int generation, params PlatformFact[] platforms) => new() { GatewayPid = 100 + generation, Platforms = platforms };

    private static PlatformFact Up() => new("api_server", "connected");

    private static PlatformFact Parked() => new("api_server", "fatal", "bind_error", "Could not bind 192.0.2.10:8642: address already in use", NeedsAttention: true);

    /// <summary>A machine with two agents: <paramref name="installed"/> is the version on both (null = none), read already.</summary>
    private static async Task<(FlowMachine Machine, MachinePlugin Plugin)> PluginAsync(string id, string label, string? installed, bool local = false, bool check = true)
    {
        var machine = new FlowMachine();
        if (installed is not null) machine.Install(installed);
        machine.Gateway = Gw(0, Up());
        machine.OnRestart = () => machine.Gateway = Gw(machine.Restarts, Up());
        var plugin = new MachinePlugin(id, label, () => machine, "0.2.0", Package)
        {
            IsLocal = local, RestartPoll = TimeSpan.FromMilliseconds(5), RestartMaxBackPolls = 3, Delay = (_, _) => Task.Delay(1), DoneClearAfter = null,
            RestartRetryDelay = TimeSpan.Zero,
        };
        if (check) await plugin.CheckAsync();
        return (machine, plugin);
    }

    // A wait that fails the test instead of hanging it.
    private static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 400 && !done(); i++) await Task.Delay(5);
        Assert.True(done(), "timed out waiting");
    }

    private static UpdatesView View(IEnumerable<MachinePlugin> plugins, IEnumerable<IHermesUpdateFacts>? hermes = null, PluginUpdateAll? all = null, IReadOnlyList<DoneNote>? sticky = null)
    {
        var list = plugins.ToList();
        return UpdatesModel.Build(list, hermes ?? [], all ?? new PluginUpdateAll(() => list), "local", sticky);
    }

    // ---- checks in flight ----

    private static Hermes Checking(string id, string label) => new(id, label, new(VersionState.Checking, "0.11.2"), UpdateFlowState.Idle);

    [Fact]
    public async Task Given_a_current_machine_being_checked_again_When_built_Then_the_window_says_it_is_still_checking()
    {
        // Given
        var (machine, plugin) = await PluginAsync("local", "This device", "0.2.0", local: true);
        var hold = new TaskCompletionSource();
        machine.ProfilesHold = hold.Task;
        var check = plugin.CheckAsync();
        // When
        var view = View([plugin], [Fine("local", "This device")]);
        hold.SetResult();
        await check;
        // Then
        Assert.Equal(1, view.Checking);
    }

    [Fact]
    public async Task Given_a_hermes_version_check_in_flight_When_built_Then_the_window_says_it_is_still_checking()
    {
        // Given
        var (_, plugin) = await PluginAsync("studio", "Studio", "0.2.0");
        // When
        var view = View([plugin], [Checking("studio", "Studio")]);
        // Then
        Assert.Equal(1, view.Checking);
    }

    [Fact]
    public async Task Given_two_machines_one_checking_both_ways_When_built_Then_each_machine_counts_once()
    {
        // Given
        var (machine, busy) = await PluginAsync("studio", "Studio", "0.2.0");
        var (_, calm) = await PluginAsync("tower", "Tower", "0.2.0");
        var hold = new TaskCompletionSource();
        machine.ProfilesHold = hold.Task;
        var check = busy.CheckAsync();
        // When
        var view = View([busy, calm], [Checking("studio", "Studio"), Fine("tower", "Tower")]);
        hold.SetResult();
        await check;
        // Then
        Assert.Equal(1, view.Checking);
    }

    [Fact]
    public async Task Given_every_check_finished_When_built_Then_nothing_is_checking()
    {
        // Given
        var (_, plugin) = await PluginAsync("local", "This device", "0.2.0", local: true);
        // When
        var view = View([plugin], [Fine("local", "This device")]);
        // Then
        Assert.Equal(0, view.Checking);
    }

    [Theory]
    [InlineData(0, 0, "Everything is up to date.")]
    [InlineData(1, 0, "Checking 1 machine…")]
    [InlineData(3, 0, "Checking 3 machines…")]
    [InlineData(2, 1, "Still checking 2 machines…")]
    [InlineData(1, 2, "Still checking 1 machine…")]
    [InlineData(0, 2, null)]
    public void Given_checks_and_sections_When_the_status_is_worded_Then_it_never_says_up_to_date_while_checking(int checking, int sections, string? expected)
    {
        // When
        var text = UpdatesWording.CheckStatus(checking, sections);
        // Then
        Assert.Equal(expected, text);
    }

    // ---- the pane's row ----

    [Fact]
    public async Task Given_nothing_to_update_When_summarised_Then_the_row_is_hidden()
    {
        // Given
        var (_, plugin) = await PluginAsync("local", "This device", "0.2.0", local: true);
        // When
        var view = View([plugin], [Fine("local", "This device")]);
        // Then
        Assert.False(view.Summary.Visible);
        Assert.Empty(view.Sections);
    }

    [Fact]
    public async Task Given_a_plugin_gap_a_hermes_update_and_a_failure_When_summarised_Then_it_counts_each_machine_once_and_those_that_need_you()
    {
        // Given
        var (_, gap) = await PluginAsync("laptop", "Laptop", "0.1.0");
        var (_, fine) = await PluginAsync("studio", "Studio", "0.2.0");
        var (_, clean) = await PluginAsync("tower", "Tower", "0.2.0");
        var hermes = new IHermesUpdateFacts[]
        {
            Behind("laptop", "Laptop"), Behind("studio", "Studio"),
            new Hermes("tower", "Tower", new(VersionState.UpToDate, "0.12.0"), new(UpdatePhase.Failed, Error: "no route")),
        };
        // When
        var view = View([gap, fine, clean], hermes);
        // Then
        Assert.Equal(3, view.Summary.Machines);
        Assert.Equal(1, view.Summary.NeedsYou);
        Assert.Equal("1 needs you", view.Summary.NeedsYouText);
    }

    [Fact]
    public async Task Given_a_machine_still_on_its_first_plugin_check_When_summarised_Then_it_is_not_counted()
    {
        // Given
        var hold = new TaskCompletionSource();
        var (machine, plugin) = await PluginAsync("laptop", "Laptop", "0.2.0", check: false);
        machine.ProfilesHold = hold.Task;
        var reading = plugin.CheckAsync();
        // When
        var view = View([plugin]);
        hold.SetResult();
        await reading;
        // Then
        Assert.False(view.Summary.Visible);
        Assert.Empty(view.Sections);
        Assert.Equal(PaneLineKind.Checking, view.Pane("laptop").Line.Kind);
        Assert.True(view.Pane("laptop").HidesAgents);
    }

    // ---- the mark on a machine header ----

    [Fact]
    public async Task Given_an_out_of_date_plugin_When_marked_Then_it_is_an_update_arrow_with_the_reason()
    {
        // Given
        var (_, plugin) = await PluginAsync("laptop", "Laptop", "0.1.0");
        // When
        var mark = View([plugin]).Pane("laptop").Mark;
        // Then
        Assert.Equal(UpdateMarkKind.Available, mark.Kind);
        Assert.Equal("Mercury plugin update needed", mark.Tooltip);
    }

    [Fact]
    public void Given_a_hermes_update_When_marked_Then_it_is_an_update_arrow_with_the_version_move()
    {
        // Given / When
        var mark = View([], [Behind()]).Pane("studio").Mark;
        // Then
        Assert.Equal(UpdateMarkKind.Available, mark.Kind);
        Assert.Equal("Hermes update available: 0.11.2 → 0.12.0", mark.Tooltip);
    }

    [Fact]
    public async Task Given_a_plugin_gap_and_a_hermes_update_When_marked_Then_the_one_tooltip_names_both()
    {
        // Given
        var (_, plugin) = await PluginAsync("studio", "Studio", "0.1.0");
        // When
        var mark = View([plugin], [Behind()]).Pane("studio").Mark;
        // Then
        Assert.Equal("Mercury plugin update needed · Hermes update available: 0.11.2 → 0.12.0", mark.Tooltip);
    }

    [Fact]
    public async Task Given_a_plugin_update_waiting_for_agents_When_marked_Then_it_is_a_spinner_saying_what_it_waits_for()
    {
        // Given
        var (machine, plugin) = await PluginAsync("studio", "Studio", "0.1.0");
        machine.LaterWork.Enqueue(() => new([new("chat", "Fix login", "default", false)]));
        UpdateMark? seen = null;
        var counted = -1;
        plugin.Changed += () => { if (plugin.Phase == PluginPhase.WaitingForIdle && plugin.Work is not null) { var v = View([plugin]); seen ??= v.Pane("studio").Mark; counted = v.Summary.Machines; } };
        // When
        await plugin.InstallAsync();
        // Then
        Assert.Equal(new UpdateMark(UpdateMarkKind.Running, "Updating the Mercury plugin: waiting for agents to finish"), seen);
        Assert.Equal(1, counted);
    }

    [Fact]
    public void Given_a_hermes_update_running_When_marked_Then_it_is_a_spinner_and_a_wait_reads_as_waiting()
    {
        // Given
        var running = new Hermes("studio", "Studio", new(VersionState.Available, "0.11.2", "0.12.0"), new(UpdatePhase.Updating, Progress: "Updating…"));
        var waiting = running with { Flow = new UpdateFlowState(UpdatePhase.Updating, Running: 3, WaitingForIdle: true) };
        // When / Then
        Assert.Equal(new UpdateMark(UpdateMarkKind.Running, "Updating Hermes…"), View([], [running]).Pane("studio").Mark);
        Assert.Equal(new UpdateMark(UpdateMarkKind.Running, "Update waiting on 3 active tasks"), View([], [waiting]).Pane("studio").Mark);
    }

    [Fact]
    public async Task Given_a_platform_still_down_after_the_retry_When_marked_Then_it_is_a_warning_with_the_reason_and_wins_over_an_update_arrow()
    {
        // Given
        var (machine, plugin) = await PluginAsync("tower", "Tower", "0.1.0");
        machine.OnRestart = () => machine.Gateway = Gw(machine.Restarts, Parked());
        await plugin.InstallAsync();
        // When
        var view = View([plugin], [Behind("tower", "Tower")]);
        // Then
        Assert.Equal(PluginPhase.PlatformDown, plugin.Phase);
        Assert.Equal(new UpdateMark(UpdateMarkKind.NeedsYou, "Needs you: api_server didn't start after the restart (address already in use)"), view.Pane("tower").Mark);
    }

    [Fact]
    public void Given_a_failed_hermes_update_and_one_with_owed_steps_When_marked_Then_both_are_warnings()
    {
        // Given
        var failed = new Hermes("a", "Studio", new(VersionState.Available, "0.11.2"), new(UpdatePhase.Failed, Error: "disk full"));
        var owed = new Hermes("b", "Tower", new(VersionState.UpToDate, "0.12.0"), new(UpdatePhase.Done, Note: "Updated, but still owed: skills sync."));
        // When
        var view = View([], [failed, owed]);
        // Then
        Assert.Equal(new UpdateMark(UpdateMarkKind.NeedsYou, "Needs you: Couldn’t update this machine: disk full"), view.Pane("a").Mark);
        Assert.Equal(new UpdateMark(UpdateMarkKind.NeedsYou, "Needs you: Updated, but still owed: skills sync."), view.Pane("b").Mark);
    }

    [Fact]
    public async Task Given_a_machine_with_nothing_to_do_When_marked_Then_it_has_no_mark_and_no_line()
    {
        // Given
        var (_, plugin) = await PluginAsync("laptop", "Laptop", "0.2.0");
        // When
        var pane = View([plugin], [Fine("laptop", "Laptop")]).Pane("laptop");
        // Then
        Assert.Equal(MachinePaneView.Quiet, pane);
    }

    // ---- the line under a header ----

    [Theory]
    [InlineData("0.1.0", "Needs the Mercury plugin update")]
    [InlineData(null, "Needs the Mercury plugin")]
    public async Task Given_a_machine_held_back_by_its_plugin_When_lined_Then_it_says_so_with_Review_and_hides_its_agents(string? installed, string text)
    {
        // Given
        var (_, plugin) = await PluginAsync("laptop", "Laptop", installed);
        // When
        var pane = View([plugin]).Pane("laptop");
        // Then
        Assert.Equal(new PaneLine(PaneLineKind.Blocked, text, "Review…"), pane.Line);
        Assert.True(pane.HidesAgents);
    }

    [Fact]
    public async Task Given_a_plugin_that_needs_the_person_When_lined_Then_the_reason_is_the_line_with_Fix()
    {
        // Given
        var (machine, plugin) = await PluginAsync("laptop", "Laptop", "0.1.0");
        machine.Gateway = Gw(0, Up()) with { Supervision = GatewaySupervision.None };
        await plugin.InstallAsync();
        // When
        var pane = View([plugin]).Pane("laptop");
        // Then
        Assert.Equal(PaneLineKind.NeedsYou, pane.Line.Kind);
        Assert.StartsWith("no service brings its gateway back", pane.Line.Text);
        Assert.Equal("Fix…", pane.Line.Link);
        Assert.False(pane.HidesAgents);
    }

    [Fact]
    public async Task Given_a_gated_machine_whose_plugin_check_failed_When_lined_Then_the_fix_line_wins_over_the_review_line_and_its_agents_stay_hidden()
    {
        // Given
        var (machine, plugin) = await PluginAsync("laptop", "Laptop", "0.2.0", check: false);
        machine.ProfilesFail = "no route";
        await plugin.CheckAsync();
        // When
        var pane = View([plugin]).Pane("laptop");
        // Then
        Assert.Equal(PluginGate.Blocked, plugin.Gate);
        Assert.Equal(PaneLineKind.NeedsYou, pane.Line.Kind);
        Assert.Contains("no route", pane.Line.Text);
        Assert.Equal("Fix…", pane.Line.Link);
        Assert.True(pane.HidesAgents);
    }

    [Fact]
    public void Given_a_hermes_update_only_When_lined_Then_there_is_no_line()
    {
        // Given / When
        var pane = View([], [Behind()]).Pane("studio");
        // Then
        Assert.Equal(PaneLine.None, pane.Line);
    }

    [Fact]
    public async Task Given_the_first_plugin_check_is_slow_When_lined_Then_the_muted_line_says_which_try_it_is_on()
    {
        // Given
        var hold = new TaskCompletionSource();
        var plugin = new MachinePlugin("laptop", "Laptop", () => new HoldingMachine(hold.Task), "0.2.0", Package)
        {
            CheckTimeout = TimeSpan.FromMilliseconds(30), SlowRetryDelay = TimeSpan.FromMilliseconds(1),
        };
        PaneLine? slow = null;
        plugin.Changed += () => { if (plugin.Slow) slow ??= View([plugin]).Pane("laptop").Line; };
        // When
        var reading = plugin.CheckAsync();
        await Until(() => !(slow is null));
        hold.SetResult();
        await reading;
        // Then
        Assert.Equal(new PaneLine(PaneLineKind.Checking, "Checking the Mercury plugin… slow to answer, try 2 of 3", null), slow);
    }

    // ---- the window's sections ----

    [Fact]
    public async Task Given_pending_running_and_needs_you_machines_When_sectioned_Then_needs_you_comes_first_then_running_then_pending_and_a_quiet_machine_has_none()
    {
        // Given
        var (_, pending) = await PluginAsync("laptop", "Laptop", "0.1.0", local: true);
        var (_, quiet) = await PluginAsync("quiet", "Quiet", "0.2.0");
        var running = new Hermes("studio", "Studio", new(VersionState.Available, "0.11.2", "0.12.0"), new(UpdatePhase.Updating, Progress: "Updating…"));
        var failing = new Hermes("tower", "Tower", new(VersionState.UpToDate, "0.12.0"), new(UpdatePhase.Failed, Error: "x"));
        // When
        var view = View([pending, quiet], [running, failing]);
        // Then
        Assert.Equal(["tower", "studio", "laptop"], view.Sections.Select(s => s.Id));
        Assert.Equal([SectionRank.NeedsYou, SectionRank.Running, SectionRank.Pending], view.Sections.Select(s => s.Rank));
        Assert.Equal(["Needs you", "Updating", "Plugin needed"], view.Sections.Select(s => s.Status));
        Assert.Equal("3 machines", view.HeaderCount);
        Assert.Equal(new PaneSummary(3, 1), view.Summary);
    }

    [Fact]
    public async Task Given_this_device_and_another_in_the_same_state_When_sectioned_Then_this_device_is_first_and_tagged()
    {
        // Given
        var (_, other) = await PluginAsync("studio", "Studio", "0.1.0");
        var (_, local) = await PluginAsync("local", "Laptop", "0.1.0", local: true);
        // When
        var view = View([other, local]);
        // Then
        Assert.Equal(["local", "studio"], view.Sections.Select(s => s.Id));
        Assert.Equal("this device", view.Sections[0].Tag);
        Assert.Null(view.Sections[1].Tag);
    }

    [Fact]
    public async Task Given_this_device_is_named_this_device_When_tagged_Then_the_name_is_not_repeated()
    {
        // Given
        var (_, local) = await PluginAsync("local", "This device", "0.1.0", local: true);
        // When
        var section = View([local]).Sections.Single();
        // Then
        Assert.Null(section.Tag);
    }

    [Fact]
    public async Task Given_an_out_of_date_plugin_on_two_agents_When_itemised_Then_the_item_names_the_move_the_agents_and_an_Update_button_and_the_card_is_the_confirm()
    {
        // Given
        var (_, plugin) = await PluginAsync("laptop", "Laptop", "0.1.0");
        // When
        var item = View([plugin]).Sections.Single().Plugin!;
        // Then
        Assert.Equal(ItemKind.Needed, item.Kind);
        Assert.Equal("Mercury plugin v0.1.0 → v0.2.0", item.Title);
        Assert.Equal("2 agents · Its gateway restarts once no agent there is working.", item.Detail);
        Assert.Equal([ItemAction.Update], item.Actions);
        Assert.Equal(["default", "scribe"], item.Agents.Select(a => a.Profile));
        Assert.False(item.UseFlow);
    }

    [Fact]
    public async Task Given_no_plugin_and_a_turned_off_one_When_itemised_Then_the_buttons_read_Install_and_Turn_on()
    {
        // Given
        var (_, none) = await PluginAsync("a", "A", null);
        var plugin = new MachinePlugin("c", "C", () => new OffMachine(), "0.2.0", Package);
        await plugin.CheckAsync();
        // When
        var view = View([none, plugin]);
        // Then
        Assert.Equal([ItemAction.Install], view.Section("a")!.Plugin!.Actions);
        Assert.Equal("Mercury plugin v0.2.0 (not installed)", view.Section("a")!.Plugin!.Title);
        Assert.Equal([ItemAction.TurnOn], view.Section("c")!.Plugin!.Actions);
        Assert.Equal("Mercury plugin v0.2.0 (turned off)", view.Section("c")!.Plugin!.Title);
    }

    /// <summary>A machine whose agent list waits for <c>hold</c>, and gives up when the check's deadline cancels it.</summary>
    private sealed class HoldingMachine(Task hold) : IPluginMachine
    {
        private readonly FlowMachine _inner = new();

        public Mercury.Core.Groups.Store.IMachineFiles Files => _inner.Files;
        public async Task<IReadOnlyList<PluginProfile>> ProfilesAsync(CancellationToken ct) { await hold.WaitAsync(ct); return await _inner.ProfilesAsync(ct); }
        public Task<bool> IsOnAsync(string profile, CancellationToken ct) => _inner.IsOnAsync(profile, ct);
        public Task<bool> EnableAsync(string profile, CancellationToken ct) => _inner.EnableAsync(profile, ct);
        public Task<GatewayFacts> GatewayAsync(CancellationToken ct) => _inner.GatewayAsync(ct);
        public Task RestartAsync(CancellationToken ct) => _inner.RestartAsync(ct);
    }

    private sealed class OffMachine : IPluginMachine
    {
        private readonly FlowMachine _inner = new();

        public OffMachine() => _inner.Install("0.2.0");

        public Mercury.Core.Groups.Store.IMachineFiles Files => _inner.Files;
        public Task<IReadOnlyList<PluginProfile>> ProfilesAsync(CancellationToken ct) => _inner.ProfilesAsync(ct);
        public Task<bool> IsOnAsync(string profile, CancellationToken ct) => Task.FromResult(false);
        public Task<bool> EnableAsync(string profile, CancellationToken ct) => _inner.EnableAsync(profile, ct);
        public Task<GatewayFacts> GatewayAsync(CancellationToken ct) => _inner.GatewayAsync(ct);
        public Task RestartAsync(CancellationToken ct) => _inner.RestartAsync(ct);
    }

    [Fact]
    public async Task Given_an_update_waiting_for_busy_agents_When_itemised_Then_the_steps_run_installed_then_waiting_with_what_runs_then_the_gateway_check_and_Restart_now_is_offered()
    {
        // Given
        var (machine, plugin) = await PluginAsync("studio", "Studio", "0.1.0");
        machine.LaterWork.Enqueue(() => new([new("chat", "Fix login", "default", false)]));
        PluginItem? seen = null;
        plugin.Changed += () => { if (plugin.Phase == PluginPhase.WaitingForIdle && plugin.Work is not null) seen ??= View([plugin]).Sections.Single().Plugin; };
        // When
        await plugin.InstallAsync();
        // Then
        Assert.NotNull(seen);
        Assert.Equal(ItemKind.Running, seen.Kind);
        Assert.Equal(
            [new ItemStep(StepState.Done, "Installed on 2 agents"),
             new ItemStep(StepState.Now, "Waiting for agents to finish, then restarting", "Still running: Fix login"),
             new ItemStep(StepState.Todo, "Check the gateway came back")],
            seen.Steps);
        Assert.Equal([ItemAction.RestartNow, ItemAction.CancelWait], seen.Actions);
    }

    [Fact]
    public async Task Given_an_update_checking_the_gateway_When_itemised_Then_the_last_step_is_the_current_one()
    {
        // Given
        var (_, plugin) = await PluginAsync("studio", "Studio", "0.1.0");
        IReadOnlyList<ItemStep>? steps = null;
        plugin.Changed += () => { if (plugin.Phase == PluginPhase.CheckingGateway) steps ??= View([plugin]).Sections.Single().Plugin!.Steps; };
        // When
        await plugin.InstallAsync();
        // Then
        Assert.Equal([StepState.Done, StepState.Done, StepState.Now], steps!.Select(s => s.State));
        Assert.Equal("Checking the gateway came back", steps![2].Text);
    }

    [Fact]
    public async Task Given_a_platform_that_stayed_down_When_itemised_Then_the_error_is_shown_with_Restart_gateway_and_the_item_needs_you()
    {
        // Given
        var (machine, plugin) = await PluginAsync("tower", "Tower", "0.1.0");
        machine.OnRestart = () => machine.Gateway = Gw(machine.Restarts, Parked());
        await plugin.InstallAsync();
        // When
        var section = View([plugin]).Sections.Single();
        // Then
        Assert.Equal("Needs you", section.Status);
        Assert.Equal("Mercury plugin v0.2.0 installed", section.Plugin!.Title);
        Assert.Equal("api_server didn't start after the restart (address already in use). Mercury retried once.", section.Plugin.Problem);
        Assert.Equal([ItemAction.RestartGateway], section.Plugin.Actions);
    }

    [Fact]
    public async Task Given_a_gateway_with_no_service_When_itemised_Then_the_commands_are_the_problem_and_there_is_no_restart_button()
    {
        // Given
        var (machine, plugin) = await PluginAsync("laptop", "Laptop", "0.1.0");
        machine.Gateway = Gw(0, Up()) with { Supervision = GatewaySupervision.None };
        await plugin.InstallAsync();
        // When
        var item = View([plugin]).Sections.Single().Plugin!;
        // Then
        Assert.Equal(PluginWording.NeedsService("Laptop"), item.Problem);
        Assert.Empty(item.Actions);
    }

    [Fact]
    public async Task Given_a_failed_install_When_itemised_Then_the_error_shows_with_a_retry_and_Dismiss()
    {
        // Given
        var (machine, plugin) = await PluginAsync("laptop", "Laptop", "0.1.0");
        machine.Memory.Fail = (op, _) => op == "write" ? "disk is read-only" : null;
        await plugin.InstallAsync();
        // When
        var item = View([plugin]).Sections.Single().Plugin!;
        // Then
        Assert.Contains("disk is read-only", item.Problem);
        Assert.Equal([ItemAction.Update, ItemAction.Dismiss], item.Actions);
    }

    [Fact]
    public async Task Given_a_plugin_check_that_failed_When_itemised_Then_the_error_shows_with_Check_again()
    {
        // Given
        var (machine, plugin) = await PluginAsync("laptop", "Laptop", "0.2.0", check: false);
        machine.ProfilesFail = "no route";
        await plugin.CheckAsync();
        // When
        var view = View([plugin]);
        // Then
        Assert.Equal([ItemAction.CheckAgain], view.Sections.Single().Plugin!.Actions);
        Assert.Contains("no route", view.Sections.Single().Plugin!.Problem);
        Assert.Equal(1, view.Summary.NeedsYou);
    }

    [Fact]
    public void Given_a_hermes_update_When_itemised_Then_the_item_names_the_move_channel_and_commits_behind_and_offers_Update_Hermes()
    {
        // Given / When
        var item = View([], [Behind()]).Sections.Single().Hermes!;
        // Then
        Assert.Equal("Hermes v0.11.2 → v0.12.0", item.Title);
        Assert.Equal("Stable releases · 14 commits behind", item.Detail);
        Assert.Equal(UpdateWording.ConfirmDescription, item.Note);
        Assert.Equal([ItemAction.UpdateHermes], item.Actions);
        Assert.Equal("Update available", View([], [Behind()]).Sections.Single().Status);
    }

    [Fact]
    public void Given_hermes_is_too_old_When_itemised_Then_it_needs_you_with_the_command_to_run_there()
    {
        // Given
        var old = new Hermes("a", "Studio", new(VersionState.TooOld, "0.5.0", Feature: "updating", Required: "0.9.0", Command: "hermes update"), UpdateFlowState.Idle);
        // When
        var section = View([], [old]).Sections.Single();
        // Then
        Assert.Equal("Needs you", section.Status);
        Assert.Equal("Hermes on Studio is too old for updating; update to ≥ 0.9.0. Run hermes update on that machine.", section.Hermes!.Problem);
        Assert.Empty(section.Hermes.Actions);
    }

    [Fact]
    public void Given_an_update_confirm_opened_elsewhere_When_itemised_Then_the_item_draws_its_own_flow_with_no_second_button()
    {
        // Given
        var asked = Behind() with { Flow = new UpdateFlowState(UpdatePhase.Confirm) };
        // When
        var item = View([], [asked]).Sections.Single().Hermes!;
        // Then
        Assert.True(item.UseFlow);
        Assert.Empty(item.Actions);
    }

    // ---- Update all ----

    [Fact]
    public async Task Given_two_out_of_date_machines_and_one_still_checking_When_summarised_Then_Update_all_counts_all_three()
    {
        // Given
        var (_, a) = await PluginAsync("a", "A", "0.1.0");
        var (_, b) = await PluginAsync("b", "B", "0.1.0");
        var hold = new TaskCompletionSource();
        var (machine, c) = await PluginAsync("c", "C", "0.2.0", check: false);
        machine.ProfilesHold = hold.Task;
        var reading = c.CheckAsync();
        // When
        var view = View([a, b, c]);
        hold.SetResult();
        await reading;
        // Then
        Assert.True(view.UpdateAll.CanStart);
        Assert.Equal("Update all (3)", view.UpdateAll.Button);
    }

    [Fact]
    public async Task Given_one_out_of_date_machine_When_summarised_Then_there_is_no_Update_all()
    {
        // Given
        var (_, a) = await PluginAsync("a", "A", "0.1.0");
        // When / Then
        Assert.False(View([a]).UpdateAll.CanStart);
    }

    [Fact]
    public async Task Given_Update_all_started_from_the_window_When_it_runs_Then_no_second_confirm_comes_up_and_the_machines_run_with_their_lines_in_their_sections()
    {
        // Given
        var (_, a) = await PluginAsync("a", "A", "0.1.0");
        var (_, b) = await PluginAsync("b", "B", "0.1.0");
        var all = new PluginUpdateAll(() => [a, b]);
        var phases = new List<UpdateAllPhase>();
        all.Changed += () => { if (phases.LastOrDefault() != all.Phase) phases.Add(all.Phase); };
        // When
        await all.StartAsync();
        var view = View([a, b], null, all);
        // Then
        Assert.Equal([UpdateAllPhase.Confirm, UpdateAllPhase.Running, UpdateAllPhase.Finished], phases);
        Assert.Equal("Updated 2 machines.", view.UpdateAll.Summary);
        Assert.False(view.UpdateAll.SummaryFailed);
        Assert.Equal(["a", "b"], view.Sections.Select(s => s.Id));
    }

    [Fact]
    public async Task Given_a_machine_still_being_checked_in_a_running_Update_all_When_sectioned_Then_it_has_a_section_reading_Checking()
    {
        // Given
        var (_, a) = await PluginAsync("a", "A", "0.1.0");
        var (_, b) = await PluginAsync("b", "B", "0.1.0");
        var hold = new TaskCompletionSource();
        var (machine, c) = await PluginAsync("c", "C", "0.2.0", check: false);
        machine.ProfilesHold = hold.Task;
        var reading = c.CheckAsync();
        var all = new PluginUpdateAll(() => [a, b, c]) { Poll = TimeSpan.FromMilliseconds(5) };
        var run = all.StartAsync();
        await Until(() => !(all.Phase != UpdateAllPhase.Running));
        // When
        var section = View([a, b, c], null, all).Section("c");
        hold.SetResult();
        await reading;
        await run;
        // Then
        Assert.Equal("Checking…", section!.Status);
        Assert.Equal(ItemKind.Checking, section.Plugin!.Kind);
    }

    [Fact]
    public async Task Given_a_run_resumed_after_Mercury_restarted_When_read_Then_the_view_says_so()
    {
        // Given
        var (_, a) = await PluginAsync("a", "A", "0.1.0");
        var (_, b) = await PluginAsync("b", "B", "0.1.0");
        var runs = new UpdateRunStore(null);
        runs.Save(new UpdateRun(DateTimeOffset.UtcNow, [new("a", "0.2.0"), new("b", "0.2.0")]));
        var all = new PluginUpdateAll(() => [a, b], runs) { Poll = TimeSpan.FromMilliseconds(5) };
        // When
        await all.ResumeAsync();
        // Then
        Assert.True(View([a, b], null, all).UpdateAll.Resumed);
    }

    // ---- the window's own state ----

    private static (UpdatesWindow Window, List<MachinePlugin> Plugins, PluginUpdateAll All) Open(params MachinePlugin[] plugins)
    {
        var list = plugins.ToList();
        var all = new PluginUpdateAll(() => list);
        return (new UpdatesWindow(sticky => UpdatesModel.Build(list, [], all, "local", sticky)), list, all);
    }

    [Fact]
    public void Given_the_window_When_opened_at_a_machine_and_then_another_Then_the_target_and_revision_follow_and_close_clears_them()
    {
        // Given
        var (window, _, _) = Open();
        var raised = 0;
        window.Changed += () => raised++;
        // When
        window.Open("studio");
        var first = (window.Target, window.Revision);
        window.Open("laptop");
        var second = (window.Target, window.Revision);
        window.Close();
        // Then
        Assert.Equal(("studio", 1), first);
        Assert.Equal(("laptop", 2), second);
        Assert.False(window.IsOpen);
        Assert.Null(window.Target);
        Assert.Equal(3, raised);
    }

    [Fact]
    public async Task Given_an_update_that_finishes_while_the_window_is_open_When_it_clears_Then_its_section_stays_as_done_until_the_window_closes()
    {
        // Given
        var (_, plugin) = await PluginAsync("studio", "Studio", "0.1.0");
        var (window, _, _) = Open(plugin);
        window.Open();
        plugin.DoneClearAfter = TimeSpan.FromMilliseconds(20);
        plugin.Changed += () => window.Refresh();
        // When
        await plugin.InstallAsync();
        await Until(() => !(plugin.Phase != PluginPhase.None));
        var whileOpen = window.Refresh().Sections.Single();
        window.Close();
        window.Open();
        var reopened = window.Refresh();
        // Then
        Assert.Equal(("Plugin v0.2.0 installed · gateway restarted", ItemKind.Done, "Updated"), (whileOpen.Plugin!.Title, whileOpen.Plugin.Kind, whileOpen.Status));
        Assert.Empty(reopened.Sections);
    }

    [Fact]
    public async Task Given_a_finished_Update_all_When_the_summary_is_dismissed_Then_the_finished_sections_go()
    {
        // Given
        var (_, a) = await PluginAsync("a", "A", "0.1.0");
        var (_, b) = await PluginAsync("b", "B", "0.1.0");
        var (window, _, all) = Open(a, b);
        window.Open();
        a.Changed += () => window.Refresh();
        b.Changed += () => window.Refresh();
        // Their results stay (no auto clear), as they do in the moment after a finish: dismissing must not bring them straight back.
        await all.StartAsync();
        var shown = window.Refresh().Sections.Count;
        // When
        all.Dismiss();
        window.ClearDone();
        // Then
        Assert.Equal(2, shown);
        Assert.Empty(window.Refresh().Sections);
    }

    [Fact]
    public void Given_a_hermes_update_already_done_before_the_window_opened_When_opened_Then_it_is_not_shown()
    {
        // Given
        var done = Behind() with { Version = new(VersionState.UpToDate, "0.12.0"), Flow = new(UpdatePhase.Done, Version: "0.12.0") };
        var window = new UpdatesWindow(sticky => UpdatesModel.Build([], [done], new PluginUpdateAll(() => []), "local", sticky));
        // When
        window.Open();
        // Then
        Assert.Empty(window.Refresh().Sections);
    }

    [Fact]
    public void Given_a_hermes_update_watched_running_When_it_finishes_Then_the_section_keeps_Updated_to_the_version()
    {
        // Given
        var state = Behind() with { Flow = new UpdateFlowState(UpdatePhase.Updating, Progress: "Updating…") };
        var window = new UpdatesWindow(sticky => UpdatesModel.Build([], [state], new PluginUpdateAll(() => []), "local", sticky));
        window.Open();
        window.Refresh();
        // When
        state = state with { Version = new(VersionState.UpToDate, "0.12.0"), Flow = new(UpdatePhase.Done, Version: "0.12.0") };
        var done = window.Refresh().Sections.Single();
        state = state with { Flow = UpdateFlowState.Idle };
        var after = window.Refresh().Sections.Single();
        // Then
        Assert.Equal("Updated to v0.12.0", done.Hermes!.Title);
        Assert.Equal("Updated to v0.12.0", after.Hermes!.Title);
        Assert.Equal(ItemKind.Done, after.Hermes.Kind);
    }

    // ---- holes the sweep found ----

    [Fact]
    public async Task Given_one_machine_with_an_update_When_summarised_Then_the_row_shows_and_counts_it_and_the_window_header_reads_one_machine()
    {
        // Given
        var (_, plugin) = await PluginAsync("laptop", "Laptop", "0.1.0");
        // When
        var view = View([plugin]);
        // Then
        Assert.True(view.Summary.Visible);
        Assert.Equal(1, view.Summary.Machines);
        Assert.Equal("1 machine", view.HeaderCount);
        Assert.Equal("1 machine has updates", view.Summary.Tooltip);
    }

    [Fact]
    public async Task Given_a_running_hermes_update_and_a_plugin_on_first_check_When_summarised_Then_the_running_one_counts_and_the_checking_one_is_held_back_from_its_agents_but_has_no_section()
    {
        // Given
        var running = new Hermes("studio", "Studio", new(VersionState.UpToDate, "0.12.0"), new(UpdatePhase.Updating, Progress: "Updating…"));
        var hold = new TaskCompletionSource();
        var plugin = new MachinePlugin("laptop", "Laptop", () => new HoldingMachine(hold.Task), "0.2.0", Package);
        var reading = plugin.CheckAsync();
        // When
        var view = View([plugin], [running]);
        hold.SetResult();
        await reading;
        // Then
        Assert.Equal(1, view.Summary.Machines);
        Assert.Equal(["studio"], view.Sections.Select(s => s.Id));
        Assert.True(view.Pane("laptop").HidesAgents);
    }

    [Fact]
    public void Given_a_failed_hermes_update_When_lined_Then_the_reason_is_the_red_line_with_Fix()
    {
        // Given
        var failed = new Hermes("a", "Studio", new(VersionState.Available, "0.11.2"), new(UpdatePhase.Failed, Error: "disk full"));
        // When
        var pane = View([], [failed]).Pane("a");
        // Then
        Assert.Equal(new PaneLine(PaneLineKind.NeedsYou, "Couldn’t update this machine: disk full", "Fix…"), pane.Line);
    }

    [Fact]
    public async Task Given_a_plugin_gap_and_a_hermes_update_on_one_machine_When_itemised_Then_the_section_reads_both_and_has_both_items()
    {
        // Given
        var (_, plugin) = await PluginAsync("studio", "Studio", "0.1.0");
        // When
        var section = View([plugin], [Behind()]).Sections.Single();
        // Then
        Assert.Equal("Plugin and Hermes updates", section.Status);
        Assert.NotNull(section.Plugin);
        Assert.NotNull(section.Hermes);
    }

    [Fact]
    public async Task Given_a_machine_with_one_agent_When_itemised_Then_the_detail_says_one_agent()
    {
        // Given
        var (machine, plugin) = await PluginAsync("laptop", "Laptop", "0.1.0", check: false);
        machine.Profiles.RemoveAt(1);
        await plugin.CheckAsync();
        // When
        var detail = View([plugin]).Sections.Single().Plugin!.Detail;
        // Then
        Assert.StartsWith("1 agent · ", detail);
    }

    [Fact]
    public async Task Given_a_confirm_opened_in_settings_When_itemised_Then_the_item_draws_the_plugin_flow_and_no_button()
    {
        // Given
        var (_, plugin) = await PluginAsync("laptop", "Laptop", "0.1.0");
        plugin.RequestInstall();
        // When
        var item = View([plugin]).Sections.Single().Plugin!;
        // Then
        Assert.Equal(PluginPhase.Confirm, plugin.Phase);
        Assert.True(item.UseFlow);
        Assert.Empty(item.Actions);
    }

    [Fact]
    public async Task Given_the_restart_held_for_the_other_machines_When_itemised_Then_the_step_says_so_and_no_restart_button_is_offered()
    {
        // Given
        var (_, plugin) = await PluginAsync("local", "This device", "0.1.0", local: true);
        var release = new TaskCompletionSource();
        plugin.BeforeRestart = _ => release.Task;
        PluginItem? seen = null;
        plugin.Changed += () => { if (plugin.Holding) seen ??= View([plugin]).Sections.Single().Plugin; };
        // When
        var install = plugin.InstallAsync();
        await Until(() => seen is not null);
        release.SetResult();
        await install;
        // Then
        Assert.Equal(new ItemStep(StepState.Now, "Waiting for the other machines to finish installing, then restarting"), seen!.Steps[1]);
        Assert.Empty(seen.Actions);
    }

    [Fact]
    public async Task Given_an_install_under_way_When_itemised_Then_an_update_lists_its_three_steps_and_a_fresh_install_only_the_first()
    {
        // Given
        var (updMachine, update) = await PluginAsync("a", "A", "0.1.0");
        var (fresh, install) = await PluginAsync("b", "B", null);
        IReadOnlyList<ItemStep>? updating = null, installing = null;
        updMachine.BeforeEnable = () => { updating ??= View([update]).Sections.Single().Plugin!.Steps; return Task.CompletedTask; };
        fresh.BeforeEnable = () => { installing ??= View([install]).Sections.Single().Plugin!.Steps; return Task.CompletedTask; };
        // When
        await update.InstallAsync();
        await install.InstallAsync();
        // Then
        Assert.Equal(
            [new ItemStep(StepState.Now, "Installing on 2 agents…"), new ItemStep(StepState.Todo, "Restart the gateway once nothing is running"), new ItemStep(StepState.Todo, "Check the gateway came back")],
            updating);
        Assert.Equal([new ItemStep(StepState.Now, "Installing on 2 agents…")], installing);
    }

    [Fact]
    public async Task Given_a_restart_that_is_tried_again_When_itemised_Then_the_step_says_it_restarts_again()
    {
        // Given
        var (machine, plugin) = await PluginAsync("tower", "Tower", "0.1.0");
        machine.OnRestart = () => machine.Gateway = Gw(machine.Restarts, machine.Restarts == 1 ? Parked() : Up());
        var steps = new List<string>();
        plugin.Changed += () => { if (plugin.Phase == PluginPhase.Restarting && plugin.Progress is not null) steps.Add(View([plugin]).Sections.Single().Plugin!.Steps[1].Text); };
        // When
        await plugin.InstallAsync();
        // Then
        Assert.Contains("Restarting the gateway again…", steps);
    }

    [Fact]
    public async Task Given_agents_still_working_after_the_wait_cap_When_itemised_Then_the_item_needs_you_and_draws_the_plugin_flow_for_the_question()
    {
        // Given
        var (machine, plugin) = await PluginAsync("studio", "Studio", "0.1.0");
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        plugin.Clock = () => now;
        plugin.Delay = (d, _) => { now += d; return Task.CompletedTask; };
        plugin.WaitCap = TimeSpan.FromMinutes(1);
        machine.Work = () => new([new("chat", "Fix login", "default", false)]);
        // When
        await plugin.InstallAsync();
        var view = View([plugin]);
        // Then
        Assert.Equal(PluginPhase.StillBusy, plugin.Phase);
        var item = view.Sections.Single().Plugin!;
        Assert.Equal((ItemKind.NeedsYou, true), (item.Kind, item.UseFlow));
        Assert.Equal("agents still working after 1 minute", view.Pane("studio").Line.Text);
    }

    [Fact]
    public void Given_a_running_hermes_update_When_itemised_Then_the_item_draws_the_update_flow()
    {
        // Given
        var running = new Hermes("studio", "Studio", new(VersionState.Available, "0.11.2", "0.12.0", 14, "stable"), new(UpdatePhase.Updating, Progress: "Updating…"));
        // When
        var item = View([], [running]).Sections.Single().Hermes!;
        // Then
        Assert.Equal((ItemKind.Running, true), (item.Kind, item.UseFlow));
        Assert.Equal("Hermes v0.11.2 → v0.12.0", item.Title);
    }

    [Fact]
    public void Given_hermes_updates_that_ended_cancelled_or_with_warnings_When_built_Then_their_done_notes_say_so()
    {
        // Given
        var cancelled = new Hermes("a", "A", new(VersionState.UpToDate, "0.12.0"), new(UpdatePhase.Cancelled));
        var warned = new Hermes("b", "B", new(VersionState.UpToDate, "0.12.0"), new(UpdatePhase.Done, Version: "0.12.0", Warnings: true));
        var plain = new Hermes("c", "C", new(VersionState.UpToDate, "0.12.0"), new(UpdatePhase.Done));
        // When
        var done = View([], [cancelled, warned, plain]).Done;
        // Then
        Assert.Equal(["Update cancelled.", "Updated to v0.12.0, with warnings", "Update finished"], done.Select(d => d.Text));
    }

    [Fact]
    public async Task Given_an_Update_all_that_met_a_machine_already_current_When_read_Then_nothing_is_offered_while_it_runs_and_that_section_says_already_current()
    {
        // Given
        var (_, a) = await PluginAsync("a", "A", "0.1.0");
        var (_, b) = await PluginAsync("b", "B", "0.1.0");
        var hold = new TaskCompletionSource();
        var (cMachine, c) = await PluginAsync("c", "C", "0.2.0", check: false);
        cMachine.ProfilesHold = hold.Task;
        var reading = c.CheckAsync();
        var all = new PluginUpdateAll(() => [a, b, c]) { Poll = TimeSpan.FromMilliseconds(5) };
        var run = all.StartAsync();
        await Until(() => all.Phase == UpdateAllPhase.Running);
        // When
        var during = View([a, b, c], null, all).UpdateAll;
        hold.SetResult();
        await reading;
        await run;
        var view = View([a, b, c], null, all);
        // Then
        Assert.False(during.CanStart);
        Assert.Equal("Updated 3 machines.", view.UpdateAll.Summary);
        Assert.False(view.UpdateAll.SummaryFailed);
        var already = view.Section("c")!;
        Assert.Equal(("Mercury plugin is already current", ItemKind.Done, "Already current"), (already.Plugin!.Title, already.Plugin.Kind, already.Status));
    }

    [Fact]
    public async Task Given_a_finished_Update_all_where_a_machine_has_no_service_When_read_Then_the_summary_is_marked_failed()
    {
        // Given
        var (_, a) = await PluginAsync("a", "A", "0.1.0");
        var (bMachine, b) = await PluginAsync("b", "B", "0.1.0");
        bMachine.Gateway = Gw(0, Up()) with { Supervision = GatewaySupervision.None };
        var all = new PluginUpdateAll(() => [a, b]);
        // When
        await all.StartAsync();
        var view = View([a, b], null, all);
        // Then
        Assert.Equal("Updated 1 of 2 machines. B needs you.", view.UpdateAll.Summary);
        Assert.True(view.UpdateAll.SummaryFailed);
    }

    [Fact]
    public async Task Given_a_saved_run_with_a_machine_that_never_comes_online_When_resumed_Then_its_section_needs_you_and_says_it_was_offline()
    {
        // Given
        var (_, a) = await PluginAsync("a", "A", "0.1.0");
        var away = new MachinePlugin("x", "Xray", () => new FlowMachine(), "0.2.0", Package, () => false);
        var runs = new UpdateRunStore(null);
        runs.Save(new UpdateRun(DateTimeOffset.UtcNow, [new("a", "0.2.0"), new("x", "0.2.0")]));
        var all = new PluginUpdateAll(() => [a, away], runs) { Poll = TimeSpan.FromMilliseconds(5), ConnectWait = TimeSpan.FromMilliseconds(30) };
        // When
        await all.ResumeAsync();
        var view = View([a, away], null, all);
        // Then
        var section = view.Section("x")!;
        Assert.Equal(("Needs you", ItemKind.NeedsYou), (section.Status, section.Plugin!.Kind));
        Assert.Equal([ItemAction.CheckAgain], section.Plugin.Actions);
        Assert.Contains("Xray was offline", section.Plugin.Problem);
        Assert.Equal(1, view.Summary.NeedsYou);
        Assert.Equal(new UpdateMark(UpdateMarkKind.NeedsYou, "Needs you: offline, so its plugin wasn't updated"), view.Pane("x").Mark);
        Assert.Equal("offline, so its plugin wasn't updated", view.Pane("x").Line.Text);
    }

    [Fact]
    public void Given_a_hermes_update_that_finished_twice_while_open_When_the_second_ends_differently_Then_the_kept_note_is_the_latest()
    {
        // Given
        var state = Behind() with { Flow = new UpdateFlowState(UpdatePhase.Updating, Progress: "Updating…") };
        var window = new UpdatesWindow(sticky => UpdatesModel.Build([], [state], new PluginUpdateAll(() => []), "local", sticky));
        window.Open();
        window.Refresh();
        state = state with { Version = new(VersionState.UpToDate, "0.12.0"), Flow = new(UpdatePhase.Done, Version: "0.12.0") };
        window.Refresh();
        state = state with { Flow = new UpdateFlowState(UpdatePhase.Updating, Progress: "Updating…") };
        window.Refresh();
        // When
        state = state with { Flow = new(UpdatePhase.Done, Version: "0.12.1") };
        var title = window.Refresh().Sections.Single().Hermes!.Title;
        // Then
        Assert.Equal("Updated to v0.12.1", title);
    }

    [Fact]
    public async Task Given_a_finished_update_still_showing_on_its_machine_When_the_summary_is_dismissed_Then_its_section_stays_gone_until_it_runs_again()
    {
        // Given
        var (_, plugin) = await PluginAsync("studio", "Studio", "0.1.0");
        var (window, _, _) = Open(plugin);
        window.Open();
        plugin.Changed += () => window.Refresh();
        await plugin.InstallAsync();
        var shown = window.Refresh().Sections.Count;
        // When
        window.ClearDone();
        // Then
        Assert.Equal(PluginPhase.Done, plugin.Phase);
        Assert.Equal(1, shown);
        Assert.Empty(window.Refresh().Sections);
    }
}
