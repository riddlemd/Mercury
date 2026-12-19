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

public enum UpdatePhase { None, Confirm, WaitingForChats, Updating, Reconnecting, Done, Failed, Cancelled }

/// <summary>Where an update the person started stands.</summary>
public sealed record UpdateFlowState(
    UpdatePhase Phase, int Running = 0, bool RunningAreChats = true, string? Progress = null, string? Error = null,
    string? Command = null, string? Note = null, string? Version = null, bool CanCancel = false, bool Cancelling = false,
    int? WaitRemainingSeconds = null, bool WaitingForIdle = false)
{
    public static readonly UpdateFlowState Idle = new(UpdatePhase.None);

    /// <summary>The machine is mid-update: its connection drops are the update, not an error.</summary>
    public bool Busy => Phase is UpdatePhase.WaitingForChats or UpdatePhase.Updating or UpdatePhase.Reconnecting;

    /// <summary>Held for running work to finish: before the update starts (Mercury's own wait) or in the update's own pause.</summary>
    public bool Waiting => Phase == UpdatePhase.WaitingForChats || (Phase == UpdatePhase.Updating && WaitingForIdle);
}

/// <summary>How often the flow asks, and how long it waits (Hermes desktop: 1.5 s polls, 6 min for the update, 4 min for the gateway to return).</summary>
public sealed record UpdateTimings(TimeSpan PollChats, TimeSpan PollStatus, TimeSpan ActionMax, TimeSpan ReturnMax)
{
    public static readonly UpdateTimings Default = new(TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(1500), TimeSpan.FromMinutes(6), TimeSpan.FromMinutes(4));
}

/// <summary>
/// One machine's Hermes version and its update. The version is read when the machine connects (and reconnects), never on
/// a timer. An update runs: confirm → wait for the running chats to finish (<c>active-work</c>) → start (<c>POST
/// /api/hermes/update</c>) → follow the update's status, treating the gateway going away as the restart it is
/// (<see cref="UpdatePhase.Reconnecting"/>) → the receipt. Rules in <c>docs/gateway-updates-protocol.md</c>.
/// </summary>
public sealed class MachineUpdate(string id, string label, Func<HermesUpdateClient?> client, Func<TimeSpan, CancellationToken, Task>? delay = null, UpdateTimings? timings = null)
{
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;
    private readonly UpdateTimings _timings = timings ?? UpdateTimings.Default;
    private readonly object _gate = new();
    private CancellationTokenSource? _wait;
    private HermesUpdateClient? _seen;
    private string? _actionId;
    private bool _started;
    private bool _cancelAsked;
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

    private void Set(MachineVersionStatus? version = null, UpdateFlowState? flow = null)
    {
        lock (_gate)
        {
            if (version is not null) Version = version;
            if (flow is not null) Flow = flow;
        }
        Changed?.Invoke();
    }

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
        catch (Exception e) when (e is not OperationCanceledException)
        {
            string? version = null;
            if (e is not GatewayAuthException)
                try { version = await http.StatusVersionAsync().ConfigureAwait(false); } catch (Exception) { }
            status = MachineVersionStatus.From(e, version);
        }
        lock (_gate) { if (gen != _checkGen) return; }
        Set(status);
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

    /// <summary>Drops the confirm card, or a finished update's result (done, failed, cancelled).</summary>
    public void Dismiss()
    {
        lock (_gate) { if (Flow.Busy) return; }
        Set(flow: UpdateFlowState.Idle);
    }

