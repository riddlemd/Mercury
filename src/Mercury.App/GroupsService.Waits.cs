using Mercury.Core.Gateway;
using Mercury.Core.Groups;

namespace Mercury.App;

/// <summary>
/// Waiting on teammates (<c>bot_delivery.list</c>) and Hermes' bot-loop cap beside the group's exchange limit. Rules:
/// <c>docs/collab-groups.md</c> § Waiting on teammates and § Group settings.
/// </summary>
public sealed partial class GroupsService
{
    /// <summary>How often a shown group asks its members' machines what their local deliveries are doing. The call reads small receipt
    /// files on the gateway; a delivery moves on the scale of a turn, so this is often enough and stays light.</summary>
    private static readonly TimeSpan WaitsEvery = TimeSpan.FromSeconds(12);

    private readonly TeammateWaitBook _waitBook = new();
    private readonly Dictionary<string, CancellationTokenSource> _waitLoops = [];

    /// <summary>The deliveries between the group's members on one machine that aren't settled yet, newest first (from the last poll).</summary>
    public IReadOnlyList<MemberWait> Waits(GroupState state) => _waitBook.For(state.Members);

    /// <summary>Did the sender's last poll fail, so its rows are the last ones its gateway answered?</summary>
    public bool WaitStale(MemberView sender) => sender is { HostId: { } h, ProfileName: { } p } && _waitBook.IsStale(h, p);

    /// <summary>Polls a group's waits while its tab is on screen, and stops when it isn't (<paramref name="shown"/> false). Idempotent.</summary>
    public void WatchWaits(string groupKey, bool shown)
    {
        CancellationTokenSource? stop = null, start = null;
        lock (_lock)
        {
            var running = _waitLoops.TryGetValue(groupKey, out var cts);
            if (shown && !running && Volatile.Read(ref _stopped) == 0) _waitLoops[groupKey] = start = new CancellationTokenSource();
            else if (!shown && running) { _waitLoops.Remove(groupKey); stop = cts; }
        }
        stop?.Cancel();
        if (start is null) return;
        var ct = start.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    await PollWaitsAsync(groupKey, ct).ConfigureAwait(false);
                    await Task.Delay(WaitsEvery, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
        });
    }

    private async Task PollWaitsAsync(string groupKey, CancellationToken ct)
    {
        if (Find(groupKey) is not { Entry.Group: not null } state) return;
        // Only connected machines are asked; a machine that went away keeps its last rows until it answers again.
        var changed = await _waitBook.RefreshAsync(state.Members,
            host => _pool.Find(host)?.Service is { State: GatewayState.Connected, Channel: { } channel } ? channel : null, ct).ConfigureAwait(false);
        if (changed) Changed?.Invoke();
    }

    private void StopWaits()
    {
        List<CancellationTokenSource> loops;
        lock (_lock) { loops = [.. _waitLoops.Values]; _waitLoops.Clear(); }
        foreach (var cts in loops) cts.Cancel();
    }

    // ---- Hermes' bot-loop cap (gateway.bot_loop_guard.max_hops) per member agent ----

    /// <summary>A member's cap is re-read after this long: it is a config value, edited rarely.</summary>
    private static readonly TimeSpan HopsFresh = TimeSpan.FromMinutes(2);

    private readonly Dictionary<(string Host, string Profile), (int? Hops, DateTimeOffset At)> _hops = [];

    /// <summary>
    /// Each connected member's Hermes cap on bot-to-bot messages per exchange (<c>GET /api/config</c> of the member's agent), as
    /// (label, machine, cap). A member whose machine isn't connected or can't be read is left out; a null cap means none to warn about.
    /// </summary>
    public async Task<IReadOnlyList<(string Member, string Machine, int? MaxHops)>> BotLoopLimitsAsync(GroupState state, CancellationToken ct = default)
    {
        var reads = state.Members.Select(async v =>
        {
            if (v is not { HostId: { } host, ProfileName: { } profile } || _pool.Find(host) is not { Chats.Agents: { } agents } machine
                || machine.Service?.State != GatewayState.Connected) return ((string, string, int?)?)null;
            lock (_lock)
                if (_hops.TryGetValue((host, profile), out var known) && DateTimeOffset.UtcNow - known.At < HopsFresh) return (v.Member.Label, v.HostLabel ?? machine.Label, known.Hops);
            try
            {
                var hops = await agents.GetBotLoopMaxHopsAsync(profile, ct).ConfigureAwait(false);
                lock (_lock) _hops[(host, profile)] = (hops, DateTimeOffset.UtcNow);
                return (v.Member.Label, v.HostLabel ?? machine.Label, hops);
            }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                // A machine that can't answer now (or an older Hermes without the route) warns about nothing.
                return null;
            }
        });
        var all = await Task.WhenAll(reads).ConfigureAwait(false);
        return [.. all.Where(r => r is not null).Select(r => r!.Value)];
    }
}
