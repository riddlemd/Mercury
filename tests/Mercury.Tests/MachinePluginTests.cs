using Mercury.Core.Gateway;
using Mercury.Core.Gateway.Health;
using Mercury.Core.Groups.Store;
using Mercury.Core.Plugin;
using Mercury.Core.Updates;

namespace Mercury.Tests;

public class MachinePluginTests
{
    private sealed class FakeMachine(string home = "/u/.hermes") : IPluginMachine
    {
        public MemoryMachineFiles Memory { get; } = new(home);
        public IMachineFiles Files => Memory;
        public List<PluginProfile> Profiles { get; } = [new("default", home), new("scribe", home + "/profiles/scribe")];
        public List<string> Enabled { get; } = [];
        public HashSet<string> NeedsRestart { get; } = [];
        public string? ListFails { get; set; }
        public Func<CancellationToken, Task>? ListHook { get; set; }
        public HashSet<string> Off { get; } = [];
        public string? OnFails { get; set; }
        public int Restarts { get; private set; }

        public async Task<IReadOnlyList<PluginProfile>> ProfilesAsync(CancellationToken ct)
        {
            if (ListHook is { } hook) await hook(ct);
            return ListFails is { } why ? throw new MachineFilesException(why) : Profiles;
        }

        public Func<string, CancellationToken, Task>? OnHook { get; set; }

        public int IsOnCalls { get; private set; }

        public async Task<bool> IsOnAsync(string profile, CancellationToken ct)
        {
            IsOnCalls++;
            if (OnHook is { } hook) await hook(profile, ct);
            return OnFails is { } why ? throw new InvalidOperationException(why) : !Off.Contains(profile);
        }

        public Task<bool> EnableAsync(string profile, CancellationToken ct)
        {
            Enabled.Add(profile);
            Off.Remove(profile);
            return Task.FromResult(NeedsRestart.Contains(profile));
        }

        public GatewayFacts Gateway { get; set; } = new();
        /// <summary>Called when the restart is asked for; lets a test change what the gateway reports afterwards.</summary>
        public Action? OnRestart { get; set; }
        public Queue<GatewayFacts> Later { get; } = new();
        public int Reads { get; private set; }

        public string? GatewayFails { get; set; }

        public Task<GatewayFacts> GatewayAsync(CancellationToken ct)
        {
            Reads++;
            if (GatewayFails is { } why) throw new InvalidOperationException(why);
            return Task.FromResult(Later.Count > 0 ? Later.Dequeue() : Gateway);
        }

        public Task RestartAsync(CancellationToken ct)
        {
            Restarts++;
            OnRestart?.Invoke();
            return Task.CompletedTask;
        }

        public void Install(string profileHome, string version) =>
            Memory.Put(PluginPaths.File(profileHome, "plugin.yaml"), $"name: mercury\nversion: \"{version}\"\n");
    }

    private static readonly IReadOnlyList<PluginFile> Package =
        [new("plugin.yaml", "name: mercury\nversion: \"0.2.0\"\n"), new("__init__.py", "VERSION = \"0.2.0\"\n"), new("rules.py", "# rules\n"), new("board.py", "# board\n")];

    private static MachinePlugin Plugin(FakeMachine machine) => new("h1", "Tower", () => machine, "0.2.0", Package);

    [Fact]
    public async Task Given_no_profile_has_the_plugin_When_checked_Then_it_is_not_installed_and_the_menu_offers_install()
    {
        // Given
        var machine = new FakeMachine();
        var plugin = Plugin(machine);
        // When
        await plugin.CheckAsync();
        // Then
        Assert.Equal(PluginState.NotInstalled, plugin.State);
        Assert.Equal("Install Mercury plugin", PluginWording.MenuLabel(plugin));
        Assert.Empty(machine.Memory.Writes);
    }

    [Fact]
    public async Task Given_every_profile_has_the_bundled_version_When_checked_Then_it_is_current_and_the_menu_names_the_version()
    {
        // Given
        var machine = new FakeMachine();
        foreach (var p in machine.Profiles) machine.Install(p.Home, "0.2.0");
        var plugin = Plugin(machine);
        // When
        await plugin.CheckAsync();
        // Then
        Assert.Equal(PluginState.Current, plugin.State);
        Assert.Equal("Mercury plugin v0.2.0", PluginWording.MenuLabel(plugin));
    }

    [Fact]
    public async Task Given_an_older_version_on_a_profile_When_checked_Then_it_is_outdated_and_the_menu_offers_the_move()
    {
        // Given
        var machine = new FakeMachine();
        machine.Install(machine.Profiles[0].Home, "0.1.0");
        machine.Install(machine.Profiles[1].Home, "0.2.0");
        var plugin = Plugin(machine);
        // When
        await plugin.CheckAsync();
        // Then
        Assert.Equal(PluginState.Outdated, plugin.State);
        Assert.Equal("0.1.0", plugin.Installed);
        Assert.Equal("Update Mercury plugin (v0.1.0 → v0.2.0)", PluginWording.MenuLabel(plugin));
    }

    [Fact]
    public async Task Given_one_profile_with_the_plugin_and_one_without_When_checked_Then_it_is_outdated()
    {
        // Given
        var machine = new FakeMachine();
        machine.Install(machine.Profiles[0].Home, "0.2.0");
        var plugin = Plugin(machine);
        // When
        await plugin.CheckAsync();
        // Then
        Assert.Equal(PluginState.Outdated, plugin.State);
        Assert.Equal(["scribe"], plugin.Pending.Select(c => c.Profile));
    }

    [Fact]
    public async Task Given_a_newer_version_than_Mercury_ships_When_checked_Then_it_counts_as_current_and_is_never_downgraded()
    {
        // Given
        var machine = new FakeMachine();
        foreach (var p in machine.Profiles) machine.Install(p.Home, "0.9.0");
        var plugin = Plugin(machine);
        // When
        await plugin.CheckAsync();
        plugin.RequestInstall();
        // Then
        Assert.Equal(PluginState.Current, plugin.State);
        Assert.Equal(PluginPhase.None, plugin.Phase);
        Assert.Equal("Mercury plugin v0.9.0", PluginWording.MenuLabel(plugin));
        Assert.False(PluginWording.MenuItem(plugin)!.Actionable);
    }

    [Fact]
    public async Task Given_not_installed_When_the_menu_item_is_built_Then_it_is_actionable()
    {
        // Given
        var plugin = Plugin(new FakeMachine());
        // When
        await plugin.CheckAsync();
        // Then
        Assert.Equal(new PluginMenuItem("Install Mercury plugin", true), PluginWording.MenuItem(plugin));
    }

    [Fact]
    public async Task Given_not_installed_When_installed_from_the_card_Then_it_writes_without_a_second_confirm()
    {
        // Given
        var machine = new FakeMachine();
        var plugin = Plugin(machine);
        await plugin.CheckAsync();

        // When
        await plugin.InstallAsync();

        // Then
        Assert.Equal(PluginState.Current, plugin.State);
        Assert.NotEqual(PluginPhase.Confirm, plugin.Phase);
    }

