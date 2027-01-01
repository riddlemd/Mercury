using System.Globalization;
using Mercury.Core.Gateway;

namespace Mercury.Core.Updates;

public enum VersionState
{
    /// <summary>Not asked yet (the machine isn't connected).</summary>
    Idle,
    Checking,
    UpToDate,
    Available,
    /// <summary>The check couldn't run; <see cref="MachineVersionStatus.Reason"/> says why.</summary>
    Failed,
    /// <summary>The machine's Hermes lacks something Mercury relies on.</summary>
    TooOld,
    /// <summary>Its updates are owned elsewhere (a container, a package): the version is known, Mercury offers no update.</summary>
    Manual,
}

/// <summary>What one machine's Hermes version check came to.</summary>
public sealed record MachineVersionStatus(
    VersionState State, string? Current = null, string? Latest = null, int? Behind = null, string? Channel = null,
    string? Reason = null, string? Feature = null, string? Required = null, string? Command = null, string? Note = null,
    bool ChannelSelectable = false)
{
    public static readonly MachineVersionStatus None = new(VersionState.Idle);

    /// <summary>An update can be started from Mercury (it is waiting, and the machine can apply it).</summary>
    public bool CanUpdate => State == VersionState.Available;

    /// <summary>Reads a check answer the way Hermes desktop's <c>machineVersionFrom</c> does: only a machine that can apply
    /// updates, whose check ran and that is not on a newer-than-release build counts as behind.</summary>
    public static MachineVersionStatus From(UpdateCheck check)
    {
        var current = HermesVersion.Short(check.Current);
        var common = new MachineVersionStatus(VersionState.Idle, current, null, check.Behind, check.Channel, ChannelSelectable: check.ChannelSelectable);
        foreach (var need in HermesRequirement.All)
            if (HermesVersion.IsBelow(check.Current, need.MinVersion))
                return common with { State = VersionState.TooOld, Feature = need.Feature, Required = need.MinVersion, Command = Blank(check.UpdateCommand) };
        if (!check.CanApply)
            return common with { State = VersionState.Manual, Note = check.Message, Command = Blank(check.UpdateCommand), ChannelSelectable = false };
        if (!check.CheckRan)
            return common with { State = VersionState.Failed, Reason = "couldn’t reach the update source" };
        // A build newer than the channel's release (rollback) or held back is not "behind".
        if (check.RollbackTo is not null || check.Held is not null)
            return common with { State = VersionState.UpToDate, Note = check.Message };
        if (check.UpdateAvailable || check.Behind is > 0)
            return common with { State = VersionState.Available, Latest = HermesVersion.Short(check.SourceVersion), Command = Blank(check.UpdateCommand) };
        return common with { State = VersionState.UpToDate };
    }

    /// <summary>A failed ask: a missing route is a Hermes too old to have the update routes; anything else is a check that couldn't run.</summary>
    public static MachineVersionStatus From(Exception error, string? version)
    {
        var current = HermesVersion.Short(version);
        return error switch
        {
            GatewayRpcException { Code: 404 or 405 } =>
                new(VersionState.TooOld, current, Feature: HermesRequirement.Updating.Feature, Required: HermesRequirement.Updating.MinVersion),
            GatewayAuthException => new(VersionState.Failed, current, Reason: "sign-in refused"),
            GatewayRpcException r => new(VersionState.Failed, current, Reason: r.Reason),
            OperationCanceledException => new(VersionState.Failed, current, Reason: UpdateWording.TimedOut),
            _ => new(VersionState.Failed, current, Reason: Oneline(error.Message)),
        };
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    private static string Oneline(string s) => s.ReplaceLineEndings(" ").Trim();

    /// <summary>The line the row and the header dot's tooltip show for this state; null when there is nothing to say.</summary>
    public string? Tooltip(string machine) => State switch
    {
        VersionState.Available => UpdateWording.AvailableTooltip(Current, Latest, Behind),
        VersionState.TooOld => UpdateWording.TooOld(machine, Feature ?? HermesRequirement.Updating.Feature, Required ?? HermesRequirement.Updating.MinVersion),
        _ => null,
    };
}

public enum UpdatePhase { None, Confirm, Updating, Reconnecting, Done, Failed, Cancelled }

/// <summary>Where an update the person started stands.</summary>
public sealed record UpdateFlowState(
    UpdatePhase Phase, int Running = 0, bool RunningAreChats = true, string? Progress = null, string? Error = null,
    string? Command = null, string? Note = null, string? Version = null, bool CanCancel = false, bool Cancelling = false,
    int? WaitRemainingSeconds = null, bool WaitingForIdle = false, IReadOnlyList<ActiveWorkUnit>? Units = null, bool ConfirmingForce = false,
    bool Forcing = false, bool Warnings = false, bool Unconfirmed = false)
{
    public static readonly UpdateFlowState Idle = new(UpdatePhase.None);

    /// <summary>The machine is mid-update: its connection drops are the update, not an error.</summary>
    public bool Busy => Phase is UpdatePhase.Updating or UpdatePhase.Reconnecting;

    /// <summary>The gateway's own pause for running work to finish (<c>waiting_for_idle</c>). Mercury starts the update at once
    /// and never waits itself; this is only what the gateway reports.</summary>
    public bool Waiting => Phase == UpdatePhase.Updating && WaitingForIdle;

    /// <summary>What the pause waits for (empty when nothing is reported).</summary>
    public IReadOnlyList<ActiveWorkUnit> WaitUnits => Units ?? [];

    /// <summary>The wait can be cut short (Hermes desktop's "Stop active work &amp; update now").</summary>
    public bool CanForce => Waiting && !Forcing && !Cancelling;
}

/// <summary>How often the flow asks, and how long it waits (Hermes desktop: 1.5 s polls, 6 min for the update, 4 min for the gateway to return; longer when the log announces a drain).</summary>
public sealed record UpdateTimings(TimeSpan PollStatus, TimeSpan ActionMax, TimeSpan ReturnMax, TimeSpan DrainGrace)
{
    public static readonly UpdateTimings Default = new(TimeSpan.FromMilliseconds(1500), TimeSpan.FromMinutes(6), TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(1));
}

/// <summary>
/// One machine's Hermes version and its update. The version is read when the machine connects (and reconnects), never on
/// a timer. An update runs: confirm → start at once (<c>POST /api/hermes/update</c>; Mercury never waits for idle itself: Hermes
/// pauses the update for running work and reports it as <c>waiting_for_idle</c>, with an escalate to stop waiting) → follow the
/// update's status, treating the gateway going away as the restart it is (<see cref="UpdatePhase.Reconnecting"/>) → the
/// receipt. A follow that loses the machine for good doesn't call the update failed until the receipt and the version have
/// had their say. Rules in <c>docs/gateway-updates-protocol.md</c>.
/// </summary>
public sealed class MachineUpdate(string id, string label, Func<HermesUpdateClient?> client, Func<TimeSpan, CancellationToken, Task>? delay = null, UpdateTimings? timings = null) : IHermesUpdateFacts
{
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;
    private readonly UpdateTimings _timings = timings ?? UpdateTimings.Default;
    private readonly object _gate = new();
    private HermesUpdateClient? _seen;
    private string? _actionId;
    private bool _cancelAsked;
    private bool _confirmForce;
    private bool _forcing;
    private string? _forceError;
    private string? _preVersion;
    private DateTimeOffset _startedAt;
    private string? _logKey;
    private int _checkGen;

    public string Id { get; } = id;
    public string Label { get; } = label;
    public MachineVersionStatus Version { get; private set; } = MachineVersionStatus.None;
    public UpdateFlowState Flow { get; private set; } = UpdateFlowState.Idle;

    /// <summary>A channel change is being saved (the channel the person picked), or the reason the last one failed.</summary>
    public string? ChannelPending { get; private set; }

    public string? ChannelError { get; private set; }

    public bool Busy => Flow.Busy;

    /// <summary>Raised on any thread when the version or the update's state changes.</summary>
    public event Action? Changed;

    private void Log(string evt, string? detail = null) => UpdateLog.Write(Id, evt, detail);

    private void Set(MachineVersionStatus? version = null, UpdateFlowState? flow = null)
    {
        string? logged = null;
        lock (_gate)
        {
            if (version is not null) Version = version;
            if (flow is not null)
            {
                Flow = flow;
                var key = FlowKey(flow);
                if (key != _logKey) { _logKey = key; logged = key; }
            }
        }
        if (logged is not null) Log("flow", logged);
        Changed?.Invoke();
    }

    // What a log line says about a flow state: the phase, what is waited for (counts and kinds, never titles), the result.
    private static string FlowKey(UpdateFlowState flow) => flow.Phase switch
    {
        UpdatePhase.Updating when flow.Waiting => $"Updating waiting count={flow.Running} kinds={string.Join(',', flow.WaitUnits.Select(u => u.Kind).Distinct())}{(flow.Forcing ? " forcing" : "")}",
        UpdatePhase.Done => $"Done version={flow.Version ?? "-"}{(flow.Warnings ? " warnings" : "")}",
        UpdatePhase.Failed or UpdatePhase.Cancelled => $"{flow.Phase} {(flow.Unconfirmed ? "unconfirmed " : "")}reason={flow.Error}",
        _ => flow.Phase.ToString(),
    };

    /// <summary>The machine's connection or client may have changed: a new client (a (re)connect) is checked once. While an
    /// update runs <see cref="CheckAsync"/> holds back (its restart is the reconnect) and the update re-reads the version itself.</summary>
    public void Observe()
    {
        var current = client();
        lock (_gate)
        {
            if (current is null) { _seen = null; return; }
            if (ReferenceEquals(current, _seen)) return;
            _seen = current;
        }
        _ = CheckAsync();
    }

    public async Task CheckAsync(bool force = false)
    {
        int gen;
        HermesUpdateClient? http;
        lock (_gate)
        {
            if (Flow.Busy) return;
            gen = ++_checkGen;
            http = client();
            _seen = http ?? _seen;
        }
        if (http is null) return;
        Set(Version with { State = VersionState.Checking, Reason = null });
        MachineVersionStatus status;
        try { status = MachineVersionStatus.From(await http.CheckAsync(force).ConfigureAwait(false)); }
        // No call here takes a token, so a cancellation is an HTTP timeout and must leave Checking like any failure.
        catch (Exception e)
        {
            string? version = null;
            if (e is not GatewayAuthException)
                try { version = await http.StatusVersionAsync().ConfigureAwait(false); } catch (Exception) { }
            status = MachineVersionStatus.From(e, version);
        }
        lock (_gate) { if (gen != _checkGen) return; }
        Set(status);
        // The machine is reachable again after a follow that lost it: the receipt and the version say how it ended.
        if (Flow.Unconfirmed) await ResolveUnconfirmedAsync(http, status).ConfigureAwait(false);
    }

    /// <summary>The Update button: ask to confirm. Only a machine with an update waiting, and none already running.</summary>
    public void RequestUpdate()
    {
        lock (_gate)
        {
            if (!Version.CanUpdate || Flow.Busy) return;
        }
        Set(flow: new UpdateFlowState(UpdatePhase.Confirm));
    }

    /// <summary>The Updates window's Update Hermes: its card already says what happens (Hermes restarts, chats on it stop), so the
    /// button is the confirm. Returns when the update ends.</summary>
    public Task UpdateAsync()
    {
        RequestUpdate();
        return ConfirmAsync();
    }

    /// <summary>Drops the confirm card, or a finished update's result (done, failed, cancelled).</summary>
    public void Dismiss()
    {
        lock (_gate) { if (Flow.Busy) return; }
        Set(flow: UpdateFlowState.Idle);
    }

    /// <summary>The confirm card's Update: runs the whole flow and returns when it ends.</summary>
    public async Task ConfirmAsync()
    {
        lock (_gate)
        {
            if (Flow.Phase != UpdatePhase.Confirm) return;
            _cancelAsked = false;
            _confirmForce = false;
            _forcing = false;
            _forceError = null;
            _actionId = null;
            _preVersion = Version.Current;
            _startedAt = DateTimeOffset.UtcNow;
        }
        Log("confirm", $"from={_preVersion ?? "-"}");
        // Mercury never waits for idle itself: a gateway serving always-busy agents never reaches zero. Start now; Hermes's own pause shows.
        Set(flow: new UpdateFlowState(UpdatePhase.Updating, Progress: UpdateWording.Starting));
        try { await RunAsync().ConfigureAwait(false); }
        catch (Exception e) { Set(flow: new UpdateFlowState(UpdatePhase.Failed, Error: Reason(e))); }
    }

    private static string Reason(Exception e) => e switch
    {
        GatewayRpcException r => r.Reason,
        GatewayDisconnectedException or GatewayConnectException => "lost the connection",
        OperationCanceledException => UpdateWording.TimedOut,
        _ => e.Message.ReplaceLineEndings(" ").Trim(),
    };

    private HermesUpdateClient Client() => client() ?? throw new GatewayDisconnectedException($"Not connected to {Label}");

    private async Task RunAsync()
    {
        // From here the gateway owns the update; Cancel is the gateway's cancel route, not ours.
        var start = await Client().StartAsync().ConfigureAwait(false);
        Log("start", $"ok={start.Ok} already_running={start.AlreadyRunning} action={start.ActionId ?? "-"}{(start.Ok ? "" : $" refused={start.Message}")}");
        if (!start.Ok)
        {
            Set(flow: new UpdateFlowState(UpdatePhase.Failed, Error: start.Message ?? "Update not available on this machine.", Command: start.Command));
            return;
        }
        lock (_gate) { _actionId = start.ActionId; }
        Set(flow: new UpdateFlowState(UpdatePhase.Updating, Progress: UpdateWording.Started));
        await FollowAsync().ConfigureAwait(false);
    }

    // A span the follow may wait: the usual window, or the drain the log announced (plus a grace for the restart), whichever is longer.
    private TimeSpan Window(TimeSpan usual, int drain) => drain > 0 ? TimeSpan.FromSeconds(Math.Max(usual.TotalSeconds, drain + _timings.DrainGrace.TotalSeconds)) : usual;

    /// <summary>Follows the update's status until it ends. The gateway restarts partway (after draining, which can take minutes):
    /// its status route stops answering (<see cref="UpdatePhase.Reconnecting"/>, not an error) and the follow carries on when it
    /// is back. When it doesn't come back in time the receipt and the version decide before anything is called failed.</summary>
    private async Task FollowAsync()
    {
        var drain = 0;
        var actionMax = Polls(Window(_timings.ActionMax, drain));
        var returnMax = Polls(Window(_timings.ReturnMax, drain));
        var max = actionMax;
        var polls = 0;
        var reconnecting = false;
        var observedCancel = false;
        string? actionId;
        lock (_gate) actionId = _actionId;
        while (polls < max)
        {
            await _delay(_timings.PollStatus, CancellationToken.None).ConfigureAwait(false);
            polls++;
            var status = await TryStatusAsync(actionId).ConfigureAwait(false);
            if (status is null)
            {
                if (!reconnecting)
                {
                    reconnecting = true; polls = 0; max = returnMax;
                    Set(flow: new UpdateFlowState(UpdatePhase.Reconnecting, Progress: UpdateWording.Restarting, Cancelling: _cancelAsked));
                }
                continue;
            }
            if (status.DrainSeconds is { } seconds && seconds > drain)
            {
                // The gateway drains running work for up to this long before it restarts: the machine is away at least that long.
                drain = seconds; polls = 0;
                actionMax = Polls(Window(_timings.ActionMax, drain));
                returnMax = Polls(Window(_timings.ReturnMax, drain));
                max = actionMax;
                Log("drain", $"up_to={seconds}s window={actionMax * _timings.PollStatus.TotalSeconds:0}s");
            }
            if (reconnecting) { reconnecting = false; polls = 0; max = actionMax; }
            if (actionId is not null && status.ActionId is not null && status.ActionId != actionId)
            {
                Set(flow: new UpdateFlowState(UpdatePhase.Failed, Error: UpdateWording.UpdateFailed));
                return;
            }
            if (status.Cancelling || _cancelAsked) observedCancel = true;
            if (!status.WaitingForIdle) lock (_gate) { _forcing = false; _confirmForce = false; }
            bool confirmForce, forcing;
            string? forceError;
            lock (_gate) { confirmForce = _confirmForce; forcing = _forcing; forceError = _forceError; }
            Set(flow: new UpdateFlowState(UpdatePhase.Updating, Running: status.ActiveWork.Count, RunningAreChats: status.ActiveWork.All(u => u.IsChat),
                Progress: status.WaitingForIdle ? null : status.LastLine ?? UpdateWording.Updating, Error: forceError, CanCancel: status.CanCancel && !status.Cancelling && !_cancelAsked,
                Cancelling: status.Cancelling || _cancelAsked, WaitRemainingSeconds: status.WaitingForIdle ? status.WaitRemainingSeconds : null,
                WaitingForIdle: status.WaitingForIdle, Units: status.WaitingForIdle ? status.ActiveWork : null, ConfirmingForce: confirmForce, Forcing: forcing));
            if (status.Running || status.Cancelling)
            {
                if (status.WaitingForIdle) polls = 0;
                continue;
            }
            // The update process ended: read the outcome (exit code, the completed marker, or this run's own receipt).
            if (status.Cancelled || observedCancel) { Set(flow: new UpdateFlowState(UpdatePhase.Cancelled, Error: UpdateWording.Cancelled)); await RefreshAsync().ConfigureAwait(false); return; }
            var receipt = status.Receipt;
            var proves = receipt is { Finished: true } && actionId is not null && receipt.ActionId == actionId;
            Log("ended", $"exit={status.ExitCode?.ToString() ?? "-"} outcome={receipt?.Outcome ?? "-"} proves={proves}");
            if (status.ExitCode == 0 || (status.ExitCode is null && status.CompletedMarker) || (status.ExitCode is null && proves && receipt!.Outcome == "success"))
            {
                await FinishAsync(receipt, actionId).ConfigureAwait(false);
                return;
            }
            if (status.ExitCode is not null || (proves && receipt!.Outcome is "partial" or "failed" or "refused"))
            {
                var owed = Owed(receipt, actionId);
                Set(flow: new UpdateFlowState(UpdatePhase.Failed, Error: owed is null ? UpdateWording.UpdateFailed : $"{UpdateWording.UpdateFailed} {owed}"));
                await RefreshAsync().ConfigureAwait(false);
                return;
            }
            // Ended with nothing that proves how: keep asking until the deadline.
        }
        if (observedCancel || _cancelAsked) { Set(flow: new UpdateFlowState(UpdatePhase.Cancelled, Error: UpdateWording.Cancelled)); await RefreshAsync().ConfigureAwait(false); return; }
        Log("gave_up", $"after={polls * _timings.PollStatus.TotalSeconds:0}s drain={drain}s");
        // Not coming back is not the same as failing: the receipt and the version may already say it worked.
        if (client() is { } http && await TryResolveAsync(http, null).ConfigureAwait(false)) return;
        Set(flow: new UpdateFlowState(UpdatePhase.Failed, Error: UpdateWording.NoReturn, Unconfirmed: true));
    }

    private int Polls(TimeSpan span) => Math.Max(1, (int)Math.Ceiling(span / _timings.PollStatus));

    private async Task<UpdateStatus?> TryStatusAsync(string? actionId)
    {
        try { return client() is { } http ? await http.StatusAsync(actionId).ConfigureAwait(false) : null; }
        catch (Exception) { return null; }
    }

    /// <summary>A failed-for-not-returning update whose machine is reachable again.</summary>
    private async Task ResolveUnconfirmedAsync(HermesUpdateClient http, MachineVersionStatus fresh) => await TryResolveAsync(http, fresh).ConfigureAwait(false);

    /// <summary>Reads this run's receipt and, failing that, the version: when either proves the update ended, shows the real
    /// result (done, done with warnings, failed with what the receipt says) and returns true.</summary>
    private async Task<bool> TryResolveAsync(HermesUpdateClient http, MachineVersionStatus? fresh)
    {
        string? actionId;
        lock (_gate) actionId = _actionId;
        UpdateReceipt? receipt = null;
        try { receipt = await http.ReceiptAsync().ConfigureAwait(false); } catch (Exception) { }
        if (fresh is null)
            try { fresh = MachineVersionStatus.From(await http.CheckAsync(force: true).ConfigureAwait(false)); } catch (Exception) { }
        Log("resolve", $"receipt={receipt?.Outcome ?? "-"} post={receipt?.PostVersion ?? "-"} proves={Proves(receipt)} version={fresh?.Current ?? "-"} state={fresh?.State.ToString() ?? "-"}");
        if (Proves(receipt))
        {
            var post = HermesVersion.Short(receipt!.PostVersion);
            var moved = post is not null && post != HermesVersion.Short(_preVersion);
            switch (receipt.Outcome)
            {
                case "success":
                    await FinishAsync(receipt, actionId).ConfigureAwait(false);
                    return true;
                case "partial" when moved:
                    await FinishAsync(receipt, actionId).ConfigureAwait(false);
                    return true;
                case "partial" or "failed" or "refused":
                    var owed = Owed(receipt, actionId) ?? Steps(receipt);
                    Set(flow: new UpdateFlowState(UpdatePhase.Failed, Error: owed is null ? UpdateWording.UpdateFailed : $"{UpdateWording.UpdateFailed} {owed}"));
                    if (fresh is not null) Set(fresh);
                    return true;
            }
        }
        // No receipt to read (or an older one): a machine that now runs a different, current version has been updated.
        if (fresh is { State: VersionState.UpToDate, Current: { } now } && now != HermesVersion.Short(_preVersion))
        {
            Set(flow: new UpdateFlowState(UpdatePhase.Done, Version: now));
            return true;
        }
        return false;
    }

    // The receipt is this run's: this action's id, or (no id on it) one that started after ours did.
    private bool Proves(UpdateReceipt? receipt)
    {
        if (receipt is not { Finished: true }) return false;
        string? actionId;
        lock (_gate) actionId = _actionId;
        if (receipt.ActionId is not null) return actionId is not null && receipt.ActionId == actionId;
        return StartedAtOrAfter(receipt.StartedAt, _startedAt - TimeSpan.FromMinutes(2));
    }

    // Invariant culture and UTC for a time with no offset: the machine's receipt does not follow this PC's locale or zone.
    internal static bool StartedAtOrAfter(string? startedAt, DateTimeOffset floor) =>
        DateTimeOffset.TryParse(startedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) && at >= floor;

    /// <summary>Steps a finished, committed run still owes (follow-ups, the user's own action): only this action's receipt counts.</summary>
    internal static string? Owed(UpdateReceipt? receipt, string? actionId)
    {
        if (receipt is null || actionId is null || receipt.ActionId != actionId) return null;
        var parts = new List<string>();
        if (receipt.Followups.Count > 0) parts.Add(UpdateWording.Owed(string.Join(", ", receipt.Followups)));
        if (receipt.UserAction is { Length: > 0 } action) parts.Add(action);
        return parts.Count == 0 ? null : string.Join(' ', parts);
    }

    // The receipt's steps that did not go well, as sentences ("A local change was set aside: …, stash 9f1c2ab.").
    private static string? Steps(UpdateReceipt? receipt) => receipt is null || receipt.NotOk.Count == 0 ? null
        : string.Join(' ', receipt.NotOk.Select(s => { var t = UpdateWording.StepNote(s); return $"{char.ToUpperInvariant(t[0])}{t[1..]}."; }));

    private async Task FinishAsync(UpdateReceipt? receipt, string? actionId)
    {
        // The status carries the compact receipt: a run that ended with warnings has its steps only in the full one.
        if (receipt is { Outcome: "partial", NotOk.Count: 0 } && client() is { } http)
            try { if (await http.ReceiptAsync().ConfigureAwait(false) is { } full && (full.ActionId is null || full.ActionId == receipt.ActionId)) receipt = receipt with { Steps = full.Steps, PostVersion = receipt.PostVersion ?? full.PostVersion }; }
            catch (Exception) { }
        var version = HermesVersion.Short(receipt?.PostVersion);
        var warnings = receipt?.Outcome == "partial";
        var note = string.Join(' ', new[] { warnings ? Steps(receipt) : null, Owed(receipt, actionId) }.Where(n => n is not null));
        Log("receipt", $"outcome={receipt?.Outcome ?? "-"} post={version ?? "-"} steps_not_ok={string.Join(',', receipt?.NotOk.Select(s => s.Name) ?? [])}");
        Set(flow: new UpdateFlowState(UpdatePhase.Done, Version: version, Note: note.Length == 0 ? null : note, Warnings: warnings));
        await RefreshAsync().ConfigureAwait(false);
    }

    /// <summary>After an update ends (any way) the version is read again, now that the flow no longer holds checks back.</summary>
    private async Task RefreshAsync() => await CheckAsync(force: true).ConfigureAwait(false);

    /// <summary>The Cancel button: the gateway's cancel route (offered while Hermes reports <c>can_cancel</c>), which refuses (409) once the
    /// update began changing files.</summary>
    public async Task CancelAsync()
    {
        string? actionId;
        lock (_gate)
        {
            // One press only: the button is gone from the same lock that lets the first press through.
            if (!Flow.CanCancel) return;
            _cancelAsked = true;
            actionId = _actionId;
            Flow = Flow with { CanCancel = false, Cancelling = true };
        }
        Log("cancel", "pressed");
        Changed?.Invoke();
        try { await Client().CancelAsync(actionId).ConfigureAwait(false); }
        catch (GatewayRpcException e) when (e.Code == 409)
        {
            Log("cancel", "refused (already applying)");
            lock (_gate) { _cancelAsked = false; }
            Set(flow: Flow with { CanCancel = false, Cancelling = false, Error = UpdateWording.CancelUnavailable });
        }
        catch (Exception e)
        {
            Log("cancel", $"failed {Reason(e)}");
            lock (_gate) { _cancelAsked = false; }
            Set(flow: Flow with { Cancelling = false, Error = Reason(e) });
        }
    }

    /// <summary>"Update now": asks to confirm stopping the active work (it interrupts what is running, as Hermes desktop warns).</summary>
    public void RequestForce()
    {
        lock (_gate)
        {
            if (!Flow.CanForce) return;
            _confirmForce = true;
            Flow = Flow with { ConfirmingForce = true };
        }
        Changed?.Invoke();
    }

    /// <summary>"Keep waiting": drops the escalate confirmation.</summary>
    public void KeepWaiting()
    {
        lock (_gate)
        {
            _confirmForce = false;
            Flow = Flow with { ConfirmingForce = false };
        }
        Changed?.Invoke();
    }

    /// <summary>The confirmation's "Stop &amp; update now": <c>POST /api/hermes/update {escalate}</c> for the waiting update (Hermes
    /// desktop's <c>forceBackendUpdate</c>). The follow carries on; the gateway answers 409 when nothing waits any more.</summary>
    public async Task ForceAsync()
    {
        string? actionId;
        lock (_gate)
        {
            if (!Flow.CanForce) return;
            _confirmForce = false;
            _forcing = true;
            _forceError = null;
            actionId = _actionId;
            Flow = Flow with { ConfirmingForce = false, Forcing = true, Error = null };
        }
        Log("escalate", "sent");
        Changed?.Invoke();
        try
        {
            var answer = await Client().EscalateAsync(actionId).ConfigureAwait(false);
            Log("escalate", $"ok={answer.Ok}");
            if (!answer.Ok) throw new InvalidOperationException(UpdateWording.ForceFailed);
        }
        catch (Exception e)
        {
            // 409: it stopped waiting by itself in the meantime, which is what was asked.
            var stale = e is GatewayRpcException { Code: 409 };
            Log("escalate", stale ? "no longer waiting" : $"failed {Reason(e)}");
            lock (_gate) { _forcing = false; _forceError = stale ? null : UpdateWording.ForceFailed; }
            Set(flow: Flow with { Forcing = false, Error = stale ? null : UpdateWording.ForceFailed });
        }
    }

    /// <summary>The channel row: saves <paramref name="channel"/> (stable, canary, main); the answer is a fresh check.</summary>
    public async Task SetChannelAsync(string channel)
    {
        lock (_gate)
        {
            if (Flow.Busy || ChannelPending is not null) return;
            ChannelPending = channel;
            ChannelError = null;
        }
        Changed?.Invoke();
        try { Set(MachineVersionStatus.From(await Client().SetChannelAsync(channel).ConfigureAwait(false))); }
        catch (Exception e)
        {
            lock (_gate) { ChannelError = $"{UpdateWording.ChannelFailed}: {Reason(e)}"; }
        }
        finally { lock (_gate) { ChannelPending = null; } Changed?.Invoke(); }
    }
}

/// <summary>Every machine's <see cref="MachineUpdate"/>, in the pool's order.</summary>
public sealed class MachineUpdates
{
    private readonly Dictionary<string, MachineUpdate> _byId = [];

    public IReadOnlyCollection<MachineUpdate> All => _byId.Values;

    public MachineUpdate? Find(string id) => _byId.GetValueOrDefault(id);

    public MachineUpdate Add(MachineUpdate update)
    {
        _byId[update.Id] = update;
        update.Changed += () => Changed?.Invoke();
        return update;
    }

    public event Action? Changed;
}
