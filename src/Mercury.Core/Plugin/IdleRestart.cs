using Mercury.Core.Gateway.Health;
using Mercury.Core.Updates;

namespace Mercury.Core.Plugin;

/// <summary>What is running on a machine now, as far as Mercury can tell: how many units, their names when Hermes lists them, and
/// whether Hermes's own work list answered (<see cref="FromHermes"/>) or only its turn count and Mercury's open chats did.</summary>
public sealed record MachineWork(int Count, IReadOnlyList<string> Labels, bool FromHermes)
{
    public bool Idle => Count == 0;

    /// <summary>
    /// Combines the three views. Hermes's <c>GET /api/hermes/update/active-work</c> (<c>hermes_cli/web_routers/update_wait.py</c>
    /// <c>collect_update_active_work</c>) names every unit the gateway's own restart-when-idle waits for: chat turns from any source
    /// (desktop, Mercury, messaging), running cron jobs (restart-safe ones left out), subagents, watched background processes and queued
    /// completion notices. <c>/api/status</c> <c>gateway_busy</c>/<c>active_agents</c> count turns only. Mercury's own view counts the
    /// chats it has open on the machine that are working (turn, subagents or background processes). The largest count wins, so any view
    /// that sees work holds the restart.
    /// </summary>
    public static MachineWork From(GatewayFacts facts, ActiveWork? hermes, int mercuryWorking)
    {
        // Busy with no count still means one turn runs.
        var turns = facts.Busy ? Math.Max(facts.ActiveAgents, 1) : 0;
        var count = Math.Max(Math.Max(hermes?.Count ?? 0, turns), mercuryWorking);
        return new(count, hermes is null ? [] : [.. hermes.Units.Select(u => u.Label).Distinct(StringComparer.Ordinal)], hermes is not null);
    }

    /// <summary>A look whose work list failed: not proof of idle, so it holds the restart until a later look answers.</summary>
    public static MachineWork Unreadable { get; } = new(1, [], false);
}

/// <summary>How a restart-when-idle ended: done, held back (no service, supervisor unknown), stopped by the person, still busy at the
/// wait's cap, or asked for with no new gateway coming up.</summary>
public enum IdleRestartOutcome { Restarted, NoService, ServiceUnknown, Cancelled, StillBusy, NotBack, PlatformDown }