    [Fact]
    public async Task Given_the_plugin_is_current_When_installed_from_the_card_Then_nothing_happens()
    {
        // Given
        var machine = new FakeMachine();
        foreach (var p in machine.Profiles) machine.Install(p.Home, "0.9.0");
        var plugin = Plugin(machine);
        await plugin.CheckAsync();

        // When
        await plugin.InstallAsync();

        // Then
        Assert.Equal(PluginPhase.None, plugin.Phase);
    }

    [Fact]
    public async Task Given_a_restart_is_needed_When_it_is_confirmed_without_being_asked_Then_nothing_restarts()
    {
        // Given
        var machine = new FakeMachine();
        foreach (var p in machine.Profiles) machine.Install(p.Home, "0.1.0");
        var plugin = Plugin(machine);
        await plugin.CheckAsync();
        plugin.RequestInstall();
        await plugin.ConfirmAsync();
        // When
        await plugin.ConfirmRestartAsync();
        // Then
        Assert.Equal(0, machine.Restarts);
        Assert.True(plugin.RestartNeeded);
    }

    [Fact]
    public async Task Given_the_agents_cannot_be_listed_When_checked_Then_it_failed_with_the_reason()
    {
        // Given
        var machine = new FakeMachine { ListFails = "no answer" };
        var plugin = Plugin(machine);
        // When
        await plugin.CheckAsync();
        // Then
        Assert.Equal(PluginState.Failed, plugin.State);
        Assert.Contains("no answer", plugin.Error);
        Assert.Null(PluginWording.MenuLabel(plugin));
    }

    [Fact]
    public async Task Given_not_installed_When_install_is_requested_Then_it_asks_first_and_writes_nothing()
    {
        // Given
        var machine = new FakeMachine();
        var plugin = Plugin(machine);
        await plugin.CheckAsync();
        // When
        plugin.RequestInstall();
        // Then
        Assert.Equal(PluginPhase.Confirm, plugin.Phase);
        Assert.Empty(machine.Memory.Writes);
        Assert.Empty(machine.Enabled);
    }

    [Fact]
    public async Task Given_the_confirm_When_cancelled_Then_nothing_is_written()
    {
        // Given
        var machine = new FakeMachine();
        var plugin = Plugin(machine);
        await plugin.CheckAsync();
        plugin.RequestInstall();
        // When
        plugin.Dismiss();
        // Then
        Assert.Equal(PluginPhase.None, plugin.Phase);
        Assert.Empty(machine.Memory.Writes);
    }

    [Fact]
    public async Task Given_the_confirm_When_confirmed_Then_every_profile_gets_the_files_and_is_turned_on()
    {
        // Given
        var machine = new FakeMachine();
        var plugin = Plugin(machine);
        await plugin.CheckAsync();
        plugin.RequestInstall();
        // When
        await plugin.ConfirmAsync();
        // Then
        foreach (var p in machine.Profiles)
            foreach (var f in Package)
                Assert.Equal(f.Text, machine.Memory.Read(PluginPaths.File(p.Home, f.Name)));
        Assert.Equal(["default", "scribe"], machine.Enabled);
        Assert.Equal(PluginPhase.Done, plugin.Phase);
        Assert.Equal(PluginState.Current, plugin.State);
        Assert.False(plugin.RestartNeeded);
    }

    [Fact]
    public async Task Given_install_without_a_confirm_When_confirmed_Then_nothing_runs()
    {
        // Given
        var machine = new FakeMachine();
        var plugin = Plugin(machine);
        await plugin.CheckAsync();
        // When
        await plugin.ConfirmAsync();
        // Then
        Assert.Empty(machine.Memory.Writes);
        Assert.Equal(PluginPhase.None, plugin.Phase);
    }

    [Fact]
    public async Task Given_hermes_says_a_restart_is_needed_When_installed_Then_the_result_says_so()
    {
        // Given
        var machine = new FakeMachine();
        machine.NeedsRestart.Add("scribe");
        var plugin = Plugin(machine);
        await plugin.CheckAsync();
        plugin.RequestInstall();
        // When
        await plugin.ConfirmAsync();
        // Then
        Assert.True(plugin.RestartNeeded);
    }

    [Fact]
    public async Task Given_an_update_When_installed_Then_a_restart_is_needed_for_the_running_gateway_to_load_the_new_code()
    {
        // Given
        var machine = new FakeMachine();
        foreach (var p in machine.Profiles) machine.Install(p.Home, "0.1.0");
        var plugin = Plugin(machine);
        await plugin.CheckAsync();
        plugin.RequestInstall();
        // When
        await plugin.ConfirmAsync();
        // Then
        Assert.True(plugin.RestartNeeded);
        Assert.Equal("0.2.0", PluginManifest.Version(machine.Memory.Read(PluginPaths.File(machine.Profiles[0].Home, "plugin.yaml"))));
    }

    [Fact]
    public async Task Given_a_profile_already_current_When_the_rest_are_installed_Then_it_is_left_alone()
    {
        // Given
        var machine = new FakeMachine();
        machine.Install(machine.Profiles[0].Home, "0.2.0");
        var plugin = Plugin(machine);
        await plugin.CheckAsync();
        plugin.RequestInstall();
        // When
        await plugin.ConfirmAsync();
        // Then
        Assert.DoesNotContain(machine.Memory.Writes, w => w.StartsWith("/u/.hermes/plugins/", StringComparison.Ordinal));
        Assert.Equal(["scribe"], machine.Enabled);
    }

    [Fact]
    public async Task Given_one_profile_refuses_the_write_When_installed_Then_the_others_land_and_the_failure_is_named()
    {
        // Given
        var machine = new FakeMachine();
        machine.Memory.Fail = (op, path) => op == "write" && path.Contains("/profiles/scribe/", StringComparison.Ordinal) ? "Access denied" : null;
        var plugin = Plugin(machine);
        await plugin.CheckAsync();
        plugin.RequestInstall();
        // When
        await plugin.ConfirmAsync();
        // Then
        Assert.Equal(PluginPhase.Failed, plugin.Phase);
        Assert.Contains("scribe", plugin.Error);
        Assert.Contains("Access denied", plugin.Error);
        Assert.Equal(["default"], machine.Enabled);
    }

    [Fact]
    public async Task Given_a_restart_is_needed_When_it_is_requested_Then_it_asks_first_and_restarts_only_on_confirm()
    {
        // Given
        var machine = new FakeMachine();
        foreach (var p in machine.Profiles) machine.Install(p.Home, "0.1.0");
        var plugin = Plugin(machine);
        await plugin.CheckAsync();
        plugin.RequestInstall();
        await plugin.ConfirmAsync();
        // When
        plugin.RequestRestart();
        var asked = (plugin.Phase, machine.Restarts);
        await plugin.ConfirmRestartAsync();
        // Then
        Assert.Equal((PluginPhase.ConfirmRestart, 0), asked);
        Assert.Equal(1, machine.Restarts);
        Assert.False(plugin.RestartNeeded);
    }

