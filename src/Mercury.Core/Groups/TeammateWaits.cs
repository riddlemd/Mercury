using System.Text.Json;
using System.Text.Json.Nodes;
using Mercury.Core.Gateway;
using Mercury.Core.Sessions;

namespace Mercury.Core.Groups;

/// <summary>Where one of a bot's <c>message_agent</c> deliveries to a teammate on its own machine stands (Hermes <c>BotDeliveryState</c>).</summary>
public enum TeammateWaitState { Queued, Claimed, Working, WaitingOnYou, Failed }

/// <summary>
/// One unsettled delivery a bot sent a teammate on the same gateway: a row of <c>bot_delivery.list</c>
/// (<c>tui_gateway/contracts/groups_bot_relay.py</c> <c>BotDeliveryRow</c>, read by <c>bots/delivery_status.py</c>).
/// <see cref="Target"/> is the teammate's profile name; <see cref="WaitingOn"/> is <c>clarify</c> or <c>approval</c> for
/// <see cref="TeammateWaitState.WaitingOnYou"/>; <see cref="Reason"/> (and maybe <see cref="Error"/>) is set for a failure.
/// </summary>
public sealed record TeammateWait(string DeliveryId, string Target, string TargetHandle, TeammateWaitState State, DateTimeOffset Since,
    string Preview, string? WaitingOn = null, string? Reason = null, string? Error = null)
{
    /// <summary>The teammate may already have acted on it: it must never be sent again without looking first.</summary>
    public bool UnknownOutcome => State == TeammateWaitState.Failed && Reason == "unknown_outcome";

    /// <summary>The row's short status, in the words Hermes Desktop's "Waiting on teammates" strip uses.</summary>
    public string Label => State switch
    {
        TeammateWaitState.Queued => "Queued",
        TeammateWaitState.Claimed => "Picked up",
        TeammateWaitState.Working => "Working on it",
        TeammateWaitState.WaitingOnYou => WaitingOn == "approval" ? "Waiting on you — approve or deny" : "Waiting on you — answer its question",
        _ => UnknownOutcome ? "Outcome unknown" : $"Failed: {TeammateWaits.ReasonText(Reason, Error)}",
    };

    /// <summary>The CSS state of the row's pill.</summary>
    public string Css => State switch
    {
        TeammateWaitState.Queued or TeammateWaitState.Claimed => "queued",
        TeammateWaitState.Working => "working",
        TeammateWaitState.WaitingOnYou => "waiting",
        _ => "failed",
    };
}

/// <summary>One delivery between two members of a group: <see cref="Sender"/> and <see cref="Target"/> index the group's members.</summary>
public sealed record MemberWait(int Sender, int Target, TeammateWait Wait);

/// <summary>
/// <c>bot_delivery.list</c>: a bot's unsettled <c>message_agent</c> deliveries to teammates on its own machine, newest first.
/// Read-only, same machine only (peer deliveries are not in it), and never a reason to resend anything: an unknown outcome
/// means the teammate may have acted. Rules: <c>docs/collab-groups.md</c> § Waiting on teammates.
/// </summary>
public static class TeammateWaits
{
    public const string Method = "bot_delivery.list";

    /// <summary>The rule shown under a row whose outcome is unknown.</summary>
    public const string NeverResend = "Nothing here is ever resent. An unknown outcome means the teammate may already have acted: open its chat before asking again.";

    /// <summary>The sender's deliveries, or null when the gateway predates the method. Other failures throw.</summary>
    public static async Task<IReadOnlyList<TeammateWait>?> ListAsync(IGatewayRpc rpc, string profile, CancellationToken ct = default)
    {
        // The profile routes the call to the sender's own connection; the launch profile is the connection itself (as session.transcript).
        var p = new JsonObject();
        if (profile != SessionActions.LaunchProfile) p["profile"] = profile;
        try { return Parse(await rpc.RequestAsync(Method, p, ct: ct).ConfigureAwait(false)); }
        catch (GatewayRpcException e) when (e.UnknownMethod) { return null; }
    }

