namespace Mercury.Core.Gateway.Health;

/// <summary>How a safe restart ended: done, or why it was held back.</summary>
public enum RestartOutcome { Restarted, NoService, ServiceUnknown, StillBusy }

/// <summary>
/// Restarts a machine's gateway only when it can come back by itself and nothing is running on it. Hermes's own
/// <c>POST /api/gateway/restart</c> always passes <c>--interrupt</c> (<c>hermes_cli/web_routers/actions.py</c>), so it drops a running
/// turn, and it has no gentler form; Mercury therefore waits for the gateway to be idle and asks again right before it calls.
/// Without a service supervisor a restart stops the gateway and nothing starts it again (Hermes's session relay then starts a stand-in
/// with no platforms and no scheduler), so that case, and a machine whose supervisor can't be read, are held back.
/// </summary>
public sealed class SafeGatewayRestart(Func<CancellationToken, Task<GatewayFacts>> read, Func<CancellationToken, Task> restart, Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;

    /// <summary>How long to wait between looks at a busy gateway.</summary>
    public TimeSpan Poll { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>How many looks at a busy gateway before giving up.</summary>
    public int MaxPolls { get; set; } = 120;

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
        await restart(ct).ConfigureAwait(false);
        return RestartOutcome.Restarted;
    }
}
