using Mercury.Core.Updates;

namespace Mercury.Tests;

/// <summary>An HTTP timeout is a <see cref="TaskCanceledException"/>; nothing in MachineUpdate takes a caller token, so
/// every cancellation it sees is a timeout and must end the busy state like any other failure.</summary>
public class MachineUpdateTimeoutTests
{
    private const string Available = """{"current_version":"1.0.3","behind":2,"update_available":true,"can_apply":true,"source_version":"1.0.4","channel":"stable"}""";
    private const string Current = """{"current_version":"1.0.4","behind":0,"update_available":false,"can_apply":true,"channel":"stable"}""";
    private const string NoWork = """{"active_work":[],"count":0}""";
    private const string Started = """{"ok":true,"pid":7,"name":"hermes-update","action_id":"act1"}""";
    private static readonly UpdateTimings Fast = new(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(1));

    private static TaskCanceledException Timeout() => new("The request was canceled due to the configured HttpClient.Timeout of 300 seconds elapsing.");

    private static string Status(bool running, int? exit, string extra = "") =>
        $$"""{"name":"hermes-update","running":{{(running ? "true" : "false")}},"exit_code":{{(exit?.ToString() ?? "null")}},"action_id":"act1","lines":[]{{extra}}}""";

    private static ScriptedRest Base() => new ScriptedRest()
        .On("GET", "/api/hermes/update/check", Available, Current)
        .On("GET", "/api/hermes/update/active-work", NoWork)
        .On("POST", "/api/hermes/update", Started)
        .On("GET", "/api/actions/hermes-update/status", Status(false, 0));

    private static MachineUpdate Make(ScriptedRest rest, Func<MachineUpdate, Task>? onDelay = null)
    {
        var client = new HermesUpdateClient(rest);
        MachineUpdate? update = null;
        update = new MachineUpdate("m1", "Studio", () => client, (_, ct) => { ct.ThrowIfCancellationRequested(); return onDelay is null ? Task.CompletedTask : onDelay(update!); }, Fast);
        return update;
    }

    [Fact]
    public async Task Given_the_version_check_times_out_When_checked_Then_the_machine_shows_a_failure_not_checking()
    {
        // Given
        var rest = new ScriptedRest()
            .On("GET", "/api/hermes/update/check", Timeout())
            .On("GET", "/api/status", Timeout());
        var update = Make(rest);

        // When
        await update.CheckAsync();

        // Then
        Assert.Equal(VersionState.Failed, update.Version.State);
        Assert.Equal(UpdateWording.TimedOut, update.Version.Reason);
    }

    [Fact]
    public async Task Given_a_check_that_timed_out_When_checked_again_Then_the_machine_recovers()
    {
        // Given
        var rest = new ScriptedRest()
            .On("GET", "/api/hermes/update/check", Timeout(), Current)
            .On("GET", "/api/status", Timeout());
        var update = Make(rest);
        await update.CheckAsync();

        // When
        await update.CheckAsync();

        // Then
        Assert.Equal(VersionState.UpToDate, update.Version.State);
    }

    [Fact]
    public async Task Given_the_cancel_route_times_out_When_Cancel_is_pressed_Then_the_press_is_undone_and_the_update_carries_on()
    {
        // Given
        var rest = Base()
            .On("POST", "/api/hermes/update/cancel", Timeout())
            .On("GET", "/api/actions/hermes-update/status",
                Status(true, null, ""","waiting_for_idle":true,"can_cancel":true"""), Status(false, 0));
        var presses = 0;
        var update = Make(rest, async u => { if (u.Flow.CanCancel && presses++ == 0) await u.CancelAsync(); });
        await update.CheckAsync();
        update.RequestUpdate();
        var flows = new List<UpdateFlowState>();
        update.Changed += () => flows.Add(update.Flow);

        // When
        await update.ConfirmAsync();

        // Then
        Assert.Equal(UpdatePhase.Done, update.Flow.Phase);
        Assert.Contains(flows, f => f is { Phase: UpdatePhase.Updating, Cancelling: false, Error: var error } && error == UpdateWording.TimedOut);
    }

    [Fact]
    public async Task Given_the_escalate_request_times_out_When_forced_Then_forcing_is_cleared_and_the_flow_says_it_failed()
    {
        // Given
        var rest = Base()
            .On("POST", "/api/hermes/update", Started, Timeout())
            .On("GET", "/api/actions/hermes-update/status",
                Status(true, null, ""","waiting_for_idle":true"""), Status(true, null, ""","waiting_for_idle":true"""), Status(false, 0));
        var forced = 0;
        var update = Make(rest, async u =>
        {
            if (!u.Flow.CanForce || forced++ > 0) return;
            u.RequestForce();
            await u.ForceAsync();
        });
        await update.CheckAsync();
        update.RequestUpdate();
        var flows = new List<UpdateFlowState>();
        update.Changed += () => flows.Add(update.Flow);

        // When
        await update.ConfirmAsync();

        // Then
        Assert.Equal(UpdatePhase.Done, update.Flow.Phase);
        Assert.Contains(flows, f => f is { Forcing: false, Error: var e } && e == UpdateWording.ForceFailed);
        Assert.DoesNotContain(flows.SkipWhile(f => f.Error != UpdateWording.ForceFailed), f => f.Forcing);
    }

    [Fact]
    public async Task Given_saving_the_channel_times_out_When_the_channel_is_set_Then_the_row_shows_the_error_and_stops_pending()
    {
        // Given
        var rest = new ScriptedRest()
            .On("GET", "/api/hermes/update/check", Current)
            .On("POST", "/api/hermes/update/channel", Timeout());
        var update = Make(rest);
        await update.CheckAsync();

        // When
        await update.SetChannelAsync("canary");

        // Then
        Assert.Null(update.ChannelPending);
        Assert.EndsWith(UpdateWording.TimedOut, update.ChannelError);
    }
}
