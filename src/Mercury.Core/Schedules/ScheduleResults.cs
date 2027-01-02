using System.Text.Json;
using System.Text.Json.Nodes;
using Mercury.Core.Gateway;

namespace Mercury.Core.Schedules;

/// <summary>
/// One scheduled run the agent's Hermes filed into its Inbox (<c>inbox.list</c>, <c>gateway/session_inbox.py</c>): the run's
/// own session, which opens as an ordinary chat. <see cref="Unread"/> is that session's shared read watermark, so reading
/// it in another client clears it here too. <see cref="Failed"/> is set only for a failed run nobody has replied in.
/// </summary>
public sealed record ScheduleResult(string SessionId, string JobId, string JobName, DateTimeOffset DeliveredAt, string Preview, bool Unread, bool Running, bool Failed)
{
    /// <summary>What the list and the notice call the run: its job's name, or a plain fallback for a job that had none.</summary>
    public string DisplayName => JobName.Trim() is { Length: > 0 } name ? name : "Scheduled run";

    /// <summary>One <c>inbox.list</c> item; null when it names no session.</summary>
    public static ScheduleResult? Parse(JsonNode? node)
    {
        if (node is not JsonObject o || Str(o, "session_id") is not { Length: > 0 } id) return null;
        return new ScheduleResult(id, Str(o, "job_id") ?? "", Str(o, "job_name") ?? "",
            JsonNumber.Unix(o["delivered_at"]) ?? DateTimeOffset.UnixEpoch, Str(o, "preview") ?? "",
            Bool(o, "unread"), Bool(o, "running"), Bool(o, "failed"));
    }

    private static string? Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    private static bool Bool(JsonObject o, string key) => o[key]?.GetValueKind() == JsonValueKind.True;
}

/// <summary>An agent's Inbox as its Hermes lists it: newest first, and the unread count over the same window.</summary>
public sealed record ScheduleResultsPage(IReadOnlyList<ScheduleResult> Items, int UnreadCount)
{
    public static readonly ScheduleResultsPage Empty = new([], 0);

    /// <summary>The page with one result's read state changed, and the count kept in step.</summary>
    public ScheduleResultsPage WithUnread(string sessionId, bool unread)
    {
        var before = Items.FirstOrDefault(i => i.SessionId == sessionId);
        if (before is null || before.Unread == unread) return this;
        return new([.. Items.Select(i => i.SessionId == sessionId ? i with { Unread = unread } : i)], Math.Max(0, UnreadCount + (unread ? 1 : -1)));
    }
}

/// <summary>
/// <c>inbox.list</c> and <c>inbox.read</c> on one machine's gateway, scoped to an agent like every session method. Only a
/// gateway with the canonical session authority has them; a standalone <c>hermes serve</c>, an older Hermes, or one with
/// <c>dashboard.sessions: legacy</c> answers -32601, which reads as "no Inbox here" (null), never as an error.
/// </summary>
public sealed class ScheduleResultsClient(IGatewayRpc rpc)
{
    /// <summary>The gateway's whole window (<c>LIST_MAX</c>): its unread count covers the newest 200, so asking for all of
    /// them keeps every counted unread result listed.</summary>
    public const int ListLimit = 200;

    public async Task<ScheduleResultsPage?> ListAsync(string profile, CancellationToken ct = default)
    {
        JsonNode? answer;
        try
        {
            answer = await rpc.RequestAsync("inbox.list", Scoped(profile, new JsonObject { ["limit"] = ListLimit }), ct: ct).ConfigureAwait(false);
        }
        catch (GatewayRpcException e) when (e.UnknownMethod) { return null; }
        var items = (answer?["items"] as JsonArray ?? []).Select(ScheduleResult.Parse).OfType<ScheduleResult>()
            .OrderByDescending(i => i.DeliveredAt).ToList();
        return new ScheduleResultsPage(items, JsonNumber.Int(answer?["unread_count"]) ?? items.Count(i => i.Unread));
    }

