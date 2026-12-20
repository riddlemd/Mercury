using Mercury.Core.Gateway;
using Mercury.Core.Settings;
using Mercury.Core.Updates;

namespace Mercury.Tests;

public class MachineActionsTests
{
    private static readonly MachineVersionStatus UpToDate = new(VersionState.UpToDate, "1.0.7");
    private static readonly MachineVersionStatus Behind = new(VersionState.Available, "1.0.4", "1.0.7", 12);

    private static MachineMenuContext Ctx(MachineVersionStatus? version = null, UpdateFlowState? flow = null, bool online = true, bool canNudge = true,
        bool connecting = false, bool hasAgent = true, string label = "Gpubox") =>
        new(label, online, canNudge, connecting, hasAgent, version ?? UpToDate, flow ?? UpdateFlowState.Idle);

    private static MachineMenuItem? Find(MachineMenuContext c, MachineAction a) => MachineActions.Items(c).SingleOrDefault(i => i.Action == a);

    private static IEnumerable<MachineAction> Actions(MachineMenuContext c) => MachineActions.Items(c).Select(i => i.Action);

    private static UpdateCheck Check(bool canApply, string? command = null) =>
        new("git", "1.0.4", true, 3, true, canApply, "stable", "main", "1.0.7", null, null, false, command, null);

    [Fact]
    public void Given_an_online_machine_with_an_update_waiting_When_building_the_menu_Then_Update_names_the_version_and_leads()
    {
        // Given
        var context = Ctx(Behind);

        // When
        var items = MachineActions.Items(context);

        // Then
        Assert.Equal(MachineAction.Update, items[0].Action);
        Assert.Equal("Update Hermes to v1.0.7", items[0].Label);
        Assert.True(items[0].Enabled);
        Assert.Equal(0, items[0].Group);
    }

    [Fact]
    public void Given_an_update_known_only_by_commits_behind_When_building_the_menu_Then_Update_names_no_version()
    {
        // Given
        var context = Ctx(Behind with { Latest = null });

        // When
        var item = Find(context, MachineAction.Update);

        // Then
        Assert.Equal("Update Hermes", item!.Label);
    }

    [Fact]
    public void Given_an_update_whose_latest_version_is_empty_When_building_the_menu_Then_Update_names_no_version()
    {
        // Given
        var context = Ctx(Behind with { Latest = "" });

        // When
        var item = Find(context, MachineAction.Update);

        // Then
        Assert.Equal("Update Hermes", item!.Label);
    }

    [Theory]
    [InlineData(VersionState.UpToDate)]
    [InlineData(VersionState.Idle)]
    [InlineData(VersionState.Checking)]
    [InlineData(VersionState.Failed)]
    [InlineData(VersionState.TooOld)]
    [InlineData(VersionState.Manual)]
    public void Given_no_update_waiting_When_building_the_menu_Then_there_is_no_Update_row(VersionState state)
    {
        // Given
        var context = Ctx(new MachineVersionStatus(state, "1.0.4", Command: "hermes update"));

        // When / Then
        Assert.Null(Find(context, MachineAction.Update));
    }

    [Fact]
    public void Given_an_update_waiting_on_an_offline_machine_When_building_the_menu_Then_Update_is_listed_disabled_with_the_reason()
    {
        // Given
        var context = Ctx(Behind, online: false);

        // When
        var item = Find(context, MachineAction.Update);

        // Then
        Assert.False(item!.Enabled);
        Assert.Contains("Gpubox is offline", item.Reason);
    }

    [Theory]
    [InlineData(UpdatePhase.Confirm)]
    [InlineData(UpdatePhase.Failed)]
    [InlineData(UpdatePhase.Cancelled)]
    public void Given_an_update_waiting_and_a_flow_that_is_not_running_When_building_the_menu_Then_Update_is_offered_again(UpdatePhase phase)
    {
        // Given
        var context = Ctx(Behind, new UpdateFlowState(phase));

        // When / Then
        Assert.True(Find(context, MachineAction.Update)!.Enabled);
        Assert.Null(Find(context, MachineAction.CancelUpdate));
    }

