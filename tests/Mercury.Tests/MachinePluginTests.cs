using Mercury.Core.Gateway;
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
        public int Restarts { get; private set; }

        public Task<IReadOnlyList<PluginProfile>> ProfilesAsync(CancellationToken ct) =>
            ListFails is { } why ? throw new MachineFilesException(why) : Task.FromResult<IReadOnlyList<PluginProfile>>(Profiles);

        public Task<bool> EnableAsync(string profile, CancellationToken ct)
        {
            Enabled.Add(profile);
            return Task.FromResult(NeedsRestart.Contains(profile));
        }

        public Task RestartAsync(CancellationToken ct)
        {
            Restarts++;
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
}