/// <summary>
/// Restarts a machine's gateway once nothing runs there. Hermes's dashboard route (<c>POST /api/gateway/restart</c>,
/// <c>hermes_cli/web_routers/actions.py</c>) always passes <c>--interrupt</c> and has no wait-for-idle form, so Mercury waits itself:
/// it looks every <see cref="Poll"/> until <see cref="MachineWork"/> is idle, then restarts. The person can cut the wait short
/// (<see cref="RestartNow"/>, which interrupts what runs) or stop it (<see cref="Cancel"/>); after <see cref="WaitCap"/> it stops and
/// reports <see cref="IdleRestartOutcome.StillBusy"/> so the person decides. A gateway without a service supervisor (or one that can't
/// be read) is never restarted: nothing would start it again. A new gateway that answers isn't proof it is whole: the platforms that
/// were serving before the restart are read again, and one that is now parked (its port was still held by the old process) gets one
/// more restart after <see cref="RetryDelay"/>, under the same idle rule, before it ends as <see cref="IdleRestartOutcome.PlatformDown"/>.
/// </summary>
public sealed class IdleRestart(
    Func<CancellationToken, Task<GatewayFacts>> read,
    Func<CancellationToken, Task<ActiveWork?>> hermesWork,
    Func<int> mercuryWork,
    Func<CancellationToken, Task> restart,
    Func<TimeSpan, CancellationToken, Task>? delay = null,
    Func<DateTimeOffset>? clock = null)
{
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly Lock _lock = new();
    private TaskCompletionSource _nudge = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Ask _ask;

    private enum Ask { None, Now, Cancel }

    public TimeSpan Poll { get; set; } = TimeSpan.FromSeconds(5);

    public TimeSpan WaitCap { get; set; } = TimeSpan.FromMinutes(30);

    public int MaxBackPolls { get; set; } = 36;

    /// <summary>Called on each look that finds work running.</summary>
    public Action<MachineWork>? Waiting { get; set; }

    /// <summary>Called right before the restart is asked for.</summary>
    public Action? Restarting { get; set; }

    public Action<string>? Progress { get; set; }

    /// <summary>The supervisor as last read.</summary>
    public RestartPlan Plan { get; private set; }

    public string? ServiceKind { get; private set; }

    /// <summary>What was running on the last busy look.</summary>
    public MachineWork? LastWork { get; private set; }

    /// <summary>Ends the wait and restarts at once (what runs there is interrupted).</summary>
    public void RestartNow() => Request(Ask.Now);

    /// <summary>Ends the wait without restarting.</summary>
    public void Cancel() => Request(Ask.Cancel);

    private void Request(Ask ask)
    {
        TaskCompletionSource nudge;
        lock (_lock)
        {
            // A cancel outranks a restart asked in the same moment: doing nothing is the safe side.
            if (_ask != Ask.Cancel) _ask = ask;
            nudge = _nudge;
        }
        nudge.TrySetResult();
    }

    private Ask Asked { get { lock (_lock) return _ask; } }

    /// <summary>How long after a restart that left a platform parked to wait before the one retry (the old process releases its port).</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How many looks, <see cref="Poll"/> apart, for the platforms to settle after a new gateway answered.</summary>
    public int VerifyPolls { get; set; } = 6;

    /// <summary>Called while the platforms are read after a restart.</summary>
    public Action? Verifying { get; set; }

    /// <summary>Called when a platform stayed down and the one retry is about to wait for its turn.</summary>
    public Action<IReadOnlyList<PlatformBreak>>? Retrying { get; set; }

    /// <summary>A line for the log about the verification.</summary>
    public Action<string>? Log { get; set; }

    /// <summary>The platforms still down when the outcome is <see cref="IdleRestartOutcome.PlatformDown"/>.</summary>
    public IReadOnlyList<PlatformBreak> Broken { get; private set; } = [];

    /// <param name="now">Skip the wait (the person already chose to interrupt); the service check still applies.</param>
    /// <param name="expectedUp">Platforms that must come up although they weren't serving at the look (a person's second try after one failed).</param>
    public async Task<IdleRestartOutcome> RunAsync(bool now = false, CancellationToken ct = default, IReadOnlySet<string>? expectedUp = null)
    {
        Broken = [];
        var (facts, early) = await WaitForIdleAsync(now, ct).ConfigureAwait(false);
        if (early is { } stopped) return stopped;
        // Taken at the look that found the machine idle: a platform already down here isn't the restart's doing.
        IReadOnlySet<string> expected = new HashSet<string>(RestartVerify.UpBefore(facts!).Concat(expectedUp ?? Enumerable.Empty<string>()), StringComparer.Ordinal);
        var outcome = await RestartOnceAsync(facts!, ct).ConfigureAwait(false);
        if (outcome != IdleRestartOutcome.Restarted) return outcome;
        var broken = await VerifyAsync(expected, ct).ConfigureAwait(false);
        if (broken.Count == 0) return IdleRestartOutcome.Restarted;

        Log?.Invoke($"{RestartVerify.Summary(broken)}; restarting once more in {RetryDelay.TotalSeconds:0} s (retry)");
        Retrying?.Invoke(broken);
        await _delay(RetryDelay, ct).ConfigureAwait(false);
        (facts, early) = await WaitForIdleAsync(now, ct).ConfigureAwait(false);
        if (early is not null)
        {
            Broken = broken;
            Log?.Invoke($"no retry: {early}");
            return IdleRestartOutcome.PlatformDown;
        }
        outcome = await RestartOnceAsync(facts!, ct).ConfigureAwait(false);
        if (outcome != IdleRestartOutcome.Restarted) return outcome;
        Broken = await VerifyAsync(expected, ct).ConfigureAwait(false);
        Log?.Invoke(Broken.Count == 0 ? "the platforms came up after the retry" : RestartVerify.Summary(Broken) + " after the retry");
        return Broken.Count == 0 ? IdleRestartOutcome.Restarted : IdleRestartOutcome.PlatformDown;
    }

    // The supervisor and the work are looked at every poll until nothing runs; an outcome comes back instead of the facts when the restart must not happen.
    private async Task<(GatewayFacts? Facts, IdleRestartOutcome? Early)> WaitForIdleAsync(bool now, CancellationToken ct)
    {
        var started = _clock();
        while (true)
        {
            if (Asked == Ask.Cancel) return (null, IdleRestartOutcome.Cancelled);
            var facts = await read(ct).ConfigureAwait(false);
            ServiceKind = facts.ServiceKind;
            // Checked on every look: a service removed while waiting must not be restarted into.
            Plan = facts.Supervision switch
            {
                GatewaySupervision.Installed => RestartPlan.Ready,
                GatewaySupervision.None => RestartPlan.NeedsService,
                _ => RestartPlan.Unknown,
            };
            if (Plan == RestartPlan.NeedsService) return (null, IdleRestartOutcome.NoService);
            if (Plan == RestartPlan.Unknown) return (null, IdleRestartOutcome.ServiceUnknown);
            if (now || Asked == Ask.Now) return (facts, null);
            var work = await WorkAsync(facts, ct).ConfigureAwait(false);
            if (work.Idle) return (facts, null);
            LastWork = work;
            if (_clock() - started >= WaitCap) return (null, IdleRestartOutcome.StillBusy);
            Waiting?.Invoke(work);
            await WaitAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task<IdleRestartOutcome> RestartOnceAsync(GatewayFacts facts, CancellationToken ct)
    {
        Restarting?.Invoke();
        var oldPid = facts.GatewayPid;
        await restart(ct).ConfigureAwait(false);
        return await SafeGatewayRestart.NewGatewayAsync(read, _delay, Poll, MaxBackPolls, oldPid, Progress, ct).ConfigureAwait(false)
            ? IdleRestartOutcome.Restarted : IdleRestartOutcome.NotBack;
    }

    // The platforms that were serving, read until each one has either come up or failed (a platform is still "connecting" for a moment).
    private async Task<IReadOnlyList<PlatformBreak>> VerifyAsync(IReadOnlySet<string> expected, CancellationToken ct)
    {
        Verifying?.Invoke();
        IReadOnlyList<PlatformBreak> broken = [];
        for (var look = 0; look < VerifyPolls; look++)
        {
            GatewayFacts now;
            try { now = await read(ct).ConfigureAwait(false); }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { await _delay(Poll, ct).ConfigureAwait(false); continue; }
            broken = RestartVerify.Broken(expected, now);
            if (!RestartVerify.Pending(expected, now)) break;
            await _delay(Poll, ct).ConfigureAwait(false);
        }
        return broken;
    }

    private async Task<MachineWork> WorkAsync(GatewayFacts facts, CancellationToken ct)
    {
        try { return MachineWork.From(facts, await hermesWork(ct).ConfigureAwait(false), mercuryWork()); }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { return MachineWork.Unreadable; }
    }

    // The poll, cut short when the person presses Restart now or Cancel.
    private async Task WaitAsync(CancellationToken ct)
    {
        Task nudge;
        lock (_lock)
        {
            if (_nudge.Task.IsCompleted) _nudge = new(TaskCreationOptions.RunContinuationsAsynchronously);
            nudge = _nudge.Task;
            if (_ask != Ask.None) return;
        }
        await Task.WhenAny(_delay(Poll, ct), nudge).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
    }
}