    /// <summary>Marks one result read or unread; the gateway's answer says which it is now.</summary>
    public async Task<bool> MarkAsync(string profile, string sessionId, bool read, CancellationToken ct = default)
    {
        var answer = await rpc.RequestAsync("inbox.read", Scoped(profile, new JsonObject { ["session_id"] = sessionId, ["read"] = read }), ct: ct).ConfigureAwait(false);
        return answer?["unread"]?.GetValueKind() is JsonValueKind.True or JsonValueKind.False ? answer["unread"]!.GetValue<bool>() : !read;
    }

    // The launch profile is the gateway's own; naming it would only matter on a gateway that serves several.
    private static JsonObject Scoped(string profile, JsonObject p)
    {
        if (profile != Sessions.SessionActions.LaunchProfile) p["profile"] = profile;
        return p;
    }
}

/// <summary>
/// Finds the results worth a notice between two listings of one agent's Inbox, as Hermes desktop does
/// (<c>apps/desktop/src/store/inbox.ts</c>): a run that finishes after the agent's first listing, which is the baseline,
/// so nothing already there notifies at start or after a reconnect. A run first seen still running notifies once it
/// finishes; an older run that scrolls into the window (another was archived) is not news. Only unread runs count:
/// one already read elsewhere needs nobody. Thread-safe.
/// </summary>
public sealed class ScheduleResultsWatch
{
    private sealed class Seen
    {
        public readonly HashSet<string> Settled = [];
        public HashSet<string> Known = [];
        public DateTimeOffset Newest = DateTimeOffset.MinValue;
    }

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Seen> _seen = [];

    /// <summary>The unread runs that finished since the last listing of <paramref name="key"/> (an agent on a machine).</summary>
    public IReadOnlyList<ScheduleResult> Update(string key, IReadOnlyList<ScheduleResult> items)
    {
        lock (_lock)
        {
            var baseline = !_seen.TryGetValue(key, out var seen);
            if (baseline) _seen[key] = seen = new Seen();
            var fresh = new List<ScheduleResult>();
            foreach (var item in items)
            {
                if (item.Running || !seen!.Settled.Add(item.SessionId)) continue;
                if (!baseline && (seen.Known.Contains(item.SessionId) || item.DeliveredAt >= seen.Newest)) fresh.Add(item);
            }
            seen!.Known = [.. items.Select(i => i.SessionId)];
            if (items.Count > 0 && items.Max(i => i.DeliveredAt) is var newest && newest > seen.Newest) seen.Newest = newest;
            return [.. fresh.Where(i => i.Unread)];
        }
    }

    /// <summary>The agent is gone from view (its machine has no Inbox): its next listing is a new baseline.</summary>
    public void Forget(string key)
    {
        lock (_lock) _seen.Remove(key);
    }
}

/// <summary>The words of a result row and its notice.</summary>
public static class ScheduleResultWording
{
    /// <summary>A notice's text for the results that just arrived for one agent: the run's name and how it ended, or a count.</summary>
    public static string NoticeText(IReadOnlyList<ScheduleResult> fresh)
    {
        if (fresh.Count == 1)
        {
            var one = fresh[0];
            var preview = one.Preview.Trim();
            return one.Failed ? $"{one.DisplayName} failed{(preview.Length > 0 ? ": " + preview : ".")}"
                : preview.Length > 0 ? $"{one.DisplayName}: {preview}" : $"{one.DisplayName} finished.";
        }
        var failed = fresh.Count(r => r.Failed);
        return $"{fresh.Count} new results{(failed > 0 ? $" ({failed} failed)" : "")}: {string.Join(", ", fresh.Select(r => r.DisplayName).Distinct())}";
    }

    /// <summary>The row's preview: how the run ended, or what it is doing.</summary>
    public static string Preview(ScheduleResult result) =>
        result.Running ? "Running…" : result.Preview.Trim() is { Length: > 0 } text ? text : result.Failed ? "The run failed." : "No reply text.";
}
