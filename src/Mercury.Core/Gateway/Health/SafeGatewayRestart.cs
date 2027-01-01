namespace Mercury.Core.Gateway.Health;

/// <summary>How a safe restart ended: done (a new gateway answered), held back, or asked for but no new gateway came up.</summary>
public enum RestartOutcome { Restarted, NoService, ServiceUnknown, StillBusy, NotBack, SessionsOnly }

/// <summary>
/// Restarts a machine's gateway only when it can come back by itself and nothing is running on it. Hermes's own
/// <c>POST /api/gateway/restart</c> always passes <c>--interrupt</c> (<c>hermes_cli/web_routers/actions.py</c>), so it drops a running
/// turn, and it has no gentler form; Mercury therefore waits for the gateway to be idle and asks again right before it calls.
/// Without a service supervisor a restart stops the gateway and nothing starts it again (Hermes's session relay then starts a stand-in
/// with no platforms and no scheduler), so that case, and a machine whose supervisor can't be read, are held back.
/// The call only starts the restart: the old gateway keeps answering while it winds down, so a restart counts as done once a read
/// shows a gateway with a different pid (or, with no pid to compare, one that answers on a later look).
/// </summary>
public sealed class SafeGatewayRestart(Func<CancellationToken, Task<GatewayFacts>> read, Func<CancellationToken, Task> restart, Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;

    /// <summary>How long to wait between looks at a busy gateway.</summary>
    public TimeSpan Poll { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>How many looks at a busy gateway before giving up.</summary>
    public int MaxPolls { get; set; } = 120;

    /// <summary>How many looks, <see cref="Poll"/> apart, for a new gateway after the restart was asked for (about three minutes).</summary>
    public int MaxBackPolls { get; set; } = 36;

    public Func<IDisposable>? HoldReconnect { get; set; }

    /// <summary>Starts the full gateway, replacing the sessions-only stand-in (<c>POST /api/gateway/start</c>): the recovery when only the
    /// stand-in answered. Unset: a sessions-only answer ends the restart as <see cref="RestartOutcome.SessionsOnly"/>.</summary>
    public Func<CancellationToken, Task>? StartGateway { get; set; }

    /// <summary>How long only a sessions-only gateway may answer before it is given up on (the relay's stand-in doesn't hand over by itself).</summary>
    public TimeSpan SessionsOnlyWait { get; set; } = TimeSpan.FromSeconds(90);

    internal static int StandInLooks(TimeSpan wait, TimeSpan poll) => poll <= TimeSpan.Zero ? int.MaxValue : (int)Math.Max(1, Math.Ceiling(wait / poll));

    /// <summary>Called with a plain-words status while it waits.</summary>
    public Action<string>? Progress { get; set; }

    public async Task<RestartOutcome> RunAsync(CancellationToken ct = default)
    {
        var facts = await read(ct).ConfigureAwait(false);
        for (var polls = 0; ; polls++)
        {
            // The supervisor is checked on every look: a service removed while waiting must not be restarted into.
            if (facts.Supervision == GatewaySupervision.None) return RestartOutcome.NoService;
            if (facts.Supervision == GatewaySupervision.Unknown) return RestartOutcome.ServiceUnknown;
            if (!facts.Busy) break;
            if (polls >= MaxPolls) return RestartOutcome.StillBusy;
            // Busy with no count reported still means one chat is running.
            var running = Math.Max(facts.ActiveAgents, 1);
            Progress?.Invoke(running == 1 ? "Waiting for 1 running chat to finish…" : $"Waiting for {running} running chats to finish…");
            await _delay(Poll, ct).ConfigureAwait(false);
            facts = await read(ct).ConfigureAwait(false);
        }
        var oldPid = facts.GatewayPid;
        // From the ask until the wait ends, Mercury's own socket stays out of the restart gap (see GatewayService.HoldReconnect).
        using var hold = HoldReconnect?.Invoke();
        await restart(ct).ConfigureAwait(false);
        var back = await NewGatewayAsync(read, _delay, Poll, MaxBackPolls, oldPid, Progress, ct, StandInLooks(SessionsOnlyWait, Poll)).ConfigureAwait(false);
        if (back == GatewayBack.SessionsOnly && StartGateway is { } start)
        {
            // Only the stand-in answered: start the full gateway in its place, the reconnect still held (another restart would only
            // hand the relay the same chance).
            await start(ct).ConfigureAwait(false);
            back = await NewGatewayAsync(read, _delay, Poll, MaxBackPolls, oldPid, Progress, ct, StandInLooks(SessionsOnlyWait, Poll)).ConfigureAwait(false);
        }
        return back switch
        {
            GatewayBack.Whole => RestartOutcome.Restarted,
            GatewayBack.SessionsOnly => RestartOutcome.SessionsOnly,
            _ => RestartOutcome.NotBack,
        };
    }

    /// <summary>
    /// After a restart was asked for: <see cref="GatewayBack.Whole"/> once a new full gateway answers, <see cref="GatewayBack.SessionsOnly"/> when
    /// only the stand-in Hermes's session relay starts (<c>gateway run --sessions-only</c>: no platforms, so no api_server) answered by the
    /// end, else <see cref="GatewayBack.None"/>. The stand-in holds the gateway lock, so its new pid is not the restart's doing.
    /// </summary>
    internal static async Task<GatewayBack> NewGatewayAsync(Func<CancellationToken, Task<GatewayFacts>> read, Func<TimeSpan, CancellationToken, Task> delay,
        TimeSpan poll, int maxBackPolls, int? oldPid, Action<string>? progress, CancellationToken ct, int maxStandInLooks = int.MaxValue)
    {
        var standIn = false;
        var standInLooks = 0;
        for (var polls = 0; polls < maxBackPolls; polls++)
        {
            progress?.Invoke("Waiting for the gateway to come back…");
            await delay(poll, ct).ConfigureAwait(false);
            GatewayFacts now;
            try { now = await read(ct).ConfigureAwait(false); }
            // No answer means the old gateway is gone and the new one isn't up yet.
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { continue; }
            if (!now.Running) continue;
            standIn = now.SessionsOnly;
            if (standIn)
            {
                progress?.Invoke("Waiting for the full gateway (only a sessions-only one answers)…");
                // A stand-in that is still all that answers after this long isn't going to hand over by itself.
                if (++standInLooks >= maxStandInLooks) return GatewayBack.SessionsOnly;
                continue;
            }
            // Both pids known: only a different one is a new gateway. Otherwise the first look is likely still the old gateway winding
            // down, and an answer on a later look is the best evidence.
            var isNew = oldPid is { } before && now.GatewayPid is { } after ? before != after : polls >= 1;
            if (isNew) return GatewayBack.Whole;
        }
        return standIn ? GatewayBack.SessionsOnly : GatewayBack.None;
    }
}

/// <summary>What a wait for the restarted gateway found.</summary>
internal enum GatewayBack { None, SessionsOnly, Whole }
