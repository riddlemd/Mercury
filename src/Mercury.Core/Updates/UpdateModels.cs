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

    /// <summary>What the unit is called: its title, else its kind (Hermes desktop's <c>workRowTitle</c> / <c>kindFallbackLabel</c>).</summary>
    public string Label => string.IsNullOrWhiteSpace(Title) ? UpdateWording.KindLabel(Kind) : Title.Trim();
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
    IReadOnlyList<string> Followups, string? UserAction, IReadOnlyList<ReceiptStep>? Steps = null)
{
    /// <summary>The steps of the full receipt that did not go well (empty on the compact summary, which carries none).</summary>
    public IReadOnlyList<ReceiptStep> NotOk => Steps ?? [];

    /// <summary>The run ended (a receipt with outcome <c>running</c>, or without a finish time, proves nothing yet).</summary>
    public bool Finished => !string.IsNullOrEmpty(FinishedAt) && Outcome is "success" or "partial" or "failed" or "refused";
}

/// <summary>One step of the full receipt that did not succeed: its name and the detail the updater recorded.</summary>
public sealed record ReceiptStep(string Name, string? Detail);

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

    /// <summary>The longest gateway drain the log announced (<c>→ default: draining (up to 1885s)...</c>): the gateway is then
    /// away for up to that long before it restarts.</summary>
    public int? DrainSeconds => UpdateParse.Drain(Lines);
}

/// <summary>Reads the update routes' answers. Every field is read by name and defaults when absent (older gateways).</summary>
public static partial class UpdateParse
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

    /// <summary>The receipt route's answer: <c>{receipt, summary}</c>. The summary is the compact form; the full receipt adds the
    /// steps that did not go well, and stands in for what the summary lacks.</summary>
    public static UpdateReceipt? ReceiptRoute(JsonNode? body)
    {
        var o = body as JsonObject;
        var summary = Receipt(o?["summary"]);
        if (o?["receipt"] is not JsonObject full) return summary;
        var steps = (full["steps"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(st => st["ok"] is JsonValue ok && ok.TryGetValue<bool>(out var good) && !good)
            .Select(st => new ReceiptStep(Str(st, "name") ?? "step", Str(st, "detail"))).ToList();
        var post = full["post_update"] is JsonObject p ? Str(p, "version") : null;
        var whole = new UpdateReceipt(Str(full, "outcome"), Str(full, "started_at"), Str(full, "finished_at"), Str(full, "action_id"), post, [], null, steps);
        if (summary is null) return whole;
        return summary with
        {
            Outcome = summary.Outcome ?? whole.Outcome, StartedAt = summary.StartedAt ?? whole.StartedAt, FinishedAt = summary.FinishedAt ?? whole.FinishedAt,
            ActionId = summary.ActionId ?? whole.ActionId, PostVersion = summary.PostVersion ?? whole.PostVersion, Steps = steps,
        };
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"draining[^\n]*?\(up to (\d+)s\)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex DrainLine();

    internal static int? Drain(IEnumerable<string> lines)
    {
        int? best = null;
        foreach (var line in lines)
            if (DrainLine().Match(line) is { Success: true } m && int.TryParse(m.Groups[1].Value, out var n) && n > (best ?? 0)) best = n;
        return best;
    }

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