    /// <summary>The confirm card's Update: runs the whole flow and returns when it ends.</summary>
    public async Task ConfirmAsync()
    {
        CancellationTokenSource cts;
        lock (_gate)
        {
            if (Flow.Phase != UpdatePhase.Confirm) return;
            cts = _wait = new CancellationTokenSource();
            _started = false;
            _cancelAsked = false;
            _actionId = null;
        }
        Set(flow: new UpdateFlowState(UpdatePhase.WaitingForChats));
        try { await RunAsync(cts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { Set(flow: new UpdateFlowState(UpdatePhase.Cancelled, Error: UpdateWording.Cancelled)); }
        catch (Exception e) { Set(flow: new UpdateFlowState(UpdatePhase.Failed, Error: Reason(e))); }
        finally { lock (_gate) { _wait = null; } cts.Dispose(); }
    }

    private static string Reason(Exception e) => e switch
    {
        GatewayRpcException r => r.Reason,
        GatewayDisconnectedException or GatewayConnectException => "lost the connection",
        _ => e.Message.ReplaceLineEndings(" ").Trim(),
    };

    private HermesUpdateClient Client() => client() ?? throw new GatewayDisconnectedException($"Not connected to {Label}");

    private async Task RunAsync(CancellationToken ct)
    {
        // 1. Running chats are never interrupted: wait until none are left.
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var work = await Client().ActiveWorkAsync(ct).ConfigureAwait(false);
            if (work.Count == 0) break;
            Set(flow: new UpdateFlowState(UpdatePhase.WaitingForChats, Running: work.Count, RunningAreChats: work.Units.All(u => u.IsChat)));
            await _delay(_timings.PollChats, ct).ConfigureAwait(false);
        }
        ct.ThrowIfCancellationRequested();

        // 2. Start. From here the gateway owns the update; Cancel is the gateway's cancel route, not ours.
        lock (_gate) { _started = true; }
        var start = await Client().StartAsync().ConfigureAwait(false);
        if (!start.Ok)
        {
            Set(flow: new UpdateFlowState(UpdatePhase.Failed, Error: start.Message ?? "Update not available on this machine.", Command: start.Command));
            return;
        }
        lock (_gate) { _actionId = start.ActionId; }
        Set(flow: new UpdateFlowState(UpdatePhase.Updating, Progress: UpdateWording.Started));
        await FollowAsync().ConfigureAwait(false);
    }

    /// <summary>Follows the update's status until it ends. The gateway restarts partway: its status route stops answering
    /// (<see cref="UpdatePhase.Reconnecting"/>, not an error) and the follow carries on when it is back.</summary>
    private async Task FollowAsync()
    {
        var actionMax = Polls(_timings.ActionMax);
        var returnMax = Polls(_timings.ReturnMax);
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
            if (reconnecting) { reconnecting = false; polls = 0; max = actionMax; }
            if (actionId is not null && status.ActionId is not null && status.ActionId != actionId)
            {
                Set(flow: new UpdateFlowState(UpdatePhase.Failed, Error: UpdateWording.UpdateFailed));
                return;
            }
            if (status.Cancelling || _cancelAsked) observedCancel = true;
            Set(flow: new UpdateFlowState(UpdatePhase.Updating, Running: status.ActiveWork.Count, RunningAreChats: status.ActiveWork.All(u => u.IsChat),
                Progress: status.WaitingForIdle ? null : status.LastLine ?? UpdateWording.Updating, CanCancel: status.CanCancel && !status.Cancelling && !_cancelAsked,
                Cancelling: status.Cancelling || _cancelAsked, WaitRemainingSeconds: status.WaitingForIdle ? status.WaitRemainingSeconds : null,
                WaitingForIdle: status.WaitingForIdle));
            if (status.Running || status.Cancelling)
            {
                if (status.WaitingForIdle) polls = 0;
                continue;
            }
            // The update process ended: read the outcome (exit code, the completed marker, or this run's own receipt).
            if (status.Cancelled || observedCancel) { Set(flow: new UpdateFlowState(UpdatePhase.Cancelled, Error: UpdateWording.Cancelled)); await RefreshAsync().ConfigureAwait(false); return; }
            var receipt = status.Receipt;
            var proves = receipt is { Finished: true } && actionId is not null && receipt.ActionId == actionId;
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
        Set(flow: new UpdateFlowState(UpdatePhase.Failed, Error: UpdateWording.NoReturn));
    }

    private int Polls(TimeSpan span) => Math.Max(1, (int)Math.Ceiling(span / _timings.PollStatus));

    private async Task<UpdateStatus?> TryStatusAsync(string? actionId)
    {
        try { return client() is { } http ? await http.StatusAsync(actionId).ConfigureAwait(false) : null; }
        catch (Exception) { return null; }
    }

    /// <summary>Steps a finished, committed run still owes (follow-ups, the user's own action): only this action's receipt counts.</summary>
    internal static string? Owed(UpdateReceipt? receipt, string? actionId)
    {
        if (receipt is null || actionId is null || receipt.ActionId != actionId) return null;
        var parts = new List<string>();
        if (receipt.Followups.Count > 0) parts.Add(UpdateWording.Owed(string.Join(", ", receipt.Followups)));
        if (receipt.UserAction is { Length: > 0 } action) parts.Add(action);
        return parts.Count == 0 ? null : string.Join(' ', parts);
    }

    private async Task FinishAsync(UpdateReceipt? receipt, string? actionId)
    {
        var version = HermesVersion.Short(receipt?.PostVersion);
        Set(flow: new UpdateFlowState(UpdatePhase.Done, Version: version, Note: Owed(receipt, actionId)));
        await RefreshAsync().ConfigureAwait(false);
    }

    /// <summary>After an update ends (any way) the version is read again, now that the flow no longer holds checks back.</summary>
    private async Task RefreshAsync() => await CheckAsync(force: true).ConfigureAwait(false);

    /// <summary>The Cancel button. While waiting for chats nothing has been touched, so it just stops waiting; once the
    /// update has started it is the gateway's cancel route, which refuses (409) after the update began changing files.</summary>
    public async Task CancelAsync()
    {
        string? actionId;
        lock (_gate)
        {
            if (!_started) { _wait?.Cancel(); return; }
            // One press only: the button is gone from the same lock that lets the first press through.
            if (!Flow.CanCancel) return;
            _cancelAsked = true;
            actionId = _actionId;
            Flow = Flow with { CanCancel = false, Cancelling = true };
        }
        Changed?.Invoke();
        try { await Client().CancelAsync(actionId).ConfigureAwait(false); }
        catch (GatewayRpcException e) when (e.Code == 409)
        {
            lock (_gate) { _cancelAsked = false; }
            Set(flow: Flow with { CanCancel = false, Cancelling = false, Error = UpdateWording.CancelUnavailable });
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            lock (_gate) { _cancelAsked = false; }
            Set(flow: Flow with { Cancelling = false, Error = Reason(e) });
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
        catch (Exception e) when (e is not OperationCanceledException)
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