    /// <summary>The rows of a <c>bot_delivery.list</c> result. A row with a state this client doesn't know is left out.</summary>
    public static IReadOnlyList<TeammateWait> Parse(JsonNode? result)
    {
        if (result?["deliveries"] is not JsonArray rows) return [];
        var list = new List<TeammateWait>();
        foreach (var row in rows.OfType<JsonObject>())
        {
            if (Text(row["delivery_id"]) is not { } id || Text(row["target"]) is not { } target || StateOf(Text(row["state"])) is not { } state) continue;
            var since = row["since"] is JsonValue v && v.TryGetValue<double>(out var secs) ? DateTimeOffset.FromUnixTimeMilliseconds((long)(secs * 1000)) : DateTimeOffset.MinValue;
            list.Add(new TeammateWait(id, target, Text(row["target_handle"]) ?? target, state, since, Text(row["preview"]) ?? "",
                Text(row["waiting_on"]), Text(row["reason"]), Text(row["error"])));
        }
        return list;
    }

    private static TeammateWaitState? StateOf(string? wire) => wire switch
    {
        "queued" => TeammateWaitState.Queued,
        "claimed" => TeammateWaitState.Claimed,
        "working" => TeammateWaitState.Working,
        "waiting_on_you" => TeammateWaitState.WaitingOnYou,
        "failed" => TeammateWaitState.Failed,
        _ => null,
    };

    private static string? Text(JsonNode? node) =>
        node is JsonValue v && v.GetValueKind() == JsonValueKind.String && v.GetValue<string>().Trim() is { Length: > 0 } s ? s : null;

    // Plain words for the typed failure reasons (bots/failure_reasons.py), as Hermes Desktop says them.
    private static readonly Dictionary<string, string> Reasons = new()
    {
        ["provider_auth_or_access"] = "its model provider rejected the key",
        ["provider_quota_limit"] = "its provider is out of credits",
        ["provider_rate_limit"] = "its provider is rate-limiting",
        ["provider_server_error"] = "its provider is unreachable",
        ["missing_config"] = "it has no model set up",
        ["model_unavailable"] = "its model is unavailable",
        ["context_overflow"] = "its context is full",
        ["runtime_offline"] = "it is offline",
        ["queued_expired"] = "it never picked it up",
        ["delivery_timeout"] = "timed out",
        ["agent_blocked"] = "it is blocked",
        ["cancelled"] = "cancelled",
    };

    /// <summary>A failure's reason in plain words; an unnamed one shows the owner's own error line, never the raw code.</summary>
    public static string ReasonText(string? reason, string? error) =>
        reason is { } r && Reasons.TryGetValue(r, out var text) ? text : error?.Trim() is { Length: > 0 } e ? e : "unknown error";

    /// <summary>
    /// The deliveries between members of one group: each member's rows (by member index; a member never read has none) whose
    /// target is another member on the sender's own machine. Deliveries to agents outside the group are not the group's business.
    /// Newest first.
    /// </summary>
    public static IReadOnlyList<MemberWait> ForGroup(IReadOnlyList<MemberView> members, Func<int, IReadOnlyList<TeammateWait>?> rowsOf)
    {
        var list = new List<MemberWait>();
        for (var s = 0; s < members.Count; s++)
        {
            var sender = members[s];
            if (sender.HostId is null || rowsOf(s) is not { } rows) continue;
            foreach (var row in rows)
            {
                var t = IndexOfLocal(members, sender.HostId, row.Target, s);
                if (t >= 0) list.Add(new MemberWait(s, t, row));
            }
        }
        return [.. list.OrderByDescending(w => w.Wait.Since)];
    }

    /// <summary>Does the member have a teammate in the group on its own machine? Only then can it have deliveries to list.</summary>
    public static bool HasLocalTeammate(IReadOnlyList<MemberView> members, int index) =>
        members[index].HostId is { } host && members.Where((m, i) => i != index && m.HostId == host && m.ProfileName is not null).Any();