    [Fact]
    public void Given_the_update_waits_for_idle_When_building_the_menu_Then_Update_now_and_Cancel_update_replace_Update()
    {
        // Given
        var context = Ctx(Behind, new UpdateFlowState(UpdatePhase.Updating, Running: 2, WaitingForIdle: true, CanCancel: true));

        // When
        var cancel = Find(context, MachineAction.CancelUpdate);
        var now = Find(context, MachineAction.UpdateNow);

        // Then
        Assert.Null(Find(context, MachineAction.Update));
        Assert.True(cancel!.Enabled);
        Assert.Equal("Cancel update", cancel.Label);
        Assert.True(now!.Enabled);
        Assert.Equal("Update now (stop waiting)", now.Label);
    }

    [Fact]
    public void Given_the_update_waits_but_the_gateway_offers_no_cancel_When_building_the_menu_Then_only_Update_now_is_listed()
    {
        var context = Ctx(Behind, new UpdateFlowState(UpdatePhase.Updating, WaitingForIdle: true, CanCancel: false));

        Assert.NotNull(Find(context, MachineAction.UpdateNow));
        Assert.Null(Find(context, MachineAction.CancelUpdate));
        Assert.Null(Find(context, MachineAction.Updating));
    }

    [Fact]
    public void Given_the_stop_waiting_is_in_flight_When_building_the_menu_Then_a_disabled_Stopping_row_replaces_Update_now()
    {
        var context = Ctx(Behind, new UpdateFlowState(UpdatePhase.Updating, WaitingForIdle: true, CanCancel: true, Forcing: true));

        Assert.Null(Find(context, MachineAction.UpdateNow));
        Assert.False(Find(context, MachineAction.Updating)!.Enabled);
        Assert.Equal("Stopping active work…", Find(context, MachineAction.Updating)!.Label);
    }

    [Fact]
    public void Given_an_update_that_is_not_waiting_When_building_the_menu_Then_Update_now_is_not_offered()
    {
        var context = Ctx(Behind, new UpdateFlowState(UpdatePhase.Updating, CanCancel: true));

        Assert.Null(Find(context, MachineAction.UpdateNow));
    }

    [Fact]
    public void Given_a_running_update_the_gateway_can_cancel_When_building_the_menu_Then_Cancel_update_is_offered()
    {
        // Given
        var context = Ctx(Behind, new UpdateFlowState(UpdatePhase.Updating, CanCancel: true));

        // When / Then
        Assert.NotNull(Find(context, MachineAction.CancelUpdate));
        Assert.Null(Find(context, MachineAction.Updating));
    }

    [Theory]
    [InlineData(UpdatePhase.Updating)]
    [InlineData(UpdatePhase.Reconnecting)]
    public void Given_a_running_update_that_can_no_longer_be_cancelled_When_building_the_menu_Then_a_disabled_Updating_row_shows(UpdatePhase phase)
    {
        // Given
        var context = Ctx(Behind, new UpdateFlowState(phase, CanCancel: false));

        // When
        var item = Find(context, MachineAction.Updating);

        // Then
        Assert.Equal("Updating…", item!.Label);
        Assert.False(item.Enabled);
        Assert.Null(Find(context, MachineAction.CancelUpdate));
    }

    [Fact]
    public void Given_a_cancel_already_asked_When_building_the_menu_Then_a_disabled_Cancelling_row_shows_and_no_second_cancel()
    {
        // Given
        var context = Ctx(Behind, new UpdateFlowState(UpdatePhase.Updating, WaitingForIdle: true, Cancelling: true));

        // When
        var item = Find(context, MachineAction.Updating);

        // Then
        Assert.Equal("Cancelling…", item!.Label);
        Assert.False(item.Enabled);
        Assert.Null(Find(context, MachineAction.CancelUpdate));
    }

