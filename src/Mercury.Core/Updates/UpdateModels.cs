using System.Text.Json.Nodes;

namespace Mercury.Core.Updates;

/// <summary><c>GET /api/hermes/update/check</c>: what a machine's Hermes says about its own version and whether it is
/// behind. <see cref="Behind"/> is null when the update source could not be reached or counted
/// (<see cref="CheckRan"/> false: the gateway answered <c>behind: null</c>).</summary>
public sealed record UpdateCheck(
    string? InstallMethod, string? Current, bool CheckRan, int? Behind, bool UpdateAvailable, bool CanApply,
    string? Channel, string? Branch, string? SourceVersion, string? RollbackTo, string? Held, bool ChannelSelectable,
    string? UpdateCommand, string? Message);

/// <summary>One thing that would hold an update's pause: a running chat, a subagent, a scheduled task, a background command.</summary>
public sealed record ActiveWorkUnit(string Kind, string? Title, string? Profile, bool WaitingForUser)
{
    /// <summary>A chat turn (as opposed to a task or command).</summary>
    public bool IsChat => Kind is "chat" or "session" or "managed";
}

/// <summary><c>GET /api/hermes/update/active-work</c>.</summary>
public sealed record ActiveWork(IReadOnlyList<ActiveWorkUnit> Units)
{
    public int Count => Units.Count;
}

/// <summary>The compact receipt of an update run (<c>summary</c> of <c>GET /api/hermes/update/receipt</c>, and the
/// <c>receipt</c> of the action status).</summary>
public sealed record UpdateReceipt(
    string? Outcome, string? StartedAt, string? FinishedAt, string? ActionId, string? PostVersion,
    IReadOnlyList<string> Followups, string? UserAction)
{
    /// <summary>The run ended (a receipt with outcome <c>running</c>, or without a finish time, proves nothing yet).</summary>
    public bool Finished => !string.IsNullOrEmpty(FinishedAt) && Outcome is "success" or "partial" or "failed" or "refused";
}

/// <summary><c>POST /api/hermes/update</c>'s answer: started (with its action id), already running, or refused with a
/// message and the command to run by hand (empty when the machine's updates are owned elsewhere).</summary>
public sealed record UpdateStart(bool Ok, string? ActionId, bool AlreadyRunning, string? Message, string? Command);

/// <summary><c>POST /api/hermes/update/cancel</c>'s answer.</summary>
public sealed record UpdateCancel(bool Ok, bool PendingExit);

/// <summary><c>GET /api/actions/hermes-update/status</c>: the running (or last) update's log tail and wait state.</summary>
public sealed record UpdateStatus(
    bool Running, int? ExitCode, string? ActionId, IReadOnlyList<string> Lines, bool WaitingForIdle, bool CanCancel,
    bool Cancelling, bool Cancelled, int? WaitRemainingSeconds, IReadOnlyList<ActiveWorkUnit> ActiveWork, UpdateReceipt? Receipt)
{
    /// <summary>The marker the updater writes when its action finished, surviving the gateway's restart.</summary>
    public bool CompletedMarker => ActionId is { Length: > 0 } id && Lines.Any(l => l == $"=== hermes-update completed {id} ===");

    public string? LastLine => Lines.LastOrDefault(l => !string.IsNullOrWhiteSpace(l))?.Trim();
}

/// <summary>Reads the update routes' answers. Every field is read by name and defaults when absent (older gateways).</summary>
public static class UpdateParse
{
    public static UpdateCheck Check(JsonNode? body)
    {
        var o = body as JsonObject ?? [];
        var hasBehind = o.ContainsKey("behind");
        var raw = Int(o, "behind");
        // The gateway sends -1 for "behind by an unknown number of commits" and null for "could not check".
        var checkRan = !hasBehind || o["behind"] is not null;
        return new UpdateCheck(
            Str(o, "install_method"), Str(o, "current_version"), checkRan, raw is >= 0 ? raw : (hasBehind ? null : 0),
            Bool(o, "update_available"), Bool(o, "can_apply"), Str(o, "channel"), Str(o, "branch"), Str(o, "source_version"),
            Str(o, "rollback_to"), Str(o, "held"), Bool(o, "channel_selectable"), Str(o, "update_command"), Str(o, "message"));
    }

    public static ActiveWork Work(JsonNode? body) => new(Units((body as JsonObject)?["active_work"]));

    public static IReadOnlyList<ActiveWorkUnit> Units(JsonNode? node) =>
        [.. (node as JsonArray ?? []).OfType<JsonObject>().Select(u => new ActiveWorkUnit(
            Str(u, "kind") ?? "work", Str(u, "title"), Str(u, "profile"), Bool(u, "waiting_for_user")))];

    public static UpdateReceipt? Receipt(JsonNode? node)
    {
        if (node is not JsonObject o) return null;
        var followups = (o["followups"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(f => Str(f, "step")).Where(s => !string.IsNullOrEmpty(s)).Select(s => s!).ToList();
        var userAction = o["user_action"] is JsonObject ua ? Str(ua, "reason") ?? Str(ua, "step") : null;
        return new UpdateReceipt(Str(o, "outcome"), Str(o, "started_at"), Str(o, "finished_at"), Str(o, "action_id"),
            Str(o, "post_version"), followups, userAction);
    }

    /// <summary>The receipt route's answer: <c>{receipt, summary}</c>; the summary is the compact form.</summary>
    public static UpdateReceipt? ReceiptRoute(JsonNode? body) => Receipt((body as JsonObject)?["summary"]);

    public static UpdateStart Start(JsonNode? body)
    {
        var o = body as JsonObject ?? [];
        return new UpdateStart(Bool(o, "ok"), Str(o, "action_id"), Bool(o, "already_running"), Str(o, "message") ?? Str(o, "error"), Str(o, "update_command"));
    }

    public static UpdateCancel Cancel(JsonNode? body)
    {
        var o = body as JsonObject ?? [];
        return new UpdateCancel(Bool(o, "ok"), Bool(o, "pending_exit"));
    }

    public static UpdateStatus Status(JsonNode? body)
    {
        var o = body as JsonObject ?? [];
        return new UpdateStatus(
            Bool(o, "running"), Int(o, "exit_code"), Str(o, "action_id"),
            [.. (o["lines"] as JsonArray ?? []).Select(l => l?.ToString() ?? "")],
            Bool(o, "waiting_for_idle"), Bool(o, "can_cancel"), Bool(o, "cancelling"), Bool(o, "cancelled"),
            Int(o, "wait_remaining_s"), Units(o["active_work"]), Receipt(o["receipt"]));
    }

    internal static string? Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;

    internal static bool Bool(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    internal static int? Int(JsonObject o, string key) =>
        o[key] is JsonValue v && (v.TryGetValue<int>(out var i) ? (int?)i : v.TryGetValue<double>(out var d) ? (int)d : null) is { } n ? n : null;
}