    private static int IndexOfLocal(IReadOnlyList<MemberView> members, string hostId, string profile, int sender)
    {
        for (var i = 0; i < members.Count; i++)
            if (i != sender && members[i].HostId == hostId && string.Equals(members[i].ProfileName, profile, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }
}

/// <summary>
/// The last <c>bot_delivery.list</c> answer of each agent (machine, profile), kept between polls. A poll that fails keeps the last
/// rows and marks them stale (Hermes' own strip does the same: a shorter list would drop a delivery still pending); a machine whose
/// gateway predates the method is not asked again. Thread-safe.
/// </summary>
public sealed class TeammateWaitBook
{
    private readonly Lock _lock = new();
    private readonly Dictionary<(string Host, string Profile), IReadOnlyList<TeammateWait>> _rows = [];
    private readonly HashSet<(string Host, string Profile)> _stale = [];
    private readonly HashSet<string> _unsupported = new(StringComparer.Ordinal);

    /// <summary>Asks each member that has a teammate of the group on its machine for its deliveries. True when anything shown changed.</summary>
    /// <param name="rpcOf">The connection to a machine by id; null when it isn't connected (its last rows stay, not stale).</param>
    public async Task<bool> RefreshAsync(IReadOnlyList<MemberView> members, Func<string, IGatewayRpc?> rpcOf, CancellationToken ct = default)
    {
        var asks = new List<Task<bool>>();
        for (var i = 0; i < members.Count; i++)
        {
            var m = members[i];
            if (m is not { HostId: { } host, ProfileName: { } profile, Online: true } || !TeammateWaits.HasLocalTeammate(members, i)) continue;
            lock (_lock) if (_unsupported.Contains(host)) continue;
            if (rpcOf(host) is not { } rpc) continue;
            asks.Add(AskAsync(rpc, host, profile, ct));
        }
        var done = await Task.WhenAll(asks).ConfigureAwait(false);
        return done.Any(changed => changed);
    }

    private async Task<bool> AskAsync(IGatewayRpc rpc, string host, string profile, CancellationToken ct)
    {
        var key = (host, profile);
        try
        {
            var rows = await TeammateWaits.ListAsync(rpc, profile, ct).ConfigureAwait(false);
            lock (_lock)
            {
                var wasStale = _stale.Remove(key);
                if (rows is null)
                {
                    // An older gateway: nothing to show for this machine, now or later.
                    _unsupported.Add(host);
                    foreach (var k in _rows.Keys.Where(k => k.Host == host).ToList()) _rows.Remove(k);
                    return true;
                }
                var same = _rows.TryGetValue(key, out var old) && old.SequenceEqual(rows);
                _rows[key] = rows;
                return !same || wasStale;
            }
        }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException or TimeoutException)
        {
            lock (_lock) return _rows.ContainsKey(key) && _stale.Add(key);
        }
    }

    /// <summary>Does this machine's gateway answer <c>bot_delivery.list</c>? False only once it said it doesn't know the method.</summary>
    public bool Supported(string hostId) { lock (_lock) return !_unsupported.Contains(hostId); }

    /// <summary>The last rows of one agent; null when it was never read.</summary>
    public IReadOnlyList<TeammateWait>? RowsOf(string hostId, string profile) { lock (_lock) return _rows.GetValueOrDefault((hostId, profile)); }

    /// <summary>Did the agent's last poll fail (its rows are the last ones the gateway answered)?</summary>
    public bool IsStale(string hostId, string profile) { lock (_lock) return _stale.Contains((hostId, profile)); }

    /// <summary>The deliveries between the group's members, from the last answers (<see cref="TeammateWaits.ForGroup"/>).</summary>
    public IReadOnlyList<MemberWait> For(IReadOnlyList<MemberView> members) =>
        TeammateWaits.ForGroup(members, i => members[i] is { HostId: { } h, ProfileName: { } p } ? RowsOf(h, p) : null);
}
