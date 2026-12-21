using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mercury.Core.Chat;

public enum BackgroundProcessState { Running, Exited }

/// <summary>One background process as <c>process.list</c> reports it (<c>terminal(background=true)</c> spawns them).</summary>
/// <param name="Ran">How long it ran, known only when this client watched it exit: the list's uptime keeps counting past the exit.</param>
public sealed record BackgroundProcess(string Id, string Title, BackgroundProcessState State, int? ExitCode,
    DateTimeOffset StartedAt, TimeSpan? Ran, string Output)
{
    public string ShortId => ProcessWording.ShortId(Id) ?? Id;

    /// <summary>Exited with a non-zero code; a missing code is not a failure (the reference client's rule).</summary>
    public bool Failed => ExitCode is not (null or 0);

    /// <summary>Counting up while it runs, frozen at its run time once it exited; null when unknown.</summary>
    public TimeSpan? Elapsed(DateTimeOffset now) => State == BackgroundProcessState.Running ? now - StartedAt : Ran;
}

/// <summary>
/// A chat's background processes, kept in step with the gateway's snapshots the way the reference client's status stack
/// does (<c>store/composer-status.ts</c> <c>reconcileBackgroundProcesses</c>): rows keep their place and flip in place,
/// new ones append, a dismissed id stays gone while the registry still lists it, and a finished row leaves on its own
/// (4 s after a clean exit, 12 s after a failure so its code stays readable).
/// </summary>
public sealed class BackgroundProcessTracker(Func<DateTimeOffset>? clock = null)
{
    public static readonly TimeSpan SuccessLinger = TimeSpan.FromSeconds(4);
    public static readonly TimeSpan FailureLinger = TimeSpan.FromSeconds(12);

    private readonly Func<DateTimeOffset> _now = clock ?? (() => DateTimeOffset.Now);
    private List<BackgroundProcess> _rows = [];
    private readonly HashSet<string> _dismissed = [];
    private readonly Dictionary<string, DateTimeOffset> _finishedAt = [];

    public bool AnyRunning => _rows.Any(r => r.State == BackgroundProcessState.Running);

    /// <summary>The rows to show now; a finished row past its linger leaves first.</summary>
    public IReadOnlyList<BackgroundProcess> Visible()
    {
        Expire();
        return [.. _rows];
    }

    /// <summary>How long until the next finished row leaves, or null with none waiting: when to look again.</summary>
    public TimeSpan? NextExpiry()
    {
        var now = _now();
        TimeSpan? soonest = null;
        foreach (var row in _rows.Where(r => r.State == BackgroundProcessState.Exited))
        {
            var left = _finishedAt[row.Id] + LingerOf(row) - now;
            if (soonest is null || left < soonest) soonest = left;
        }
        return soonest is { } s && s < TimeSpan.Zero ? TimeSpan.Zero : soonest;
    }

    /// <summary>Drops a row for good (until the registry forgets it): a kill that went through, or a lingered-out row.</summary>
    public bool Dismiss(string id)
    {
        if (_rows.RemoveAll(r => r.Id == id) == 0) return false;
        _dismissed.Add(id);
        _finishedAt.Remove(id);
        return true;
    }

    /// <summary>Takes in a <c>process.list</c> answer; true when what the window shows changed. No list leaves the rows alone.</summary>
    public bool Reconcile(JsonArray? list)
    {
        if (list is null) return false;
        var before = _rows;
        var now = _now();
        Expire();

        var fresh = new List<(string Id, JsonObject Entry)>();
        var reported = new HashSet<string>();
        foreach (var entry in list.OfType<JsonObject>())
        {
            if (Text(entry["session_id"]) is not { Length: > 0 } id) continue;
            reported.Add(id);
            if (!_dismissed.Contains(id)) fresh.Add((id, entry));
        }
        // A dismissal only needs remembering while the registry still lists the id.
        _dismissed.IntersectWith(reported);

        var next = new List<BackgroundProcess>();
        foreach (var old in _rows)
            if (fresh.FirstOrDefault(f => f.Id == old.Id) is { Entry: not null } hit)
            {
                fresh.Remove(hit);
                next.Add(Merge(old, hit.Entry, now));
            }
        next.AddRange(fresh.Select(f => Merge(null, f.Entry, now, f.Id)));

        foreach (var id in _finishedAt.Keys.Where(id => next.All(r => r.Id != id)).ToList())
            _finishedAt.Remove(id);
        _rows = next;
        return !before.SequenceEqual(next);
    }

    private BackgroundProcess Merge(BackgroundProcess? old, JsonObject entry, DateTimeOffset now, string? newId = null)
    {
        var id = old?.Id ?? newId!;
        var exited = Text(entry["status"]) == "exited";
        var code = entry["exit_code"] is JsonValue c && c.GetValueKind() == JsonValueKind.Number ? (int?)c.GetValue<double>() : null;
        var title = (Text(entry["command"]) ?? "").Split('\n')[0].Trim();
        var output = Text(entry["output_tail"]) ?? "";
        var uptime = entry["uptime_seconds"] is JsonValue u && u.GetValueKind() == JsonValueKind.Number ? u.GetValue<double>() : 0;
        // The start is fixed when first heard: later uptimes only drift by the poll delay.
        var started = old?.StartedAt ?? now - TimeSpan.FromSeconds(uptime);

        if (!exited)
        {
            _finishedAt.Remove(id);
            return new BackgroundProcess(id, title.Length > 0 ? title : "background process", BackgroundProcessState.Running, null, started, null, output);
        }
        if (!_finishedAt.ContainsKey(id)) _finishedAt[id] = now;
        var ran = old is { State: BackgroundProcessState.Running } ? now - old.StartedAt : old?.Ran;
        return new BackgroundProcess(id, title.Length > 0 ? title : "background process", BackgroundProcessState.Exited, code, started, ran, output);
    }

    private TimeSpan LingerOf(BackgroundProcess row) => row.Failed ? FailureLinger : SuccessLinger;

    private void Expire()
    {
        var now = _now();
        foreach (var row in _rows.Where(r => r.State == BackgroundProcessState.Exited && now - _finishedAt[r.Id] >= LingerOf(r)).ToList())
            Dismiss(row.Id);
    }

    private static string? Text(JsonNode? node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
}