    [Fact]
    public async Task Given_no_restart_is_needed_When_a_restart_is_requested_Then_nothing_is_asked()
    {
        // Given
        var machine = new FakeMachine();
        var plugin = Plugin(machine);
        await plugin.CheckAsync();
        plugin.RequestInstall();
        await plugin.ConfirmAsync();
        // When
        plugin.RequestRestart();
        // Then
        Assert.Equal(PluginPhase.Done, plugin.Phase);
    }

    [Fact]
    public async Task Given_a_windows_machine_When_installed_Then_paths_use_backslashes()
    {
        // Given
        var machine = new FakeMachine(@"C:\Users\u\AppData\Local\hermes");
        machine.Profiles.Clear();
        machine.Profiles.Add(new("default", @"C:\Users\u\AppData\Local\hermes"));
        var plugin = Plugin(machine);
        await plugin.CheckAsync();
        plugin.RequestInstall();
        // When
        await plugin.ConfirmAsync();
        // Then
        Assert.Contains(@"C:\Users\u\AppData\Local\hermes\plugins\mercury\rules.py", machine.Memory.Writes);
    }

    [Fact]
    public async Task Given_the_machine_is_not_connected_When_checked_Then_the_state_stays_unknown()
    {
        // Given
        var plugin = new MachinePlugin("h1", "Tower", () => null, "0.2.0", Package);
        // When
        await plugin.CheckAsync();
        // Then
        Assert.Equal(PluginState.Unknown, plugin.State);
        Assert.Null(PluginWording.MenuLabel(plugin));
    }

    [Fact]
    public async Task Given_the_confirm_When_its_plan_is_read_Then_it_lists_each_profile_to_change()
    {
        // Given
        var machine = new FakeMachine();
        machine.Install(machine.Profiles[0].Home, "0.1.0");
        var plugin = Plugin(machine);
        await plugin.CheckAsync();
        // When
        var plan = PluginWording.PlanLines(plugin);
        // Then
        Assert.Equal(["default: update v0.1.0 → v0.2.0", "scribe: install v0.2.0"], plan);
    }

    // ---- the machine menu row ----

    private static MachineMenuContext Ctx(PluginMenuItem? plugin, bool online = true) =>
        new("Tower", online, true, false, true, MachineVersionStatus.None, UpdateFlowState.Idle) { Plugin = plugin };

    [Fact]
    public void Given_an_install_label_When_the_menu_is_built_Then_the_plugin_row_is_offered()
    {
        // Given / When
        var items = MachineActions.Items(Ctx(new PluginMenuItem("Install Mercury plugin", true)));
        // Then
        var row = Assert.Single(items, i => i.Action == MachineAction.MercuryPlugin);
        Assert.Equal("Install Mercury plugin", row.Label);
        Assert.True(row.Enabled);
    }

    [Fact]
    public void Given_no_plugin_label_When_the_menu_is_built_Then_there_is_no_plugin_row()
    {
        // Given / When
        var items = MachineActions.Items(Ctx(null));
        // Then
        Assert.DoesNotContain(items, i => i.Action == MachineAction.MercuryPlugin);
    }

    [Fact]
    public void Given_the_machine_is_offline_When_the_menu_is_built_Then_the_plugin_row_is_disabled_with_why()
    {
        // Given / When
        var items = MachineActions.Items(Ctx(new PluginMenuItem("Install Mercury plugin", true), online: false));
        // Then
        var row = Assert.Single(items, i => i.Action == MachineAction.MercuryPlugin);
        Assert.False(row.Enabled);
        Assert.Contains("offline", row.Reason);
    }

    [Fact]
    public void Given_the_plugin_is_current_When_the_menu_is_built_Then_its_row_is_informational()
    {
        // Given / When
        var items = MachineActions.Items(Ctx(new PluginMenuItem("Mercury plugin v0.2.0", false)));
        // Then
        var row = Assert.Single(items, i => i.Action == MachineAction.MercuryPlugin);
        Assert.False(row.Enabled);
        Assert.Equal("Installed and up to date.", row.Reason);
    }

    [Fact]
    public void Given_the_machine_is_gated_When_the_menu_is_built_Then_new_chat_is_disabled_saying_the_plugin_is_needed()
    {
        // Given / When
        var items = MachineActions.Items(Ctx(new PluginMenuItem("Install Mercury plugin", true)) with { Gated = "Mercury needs its plugin on Tower." });
        // Then
        var row = Assert.Single(items, i => i.Action == MachineAction.NewChat);
        Assert.False(row.Enabled);
        Assert.Equal("Mercury needs its plugin on Tower.", row.Reason);
    }

    // ---- the gate: turned-off agents, what each agent misses, whether the machine is usable ----

    [Fact]
    public async Task Given_an_agent_with_the_plugin_turned_off_When_checked_Then_the_machine_needs_it_turned_on()
    {
        // Given
        var machine = new FakeMachine();
        foreach (var p in machine.Profiles) machine.Install(p.Home, "0.2.0");
        machine.Off.Add("scribe");
        var plugin = Plugin(machine);
        // When
        await plugin.CheckAsync();
        // Then
        Assert.Equal(PluginState.TurnedOff, plugin.State);
        Assert.Equal("Turn on Mercury plugin", PluginWording.MenuLabel(plugin));
        Assert.Equal("Turn on", PluginWording.Action(plugin));
        Assert.Equal(["scribe: turn on"], PluginWording.PlanLines(plugin));
        Assert.Equal(PluginGate.Blocked, plugin.Gate);
    }

    [Fact]
    public async Task Given_a_turned_off_agent_When_confirmed_Then_it_is_turned_on_without_writing_any_file()
    {
        // Given
        var machine = new FakeMachine();
        foreach (var p in machine.Profiles) machine.Install(p.Home, "0.2.0");
        machine.Off.Add("scribe");
        var plugin = Plugin(machine);
        await plugin.CheckAsync();
        var writesBefore = machine.Memory.Writes.Count;
        plugin.RequestInstall();
        // When
        await plugin.ConfirmAsync();
        // Then
        Assert.Equal(writesBefore, machine.Memory.Writes.Count);
        Assert.Equal(["scribe"], machine.Enabled);
        Assert.Equal(PluginState.Current, plugin.State);
        Assert.Equal(PluginGate.Open, plugin.Gate);
        Assert.False(plugin.RestartNeeded);
    }