    [Fact]
    public void Given_a_running_update_When_building_the_menu_Then_check_copy_and_reconnect_are_left_out()
    {
        // Given
        var context = Ctx(new MachineVersionStatus(VersionState.Manual, "1.0.4", Command: "hermes update"), new UpdateFlowState(UpdatePhase.Reconnecting), online: false);

        // When
        var actions = Actions(context).ToList();

        // Then
        Assert.Equal([MachineAction.Updating, MachineAction.NewChat, MachineAction.MachineSettings], actions);
    }

    [Theory]
    [InlineData(VersionState.Manual)]
    [InlineData(VersionState.TooOld)]
    public void Given_a_machine_updated_outside_Mercury_with_a_command_When_building_the_menu_Then_Copy_update_command_shows(VersionState state)
    {
        // Given
        var context = Ctx(new MachineVersionStatus(state, "0.9.0", Command: "hermes update"));

        // When
        var item = Find(context, MachineAction.CopyUpdateCommand);

        // Then
        Assert.Equal("Copy update command", item!.Label);
        Assert.True(item.Enabled);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public void Given_a_manual_machine_that_gave_no_command_When_building_the_menu_Then_there_is_nothing_to_copy(string? command)
    {
        // Given
        var context = Ctx(new MachineVersionStatus(VersionState.Manual, "1.0.4", Command: command));

        // When / Then
        Assert.Null(Find(context, MachineAction.CopyUpdateCommand));
    }

    [Fact]
    public void Given_a_machine_with_a_command_that_is_not_manual_When_building_the_menu_Then_Copy_update_command_is_left_out()
    {
        // Given
        var context = Ctx(Behind with { Command = "hermes update" });

        // When / Then
        Assert.Null(Find(context, MachineAction.CopyUpdateCommand));
    }

    [Fact]
    public void Given_an_online_machine_When_building_the_menu_Then_Check_for_updates_can_run()
    {
        // Given
        var context = Ctx();

        // When
        var item = Find(context, MachineAction.CheckForUpdates);

        // Then
        Assert.Equal("Check for updates", item!.Label);
        Assert.True(item.Enabled);
    }

    [Fact]
    public void Given_a_check_in_progress_When_building_the_menu_Then_Check_for_updates_reads_checking_and_is_disabled()
    {
        // Given
        var context = Ctx(new MachineVersionStatus(VersionState.Checking, "1.0.4"));

        // When
        var item = Find(context, MachineAction.CheckForUpdates);

        // Then
        Assert.Equal("Checking for updates…", item!.Label);
        Assert.False(item.Enabled);
    }

    [Fact]
    public void Given_an_offline_machine_When_building_the_menu_Then_there_is_no_Check_for_updates()
    {
        // Given
        var context = Ctx(online: false);

        // When / Then
        Assert.Null(Find(context, MachineAction.CheckForUpdates));
    }

    [Theory]
    [InlineData("This device")]
    [InlineData("Gpubox")]
    public void Given_a_machine_When_building_the_menu_Then_New_chat_names_it(string label)
    {
        // Given
        var context = Ctx(label: label);

        // When
        var item = Find(context, MachineAction.NewChat);

        // Then
        Assert.Equal($"New chat on {label}", item!.Label);
        Assert.True(item.Enabled);
        Assert.Null(item.Reason);
    }

    [Fact]
    public void Given_agents_not_loaded_When_building_the_menu_Then_New_chat_is_disabled_and_says_so()
    {
        // Given
        var context = Ctx(hasAgent: false);

        // When
        var item = Find(context, MachineAction.NewChat);

        // Then
        Assert.False(item!.Enabled);
        Assert.Contains("agents haven't loaded", item.Reason);
    }

    [Fact]
    public void Given_an_offline_machine_When_building_the_menu_Then_New_chat_is_disabled_for_being_offline()
    {
        // Given
        var context = Ctx(online: false);

        // When
        var item = Find(context, MachineAction.NewChat);

        // Then
        Assert.False(item!.Enabled);
        Assert.Contains("is offline", item.Reason);
    }

    [Fact]
    public void Given_an_online_machine_When_building_the_menu_Then_there_is_no_Reconnect()
    {
        // Given
        var context = Ctx();

        // When / Then
        Assert.Null(Find(context, MachineAction.Reconnect));
    }

    [Fact]
    public void Given_a_dropped_machine_that_retries_by_itself_When_building_the_menu_Then_Reconnect_can_run()
    {
        // Given
        var context = Ctx(online: false);

        // When
        var item = Find(context, MachineAction.Reconnect);

        // Then
        Assert.True(item!.Enabled);
        Assert.Null(item.Reason);
    }

    [Fact]
    public void Given_a_machine_connecting_now_When_building_the_menu_Then_Reconnect_is_disabled_with_the_reason()
    {
        // Given
        var context = Ctx(online: false, connecting: true);

        // When
        var item = Find(context, MachineAction.Reconnect);

        // Then
        Assert.False(item!.Enabled);
        Assert.Equal("Already trying to connect.", item.Reason);
    }

    [Fact]
    public void Given_a_machine_that_refused_its_token_or_has_no_connection_When_building_the_menu_Then_there_is_no_Reconnect()
    {
        // Given
        var context = Ctx(online: false, canNudge: false);

        // When / Then
        Assert.Null(Find(context, MachineAction.Reconnect));
    }

    [Fact]
    public void Given_any_machine_When_building_the_menu_Then_Machine_settings_is_last_and_each_row_appears_once()
    {
        // Given
        var contexts = new[] { Ctx(), Ctx(Behind), Ctx(online: false), Ctx(flow: new UpdateFlowState(UpdatePhase.Updating)) };

        // When / Then
        foreach (var context in contexts)
        {
            var items = MachineActions.Items(context);
            Assert.Equal(MachineAction.MachineSettings, items[^1].Action);
            Assert.True(items[^1].Enabled);
            Assert.Equal(3, items[^1].Group);
            Assert.Equal(items.Count, items.Select(i => i.Action).Distinct().Count());
        }
    }

    [Fact]
    public void Given_an_update_waiting_When_building_the_menu_Then_rows_run_in_group_order_update_chat_tools_settings()
    {
        // Given
        var context = Ctx(Behind);

        // When
        var rows = MachineActions.Items(context).Select(i => (i.Action, i.Group)).ToList();

        // Then
        Assert.Equal(
            [(MachineAction.Update, 0), (MachineAction.NewChat, 1), (MachineAction.CheckForUpdates, 2), (MachineAction.MachineSettings, 3)],
            rows);
    }

    [Fact]
    public void Given_real_check_answers_When_building_the_menu_Then_one_that_can_apply_offers_Update_and_one_that_cannot_offers_the_command()
    {
        // Given
        var apply = MachineVersionStatus.From(Check(canApply: true));
        var manual = MachineVersionStatus.From(Check(canApply: false, command: "docker pull hermes"));

        // When
        var applying = Actions(Ctx(apply)).ToList();
        var copying = Actions(Ctx(manual)).ToList();

        // Then
        Assert.Contains(MachineAction.Update, applying);
        Assert.DoesNotContain(MachineAction.Update, copying);
        Assert.Contains(MachineAction.CopyUpdateCommand, copying);
    }

    [Fact]
    public void Given_the_menu_sends_Settings_to_a_machine_When_opening_it_Then_the_Machines_area_shows_and_the_machine_is_pending_once()
    {
        // Given
        var page = new SettingsPageState();
        page.Show("appearance");
        var changed = 0;
        page.Changed += () => changed++;

        // When
        page.OpenMachine("gpubox");

        // Then
        Assert.Equal("machines", page.Area);
        Assert.Equal(1, changed);
        Assert.Equal("gpubox", page.TakePendingMachine());
        Assert.Null(page.TakePendingMachine());
    }

    [Fact]
    public void Given_a_search_is_open_When_opening_a_machine_Then_the_search_ends()
    {
        // Given
        var page = new SettingsPageState();
        page.Search("theme");

        // When
        page.OpenMachine("local");

        // Then
        Assert.False(page.Searching);
        Assert.Equal("machines", page.Area);
    }
}