    [Fact]
    public async Task Given_agents_with_different_gaps_When_their_gaps_are_worded_Then_each_says_what_is_missing()
    {
        // Given
        var machine = new FakeMachine();
        machine.Profiles.Add(new("helper", "/u/.hermes/profiles/helper"));
        machine.Install(machine.Profiles[0].Home, "0.1.0");
        machine.Install(machine.Profiles[2].Home, "0.2.0");
        machine.Off.Add("helper");
        var plugin = Plugin(machine);
        // When
        await plugin.CheckAsync();
        // Then
        Assert.Equal(["default=v0.1.0 → v0.2.0", "scribe=not installed", "helper=turned off"], plugin.Copies.Select(c => $"{c.Profile}={PluginWording.GapText(c, plugin.Bundled)}"));
        Assert.Equal("Update", PluginWording.Action(plugin));
        Assert.Equal(PluginState.Outdated, plugin.State);
    }

    [Fact]
    public async Task Given_only_missing_agents_beside_current_ones_When_worded_Then_the_action_is_install()
    {
        // Given
        var machine = new FakeMachine();
        machine.Install(machine.Profiles[0].Home, "0.2.0");
        var plugin = Plugin(machine);
        // When
        await plugin.CheckAsync();
        // Then
        Assert.Equal("Install", PluginWording.Action(plugin));
        Assert.Equal("Install Mercury plugin", PluginWording.MenuLabel(plugin));
    }

    [Fact]
    public async Task Given_the_switch_state_cannot_be_read_When_checked_Then_the_check_failed_and_the_machine_is_gated()
    {
        // Given
        var machine = new FakeMachine { OnFails = "no answer" };
        foreach (var p in machine.Profiles) machine.Install(p.Home, "0.2.0");
        var plugin = Plugin(machine);
        // When
        await plugin.CheckAsync();
        // Then
        Assert.Equal(PluginState.Failed, plugin.State);
        Assert.Contains("no answer", plugin.Error);
        Assert.Equal(PluginGate.Blocked, plugin.Gate);
    }

    [Fact]
    public void Given_a_machine_that_is_not_connected_When_its_gate_is_read_Then_it_is_open()
    {
        // Given / When
        var plugin = new MachinePlugin("h1", "Tower", () => null, "0.2.0", Package, connected: () => false);
        // Then
        Assert.Equal(PluginGate.Open, plugin.Gate);
    }

    [Fact]
    public async Task Given_a_machine_whose_agent_list_times_out_When_checked_Then_the_check_fails_instead_of_staying_checking()
    {
        // Given
        var machine = new FakeMachine { ListHook = _ => throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout") };
        var plugin = Plugin(machine);
        plugin.SlowRetryDelay = TimeSpan.Zero;

        // When
        await plugin.CheckAsync();

        // Then
        Assert.Equal(PluginState.Failed, plugin.State);
        Assert.Contains("Tower", plugin.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Given_a_machine_that_never_answers_When_checked_Then_the_check_fails_at_its_deadline()
    {
        // Given
        var machine = new FakeMachine { ListHook = ct => Task.Delay(Timeout.Infinite, ct) };
        var plugin = Plugin(machine);
        plugin.CheckTimeout = TimeSpan.FromMilliseconds(50);
        plugin.SlowRetryDelay = TimeSpan.Zero;

        // When
        await plugin.CheckAsync().WaitAsync(TimeSpan.FromSeconds(5));

        // Then
        Assert.Equal(PluginState.Failed, plugin.State);
        Assert.Contains("didn't answer", plugin.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Given_a_check_the_caller_cancels_When_it_stops_Then_the_cancel_reaches_the_caller()
    {
        // Given
        using var cancel = new CancellationTokenSource();
        var machine = new FakeMachine { ListHook = ct => { cancel.Cancel(); ct.ThrowIfCancellationRequested(); return Task.CompletedTask; } };
        var plugin = Plugin(machine);

        // When
        var thrown = await Record.ExceptionAsync(() => plugin.CheckAsync(cancel.Token));

        // Then
        Assert.IsAssignableFrom<OperationCanceledException>(thrown);
        Assert.NotEqual(PluginState.Failed, plugin.State);
    }

    [Fact]
    public void Given_a_connected_machine_not_checked_yet_When_its_gate_is_read_Then_it_is_checking()
    {
        // Given / When
        var plugin = new MachinePlugin("h1", "Tower", () => new FakeMachine(), "0.2.0", Package, connected: () => true);
        // Then
        Assert.Equal(PluginGate.Checking, plugin.Gate);
    }

    [Fact]
    public async Task Given_a_current_machine_When_checked_again_Then_its_gate_stays_open_while_the_check_runs()
    {
        // Given
        var machine = new FakeMachine();
        foreach (var p in machine.Profiles) machine.Install(p.Home, "0.2.0");
        var plugin = Plugin(machine);
        await plugin.CheckAsync();
        var gates = new List<PluginGate>();
        plugin.Changed += () => gates.Add(plugin.Gate);
        // When
        await plugin.CheckAsync();
        // Then
        Assert.All(gates, g => Assert.Equal(PluginGate.Open, g));
    }

    [Fact]
    public async Task Given_every_agent_lists_the_plugin_in_its_config_When_checked_Then_Hermes_is_not_asked_and_it_is_current()
    {
        // Given
        var machine = new FakeMachine();
        foreach (var p in machine.Profiles)
        {
            machine.Install(p.Home, "0.2.0");
            await machine.Memory.WriteTextAsync(p.Home + "/config.yaml", "plugins:\n  enabled:\n    - mercury\n", default);
        }
        var plugin = new MachinePlugin("h1", "Tower", () => machine, "0.2.0", Package, connected: () => true);

        // When
        await plugin.CheckAsync();

        // Then
        Assert.Equal(PluginState.Current, plugin.State);
        Assert.Equal(0, machine.IsOnCalls);
    }

    [Fact]
    public async Task Given_an_agent_whose_config_leaves_the_plugin_out_When_checked_Then_it_is_turned_off_without_asking_Hermes()
    {
        // Given
        var machine = new FakeMachine();
        foreach (var p in machine.Profiles) machine.Install(p.Home, "0.2.0");
        await machine.Memory.WriteTextAsync("/u/.hermes/config.yaml", "plugins:\n  enabled:\n    - mercury\n", default);
        await machine.Memory.WriteTextAsync("/u/.hermes/profiles/scribe/config.yaml", "plugins:\n  enabled:\n    - google\n", default);
        var plugin = new MachinePlugin("h1", "Tower", () => machine, "0.2.0", Package, connected: () => true);

        // When
        await plugin.CheckAsync();

        // Then
        Assert.Equal(PluginState.TurnedOff, plugin.State);
        Assert.Equal(0, machine.IsOnCalls);
    }

    [Fact]
    public async Task Given_an_agent_whose_config_cannot_be_read_with_certainty_When_checked_Then_only_that_agent_is_asked()
    {
        // Given
        var machine = new FakeMachine();
        foreach (var p in machine.Profiles) machine.Install(p.Home, "0.2.0");
        await machine.Memory.WriteTextAsync("/u/.hermes/config.yaml", "plugins:\n  enabled:\n    - mercury\n", default);
        var plugin = new MachinePlugin("h1", "Tower", () => machine, "0.2.0", Package, connected: () => true);

        // When
        await plugin.CheckAsync();

        // Then
        Assert.Equal(PluginState.Current, plugin.State);
        Assert.Equal(1, machine.IsOnCalls);
    }

    [Fact]
    public async Task Given_an_agent_whose_config_file_fails_to_read_When_checked_Then_only_that_agent_is_asked_Hermes()
    {
        // Given
        var machine = new FakeMachine();
        foreach (var p in machine.Profiles)
        {
            machine.Install(p.Home, "0.2.0");
            await machine.Memory.WriteTextAsync(p.Home + "/config.yaml", "plugins:\n  enabled:\n    - mercury\n", default);
        }
        machine.Memory.Fail = (op, path) => op == "read" && path.EndsWith("scribe/config.yaml", StringComparison.Ordinal) ? "unreadable" : null;
        var plugin = new MachinePlugin("h1", "Tower", () => machine, "0.2.0", Package, connected: () => true);

        // When
        await plugin.CheckAsync();

        // Then
        Assert.Equal(PluginState.Current, plugin.State);
        Assert.Equal(1, machine.IsOnCalls);
    }

    [Fact]
    public async Task Given_no_agent_has_the_plugin_When_checked_Then_neither_config_nor_Hermes_decide_anything()
    {
        // Given
        var machine = new FakeMachine();

        // When
        var plugin = new MachinePlugin("h1", "Tower", () => machine, "0.2.0", Package, connected: () => true);
        await plugin.CheckAsync();

        // Then
        Assert.Equal(PluginState.NotInstalled, plugin.State);
        Assert.Equal(0, machine.IsOnCalls);
    }

    [Fact]
    public async Task Given_a_machine_that_was_not_ready_When_forgotten_on_a_new_connection_Then_it_is_checking_again_until_read()
    {
        // Given
        var machine = new FakeMachine();
        machine.Install("/u/.hermes", "0.1.0");
        var plugin = new MachinePlugin("h1", "Tower", () => machine, "0.2.0", Package, connected: () => true);
        await plugin.CheckAsync();

        // When
        plugin.Forget();

        // Then
        Assert.Equal(PluginGate.Checking, plugin.Gate);
        Assert.Equal(PluginState.Unknown, plugin.State);
        Assert.Empty(plugin.Copies);
    }

    [Fact]
    public async Task Given_a_ready_machine_When_its_connection_comes_back_after_a_sleep_Then_it_stays_open_while_it_is_read_again()
    {
        // Given
        var machine = new FakeMachine();
        foreach (var p in machine.Profiles) machine.Install(p.Home, "0.2.0");
        var plugin = new MachinePlugin("h1", "Tower", () => machine, "0.2.0", Package, connected: () => true);
        await plugin.CheckAsync();

        // When
        plugin.Forget();

        // Then
        Assert.Equal((PluginGate.Open, PluginState.Current), (plugin.Gate, plugin.State));
        Assert.Equal(2, plugin.Copies.Count);
    }

    [Fact]
    public async Task Given_a_ready_machine_whose_plugin_went_away_during_a_sleep_When_read_again_Then_it_is_gated()
    {
        // Given
        var machine = new FakeMachine();
        foreach (var p in machine.Profiles) machine.Install(p.Home, "0.2.0");
        var plugin = new MachinePlugin("h1", "Tower", () => machine, "0.2.0", Package, connected: () => true);
        await plugin.CheckAsync();
        plugin.Forget();
        machine.Install("/u/.hermes", "0.1.0");

        // When
        await plugin.CheckAsync();

        // Then
        Assert.Equal((PluginGate.Blocked, PluginState.Outdated), (plugin.Gate, plugin.State));
    }

    [Fact]
    public void Given_a_machine_remembered_as_ready_When_Mercury_starts_Then_it_is_open_before_its_first_read()
    {
        // Given
        var machine = new FakeMachine();
        var plugin = new MachinePlugin("h1", "Tower", () => machine, "0.2.0", Package, connected: () => true);

        // When
        plugin.Remember(ready: true);

        // Then
        Assert.Equal(PluginGate.Open, plugin.Gate);
    }

    [Fact]
    public void Given_a_machine_not_remembered_as_ready_When_Mercury_starts_Then_it_is_checking_until_read()
    {
        // Given
        var machine = new FakeMachine();
        var plugin = new MachinePlugin("h1", "Tower", () => machine, "0.2.0", Package, connected: () => true);

        // When
        plugin.Remember(ready: false);

        // Then
        Assert.Equal(PluginGate.Checking, plugin.Gate);
    }

    [Fact]
    public async Task Given_a_machine_remembered_as_ready_When_its_first_read_finds_it_out_of_date_Then_it_is_gated()
    {
        // Given
        var machine = new FakeMachine();
        machine.Install("/u/.hermes", "0.1.0");
        var plugin = new MachinePlugin("h1", "Tower", () => machine, "0.2.0", Package, connected: () => true);
        plugin.Remember(ready: true);

        // When
        await plugin.CheckAsync();

        // Then
        Assert.Equal(PluginGate.Blocked, plugin.Gate);
    }

    [Fact]
    public async Task Given_a_machine_already_read_When_told_it_was_ready_Then_the_read_answer_wins()
    {
        // Given
        var machine = new FakeMachine();
        machine.Install("/u/.hermes", "0.1.0");
        var plugin = new MachinePlugin("h1", "Tower", () => machine, "0.2.0", Package, connected: () => true);
        await plugin.CheckAsync();

        // When
        plugin.Remember(ready: true);

        // Then
        Assert.Equal(PluginGate.Blocked, plugin.Gate);
    }

    [Fact]
    public async Task Given_a_gated_machine_When_installing_Then_it_stays_gated_until_the_check_after_the_install()
    {
        // Given
        var machine = new FakeMachine();
        var plugin = Plugin(machine);
        await plugin.CheckAsync();
        plugin.RequestInstall();
        var gates = new List<(PluginState, PluginGate)>();
        plugin.Changed += () => gates.Add((plugin.State, plugin.Gate));
        // When
        await plugin.ConfirmAsync();
        // Then
        Assert.Contains(gates, g => g.Item1 == PluginState.Checking);
        Assert.All(gates.Where(g => g.Item1 != PluginState.Current), g => Assert.Equal(PluginGate.Blocked, g.Item2));
        Assert.Equal(PluginGate.Open, plugin.Gate);
    }

    [Fact]
    public void Given_a_machine_When_its_gate_title_is_made_Then_it_names_the_machine()
    {
        // Given / When / Then
        Assert.Equal("Mercury needs its plugin on Tower", PluginWording.GateTitle("Tower"));
    }

    private static async Task<MachinePlugin> InstalledNeedingRestartAsync(FakeMachine machine)
    {
        foreach (var p in machine.Profiles) machine.Install(p.Home, "0.1.0");
        var plugin = Plugin(machine);
        plugin.RestartPoll = TimeSpan.Zero;
        plugin.RestartMaxPolls = 3;
        plugin.RestartMaxBackPolls = 3;
        await plugin.CheckAsync();
        plugin.RequestInstall();
        await plugin.ConfirmAsync();
        return plugin;
    }

    [Fact]
    public async Task Given_a_service_When_an_update_needs_a_restart_Then_a_restart_is_ready_to_ask()
    {
        // Given
        var machine = new FakeMachine { Gateway = new GatewayFacts { Supervision = GatewaySupervision.Installed } };
        // When
        var plugin = await InstalledNeedingRestartAsync(machine);
        // Then
        Assert.True(plugin.RestartNeeded);
        Assert.Equal(RestartPlan.Ready, plugin.RestartPlan);
    }

    [Fact]
    public async Task Given_no_service_When_an_update_needs_a_restart_Then_the_install_holds_the_restart_and_asking_does_nothing()
    {
        // Given
        var machine = new FakeMachine { Gateway = new GatewayFacts { Supervision = GatewaySupervision.None } };
        var plugin = await InstalledNeedingRestartAsync(machine);
        // When
        plugin.RequestRestart();
        var asked = plugin.Phase;
        await plugin.ConfirmRestartAsync();
        // Then
        Assert.Equal(PluginPhase.Done, asked);
        Assert.Equal(RestartPlan.NeedsService, plugin.RestartPlan);
        Assert.Equal(PluginPhase.Done, plugin.Phase);
        Assert.True(plugin.RestartNeeded);
        Assert.Equal(0, machine.Restarts);
    }

    [Fact]
    public async Task Given_an_unreadable_supervisor_When_an_update_needs_a_restart_Then_the_restart_is_held_for_the_person()
    {
        // Given
        var machine = new FakeMachine { Gateway = new GatewayFacts { Supervision = GatewaySupervision.Unknown } };
        var plugin = await InstalledNeedingRestartAsync(machine);
        // When
        plugin.RequestRestart();
        var asked = plugin.Phase;
        await plugin.ConfirmRestartAsync();
        // Then
        Assert.Equal(PluginPhase.Done, asked);
        Assert.Equal(RestartPlan.Unknown, plugin.RestartPlan);
        Assert.Equal(0, machine.Restarts);
    }

    [Fact]
    public async Task Given_the_gateway_cannot_be_read_When_an_update_needs_a_restart_Then_the_plan_is_unknown_and_nothing_restarts()
    {
        // Given
        var machine = new FakeMachine { GatewayFails = "no answer" };
        // When
        var plugin = await InstalledNeedingRestartAsync(machine);
        plugin.RequestRestart();
        await plugin.ConfirmRestartAsync();
        // Then
        Assert.Equal(RestartPlan.Unknown, plugin.RestartPlan);
        Assert.Equal(0, machine.Restarts);
    }

    [Fact]
    public async Task Given_no_restart_is_needed_When_an_update_finishes_Then_the_gateway_is_not_read()
    {
        // Given
        var machine = new FakeMachine();
        // When
        var plugin = Plugin(machine);
        await plugin.CheckAsync();
        plugin.RequestInstall();
        await plugin.ConfirmAsync();
        // Then
        Assert.Equal(RestartPlan.Unread, plugin.RestartPlan);
        Assert.Equal(0, machine.Reads);
    }

    [Fact]
    public async Task Given_the_service_was_removed_since_the_install_When_the_restart_is_confirmed_Then_it_is_held_back()
    {
        // Given
        var machine = new FakeMachine();
        var plugin = await InstalledNeedingRestartAsync(machine);
        plugin.RequestRestart();
        machine.Gateway = new GatewayFacts { Supervision = GatewaySupervision.None };
        // When
        await plugin.ConfirmRestartAsync();
        // Then
        Assert.Equal(0, machine.Restarts);
        Assert.Equal(RestartPlan.NeedsService, plugin.RestartPlan);
        Assert.Equal(PluginPhase.Done, plugin.Phase);
        Assert.True(plugin.RestartNeeded);
        Assert.Null(plugin.RestartNote);
    }

    [Fact]
    public async Task Given_a_running_chat_When_the_restart_is_confirmed_Then_it_waits_for_the_chat_and_then_restarts()
    {
        // Given
        var machine = new FakeMachine();
        var plugin = await InstalledNeedingRestartAsync(machine);
        plugin.RequestRestart();
        machine.Later.Enqueue(new GatewayFacts { Busy = true, ActiveAgents = 1 });
        machine.Later.Enqueue(new GatewayFacts());
        var said = new List<string?>();
        plugin.Changed += () => said.Add(plugin.Progress);
        // When
        await plugin.ConfirmRestartAsync();
        // Then
        Assert.Equal(1, machine.Restarts);
        Assert.Contains("Waiting for 1 running chat to finish…", said);
        Assert.False(plugin.RestartNeeded);
        Assert.Equal(PluginPhase.Done, plugin.Phase);
        Assert.Null(plugin.Progress);
    }

    [Fact]
    public async Task Given_a_restart_is_owed_When_the_gateway_was_restarted_elsewhere_Then_none_is_owed_any_more()
    {
        // Given
        var machine = new FakeMachine();
        var plugin = await InstalledNeedingRestartAsync(machine);
        var changes = 0;
        plugin.Changed += () => changes++;
        // When
        plugin.MarkRestarted();
        // Then
        Assert.False(plugin.RestartNeeded);
        Assert.Equal(RestartPlan.Unread, plugin.RestartPlan);
        Assert.Null(plugin.RestartNote);
        Assert.True(changes > 0);
    }

    [Fact]
    public async Task Given_no_restart_is_owed_When_the_gateway_was_restarted_elsewhere_Then_nothing_changes()
    {
        // Given
        var plugin = Plugin(new FakeMachine());
        var changes = 0;
        plugin.Changed += () => changes++;
        // When
        plugin.MarkRestarted();
        await Task.CompletedTask;
        // Then
        Assert.Equal(0, changes);
    }

    [Fact]
    public async Task Given_the_gateway_cannot_be_read_When_the_restart_is_confirmed_Then_it_fails_with_the_reason_and_nothing_restarts()
    {
        // Given
        var machine = new FakeMachine();
        var plugin = await InstalledNeedingRestartAsync(machine);
        plugin.RequestRestart();
        machine.GatewayFails = "no answer";
        // When
        await plugin.ConfirmRestartAsync();
        // Then
        Assert.Equal(PluginPhase.Failed, plugin.Phase);
        Assert.Equal("Couldn't restart the gateway on Tower: no answer", plugin.Error);
        Assert.Equal(0, machine.Restarts);
    }

    [Fact]
    public async Task Given_a_chat_that_never_ends_When_the_restart_is_confirmed_Then_nothing_restarts_and_it_says_so()
    {
        // Given
        var machine = new FakeMachine();
        var plugin = await InstalledNeedingRestartAsync(machine);
        plugin.RequestRestart();
        machine.Gateway = new GatewayFacts { Busy = true, ActiveAgents = 1 };
        // When
        await plugin.ConfirmRestartAsync();
        // Then
        Assert.Equal(0, machine.Restarts);
        Assert.True(plugin.RestartNeeded);
        Assert.Equal(PluginPhase.Done, plugin.Phase);
        Assert.Equal(PluginWording.StillBusy("Tower"), plugin.RestartNote);
        Assert.Equal(1 + 1 + 3, machine.Reads);
    }

    [Theory]
    [InlineData("windows", "schtasks /Run /TN Hermes_Gateway")]
    [InlineData("launchd", "hermes gateway start")]
    [InlineData("systemd", "hermes gateway start")]
    [InlineData(null, "hermes gateway start")]
    public async Task Given_a_gateway_that_never_comes_back_When_the_restart_is_confirmed_Then_it_fails_naming_the_machine_and_the_fix(string? kind, string command)
    {
        // Given
        var machine = new FakeMachine { Gateway = new GatewayFacts { ServiceKind = kind, GatewayPid = 7 } };
        var plugin = await InstalledNeedingRestartAsync(machine);
        plugin.RequestRestart();
        // When
        await plugin.ConfirmRestartAsync();
        // Then
        Assert.Equal(1, machine.Restarts);
        Assert.Equal(1 + 1 + 3, machine.Reads);
        Assert.Equal(PluginPhase.Failed, plugin.Phase);
        Assert.True(plugin.RestartNeeded);
        Assert.Contains("Tower", plugin.Error);
        Assert.EndsWith(command, plugin.Error);
        Assert.Null(plugin.Progress);
    }

    [Fact]
    public async Task Given_a_new_gateway_after_the_restart_When_the_restart_is_confirmed_Then_it_is_done()
    {
        // Given
        var machine = new FakeMachine { Gateway = new GatewayFacts { GatewayPid = 7 } };
        var plugin = await InstalledNeedingRestartAsync(machine);
        plugin.RequestRestart();
        machine.OnRestart = () => machine.Gateway = new GatewayFacts { GatewayPid = 8 };
        // When
        await plugin.ConfirmRestartAsync();
        // Then
        Assert.Equal(PluginPhase.Done, plugin.Phase);
        Assert.False(plugin.RestartNeeded);
        Assert.Null(plugin.Error);
    }

    [Fact]
    public void Given_each_restart_outcome_When_worded_Then_only_a_finished_restart_has_no_note_and_not_back_names_the_fix()
    {
        // Given / When / Then
        Assert.Null(PluginWording.OutcomeNote(RestartOutcome.Restarted, "Tower", "windows"));
        Assert.Equal(PluginWording.NotBack("Tower", "windows"), PluginWording.OutcomeNote(RestartOutcome.NotBack, "Tower", "windows"));
        Assert.Equal(PluginWording.NeedsService("Tower"), PluginWording.OutcomeNote(RestartOutcome.NoService, "Tower", null));
        Assert.Equal(PluginWording.UnknownService("Tower"), PluginWording.OutcomeNote(RestartOutcome.ServiceUnknown, "Tower", null));
        Assert.Equal(PluginWording.StillBusy("Tower"), PluginWording.OutcomeNote(RestartOutcome.StillBusy, "Tower", null));
    }

    [Fact]
    public void Given_the_not_back_words_When_read_Then_windows_gets_the_scheduled_task_and_others_the_hermes_command()
    {
        // Given / When / Then
        Assert.Equal("Tower's gateway was asked to restart but no new one came up, so the machine isn't answering. On Tower, run: schtasks /Run /TN Hermes_Gateway",
            PluginWording.NotBack("Tower", "Windows"));
        Assert.EndsWith("hermes gateway start", PluginWording.NotBack("Tower", "launchd"));
    }

    [Fact]
    public void Given_the_restart_words_When_read_Then_they_say_it_waits_and_name_the_fix_for_no_service()
    {
        // Given / When / Then
        Assert.Equal("Waits for running chats to finish first.", PluginWording.RestartBody);
        Assert.Contains("hermes gateway install", PluginWording.NeedsService("Tower"));
        Assert.Contains("hermes gateway start", PluginWording.NeedsService("Tower"));
        Assert.Contains("Tower", PluginWording.UnknownService("Tower"));
        Assert.Contains("hermes gateway restart", PluginWording.UnknownService("Tower"));
    }

    // ---- a slow machine is retried, not failed ----

    private static (FakeMachine Machine, MachinePlugin Plugin, Func<int> Lists) SlowFor(int slowTries, FakeMachine? machine = null)
    {
        machine ??= new FakeMachine();
        machine.Install("/u/.hermes", "0.2.0");
        machine.Install("/u/.hermes/profiles/scribe", "0.2.0");
        var lists = 0;
        machine.ListHook = ct => ++lists <= slowTries ? Task.Delay(Timeout.Infinite, ct) : Task.CompletedTask;
        var plugin = Plugin(machine);
        plugin.CheckTimeout = TimeSpan.FromMilliseconds(40);
        plugin.SlowRetryDelay = TimeSpan.Zero;
        return (machine, plugin, () => lists);
    }

    [Fact]
    public async Task Given_a_machine_that_answers_on_its_second_try_When_checked_Then_the_plugin_is_current_with_no_error()
    {
        // Given
        var (_, plugin, lists) = SlowFor(1);

        // When
        await plugin.CheckAsync().WaitAsync(TimeSpan.FromSeconds(5));

        // Then
        Assert.Equal((PluginState.Current, PluginGate.Open, null, false, 2), (plugin.State, plugin.Gate, plugin.Error, plugin.Slow, lists()));
    }

    [Fact]
    public async Task Given_a_first_check_that_is_slow_When_it_tries_again_Then_the_machine_shows_as_still_checking_and_never_blocked()
    {
        // Given
        var (_, plugin, _) = SlowFor(1);
        var seen = new List<(PluginState State, PluginGate Gate, bool Slow, string? Error)>();
        plugin.Changed += () => seen.Add((plugin.State, plugin.Gate, plugin.Slow, plugin.Error));

        // When
        await plugin.CheckAsync().WaitAsync(TimeSpan.FromSeconds(5));

        // Then
        Assert.Contains((PluginState.Checking, PluginGate.Checking, true, (string?)null), seen);
        Assert.DoesNotContain(seen, s => s.State == PluginState.Failed);
        Assert.DoesNotContain(seen, s => s.Gate == PluginGate.Blocked);
    }

    [Fact]
    public async Task Given_a_ready_machine_whose_recheck_is_slow_When_it_tries_again_Then_the_machine_stays_open_throughout()
    {
        // Given
        var (machine, plugin, _) = SlowFor(0);
        await plugin.CheckAsync();
        var lists = 0;
        machine.ListHook = ct => ++lists <= 2 ? Task.Delay(Timeout.Infinite, ct) : Task.CompletedTask;
        var seen = new List<(PluginState State, PluginGate Gate, bool Slow)>();
        plugin.Changed += () => seen.Add((plugin.State, plugin.Gate, plugin.Slow));

        // When
        await plugin.CheckAsync().WaitAsync(TimeSpan.FromSeconds(5));

        // Then
        Assert.Contains((PluginState.Current, PluginGate.Open, true), seen);
        Assert.All(seen, s => Assert.Equal(PluginGate.Open, s.Gate));
        Assert.Equal((PluginState.Current, false), (plugin.State, plugin.Slow));
    }

    [Fact]
    public async Task Given_a_machine_that_never_answers_When_checked_Then_it_fails_only_after_every_try_and_says_how_long_it_waited()
    {
        // Given
        var (_, plugin, lists) = SlowFor(int.MaxValue);

        // When
        await plugin.CheckAsync().WaitAsync(TimeSpan.FromSeconds(5));

        // Then
        Assert.Equal((PluginState.Failed, PluginGate.Blocked, false, plugin.SlowTries), (plugin.State, plugin.Gate, plugin.Slow, lists()));
        Assert.Contains($"{plugin.SlowTries} tries", plugin.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Given_an_agent_call_that_times_out_on_the_machine_When_checked_Then_it_is_treated_as_slow_and_tried_again()
    {
        // Given
        var machine = new FakeMachine();
        machine.Install("/u/.hermes", "0.2.0");
        machine.Install("/u/.hermes/profiles/scribe", "0.2.0");
        var calls = 0;
        machine.OnHook = (_, _) => ++calls == 1 ? throw new GatewayRpcException("plugins.manage", null, "request_timeout") : Task.CompletedTask;
        var plugin = Plugin(machine);
        plugin.SlowRetryDelay = TimeSpan.Zero;

        // When
        await plugin.CheckAsync().WaitAsync(TimeSpan.FromSeconds(5));

        // Then
        Assert.Equal((PluginState.Current, (string?)null), (plugin.State, plugin.Error));
    }

    [Fact]
    public async Task Given_a_connection_that_drops_a_request_as_cancelled_once_When_checked_Then_it_is_tried_again_and_succeeds()
    {
        // Given
        var machine = new FakeMachine();
        machine.Install("/u/.hermes", "0.2.0");
        machine.Install("/u/.hermes/profiles/scribe", "0.2.0");
        var lists = 0;
        machine.ListHook = _ => ++lists == 1 ? throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout") : Task.CompletedTask;
        var plugin = Plugin(machine);
        plugin.SlowRetryDelay = TimeSpan.Zero;

        // When
        await plugin.CheckAsync().WaitAsync(TimeSpan.FromSeconds(5));

        // Then
        Assert.Equal((PluginState.Current, 2), (plugin.State, lists));
    }

    [Fact]
    public async Task Given_a_real_error_When_checked_Then_it_fails_at_once_without_retrying()
    {
        // Given
        var machine = new FakeMachine { ListFails = "no such folder" };
        var lists = 0;
        machine.ListHook = _ => { lists++; return Task.CompletedTask; };
        var plugin = Plugin(machine);
        plugin.SlowRetryDelay = TimeSpan.Zero;

        // When
        await plugin.CheckAsync();

        // Then
        Assert.Equal((PluginState.Failed, 1), (plugin.State, lists));
    }

    [Fact]
    public async Task Given_several_agents_When_checked_Then_their_plugin_switches_are_asked_one_at_a_time()
    {
        // Given
        var machine = new FakeMachine();
        machine.Profiles.Clear();
        for (var i = 0; i < 6; i++) { machine.Profiles.Add(new($"p{i}", $"/u/p{i}")); machine.Install($"/u/p{i}", "0.2.0"); }
        var now = 0;
        var peak = 0;
        machine.OnHook = async (_, ct) =>
        {
            var n = Interlocked.Increment(ref now);
            lock (machine) peak = Math.Max(peak, n);
            await Task.Delay(10, ct);
            Interlocked.Decrement(ref now);
        };
        var plugin = Plugin(machine);

        // When
        await plugin.CheckAsync().WaitAsync(TimeSpan.FromSeconds(5));

        // Then
        Assert.Equal((PluginState.Current, 1), (plugin.State, peak));
    }

    [Fact]
    public async Task Given_a_try_that_ran_out_of_time_partway_When_it_tries_again_Then_agents_already_answered_are_not_asked_again()
    {
        // Given
        var machine = new FakeMachine();
        machine.Profiles.Clear();
        for (var i = 0; i < 4; i++) { machine.Profiles.Add(new($"p{i}", $"/u/p{i}")); machine.Install($"/u/p{i}", "0.2.0"); }
        var asked = new List<string>();
        var hung = false;
        machine.OnHook = async (profile, ct) =>
        {
            lock (asked) asked.Add(profile);
            if (profile == "p2" && !hung) { hung = true; await Task.Delay(Timeout.Infinite, ct); }
        };
        var plugin = Plugin(machine);
        plugin.CheckTimeout = TimeSpan.FromMilliseconds(200);
        plugin.SlowRetryDelay = TimeSpan.Zero;

        // When
        await plugin.CheckAsync().WaitAsync(TimeSpan.FromSeconds(5));

        // Then
        Assert.Equal(PluginState.Current, plugin.State);
        Assert.Equal(["p0", "p1", "p2", "p2", "p3"], asked);
    }

    [Fact]
    public async Task Given_a_new_check_When_it_starts_Then_answers_from_the_last_check_are_not_reused()
    {
        // Given
        var machine = new FakeMachine();
        machine.Install("/u/.hermes", "0.2.0");
        machine.Install("/u/.hermes/profiles/scribe", "0.2.0");
        var plugin = Plugin(machine);
        await plugin.CheckAsync();
        machine.Off.Add("scribe");

        // When
        await plugin.CheckAsync();

        // Then
        Assert.Equal(PluginState.TurnedOff, plugin.State);
    }

    [Fact]
    public async Task Given_a_slow_try_When_it_ends_Then_the_check_reports_how_far_it_got()
    {
        // Given
        var (_, plugin, _) = SlowFor(1);
        var notes = new List<string>();
        plugin.Note += notes.Add;

        // When
        await plugin.CheckAsync().WaitAsync(TimeSpan.FromSeconds(5));

        // Then
        Assert.Contains(notes, n => n.StartsWith("check try 1 slow", StringComparison.Ordinal));
        Assert.Contains(notes, n => n.StartsWith("check try 2 done", StringComparison.Ordinal));
    }
}
