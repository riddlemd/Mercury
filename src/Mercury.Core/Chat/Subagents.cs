using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Mercury.Core.Chat;

public enum SubagentStatus { Queued, Running, Completed, Failed, Interrupted, Dispatched }

/// <summary>One delegated child as its <c>subagent.*</c> events describe it (<c>tui_gateway/tool_progress.py</c>).</summary>
public sealed class SubagentState
{
    public const int MaxLines = 24;

    public required string Id { get; init; }
    public string Goal { get; internal set; } = "Subagent";
    public int TaskIndex { get; internal set; }
    public int TaskCount { get; internal set; } = 1;
    public string? DelegationId { get; internal set; }
    public string? ParentId { get; internal set; }
    public int Depth { get; internal set; }
    /// <summary>The model the child runs on, as the gateway names it (<c>anthropic/claude-…</c>); the last non-empty one heard.</summary>
    public string? Model { get; internal set; }
    public SubagentStatus Status { get; internal set; } = SubagentStatus.Queued;
    public int ToolCount { get; internal set; }
    /// <summary>When this client first heard of it: events carry no time, so elapsed time is counted here.</summary>
    public DateTimeOffset StartedAt { get; internal set; }
    public double? DurationSeconds { get; internal set; }
    public string? Summary { get; internal set; }
    /// <summary>The <c>delegate_task</c> call it was spawned under, so that call's card shows it.</summary>
    public string? ToolId { get; internal set; }
    /// <summary>Activity, oldest first: tool lines, progress, thinking, then the summary (at most <see cref="MaxLines"/>).</summary>
    public List<string> Lines { get; } = [];

    public bool Live => Status is SubagentStatus.Queued or SubagentStatus.Running;
    public string? LastLine => Lines.Count > 0 ? Lines[^1] : null;

    /// <summary>The gateway would take instructions now (<c>subagent.list</c>'s <c>accepting_steer</c>); a child past
    /// its last checkpoint refuses them.</summary>
    public bool AcceptingSteer { get; internal set; } = true;

    internal bool LastWasThinking { get; set; }

    /// <summary>Delegations this child already finished: their trailing frames are stale, whatever the row is doing now.</summary>
    internal HashSet<string> Retired { get; } = [];

    /// <summary>A copy the window can read while events keep changing the original.</summary>
    internal SubagentState Copy()
    {
        var copy = new SubagentState
        {
            Id = Id, Goal = Goal, TaskIndex = TaskIndex, TaskCount = TaskCount, DelegationId = DelegationId, ParentId = ParentId,
            Depth = Depth, Model = Model, Status = Status, ToolCount = ToolCount,
            StartedAt = StartedAt, DurationSeconds = DurationSeconds, Summary = Summary, ToolId = ToolId, AcceptingSteer = AcceptingSteer,
        };
        copy.Lines.AddRange(Lines);
        return copy;
    }
}

/// <summary>
/// Folds the parent stream's <c>subagent.*</c> events into one row per child, as the reference client's store does
/// (<c>store/subagents.ts</c>): a finished row ignores later events, and a <c>subagent.complete</c> with a status it
/// doesn't know fails closed.
/// </summary>
public sealed partial class SubagentTracker(Func<DateTimeOffset>? clock = null)
{
    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.Now);
    private readonly List<SubagentState> _rows = [];

    /// <summary>The divider line a continued run puts between the earlier activity and its own.</summary>
    public const string ContinuedLine = "— Continued —";

    public IReadOnlyList<SubagentState> All => _rows;

    // Finished tasks of background delegations, from subagent.list (outcomes, and the failed delegations with their errors):
    // a card settles from these after a process reload emptied the live list.
    private readonly Dictionary<(string Delegation, int Task), (SubagentStatus Status, string? Error)> _outcomes = [];

    /// <summary>How one task of a background delegation ended, when the gateway said; null while it runs or nobody knows.</summary>
    public (SubagentStatus Status, string? Error)? Outcome(string delegationId, int taskIndex) =>
        _outcomes.TryGetValue((delegationId, taskIndex), out var o) ? o : null;

    /// <summary>Records <c>subagent.list</c>'s <c>outcomes</c> and <c>delegations</c> (failed tasks, with why); true when any is new.
    /// Older gateways send neither.</summary>
    public bool Settle(JsonArray? outcomes, JsonArray? failed)
    {
        var changed = false;
        foreach (var node in outcomes ?? [])
            if (node is JsonObject o && Str(o, "delegation_id") is { } d && Int(o, "task_index") is { } i)
                changed |= Record(d, i, Terminal(Str(o, "status")), null);
        foreach (var node in failed ?? [])
            if (node is JsonObject f && Str(f, "delegation_id") is { } d)
                changed |= Record(d, Int(f, "task_index") ?? 0, Terminal(Str(f, "status") ?? "failed"), Str(f, "error"));
        // A child this window watched, gone from the live list after a reload, ends as the gateway says instead of "ran in the background".
        foreach (var row in _rows.Where(r => r.Status == SubagentStatus.Dispatched && r.DelegationId is not null))
            if (Outcome(row.DelegationId!, row.TaskIndex) is { } ended)
            {
                row.Status = ended.Status;
                if (ended.Error is { } why && row.Summary is null) row.Summary = Compact(why, 220);
                row.Retired.Add(row.DelegationId!);
                changed = true;
            }
        return changed;
    }

    private bool Record(string delegation, int task, SubagentStatus status, string? error)
    {
        if (_outcomes.TryGetValue((delegation, task), out var known) && known.Status == status && (error is null || known.Error == error)) return false;
        _outcomes[(delegation, task)] = (status, error ?? (_outcomes.TryGetValue((delegation, task), out var k) ? k.Error : null));
        return true;
    }

    public SubagentState? Find(string id) => _rows.Find(r => r.Id == id);

    /// <summary>Applies one event; the row it touched, or null for an event that changed nothing.</summary>
    /// <param name="toolId">The <c>delegate_task</c> call running when a new child appears.</param>
    public SubagentState? Apply(string type, JsonObject? p, string? toolId = null)
    {
        if (!type.StartsWith("subagent.", StringComparison.Ordinal) || p is null) return null;
        var goal = Str(p, "goal");
        var index = Int(p, "task_index") ?? 0;
        var id = Str(p, "subagent_id") ?? $"{Str(p, "parent_id")}:{index}:{goal}";
        var row = Find(id);
        if (row is null)
        {
            row = new SubagentState { Id = id, StartedAt = _clock(), ToolId = toolId };
            _rows.Add(row);
        }
        else
        {
            var delegation = Str(p, "delegation_id");
            // A late frame of a run that already finished must not touch the row, finished or not.
            if (delegation is not null && row.Retired.Contains(delegation)) return null;
            if (!row.Live && row.Status != SubagentStatus.Dispatched)
            {
                // delegate_task action='continue' runs a finished child again under the same subagent_id and a new
                // delegation_id; its spawn_requested names none (the id is stamped after the build), so a spawn
                // request after a completion is always a new run. Anything else needs a delegation we haven't seen
                // (the row's own, once finished, is retired above) and a row that knew its delegation.
                var rerun = type == "subagent.spawn_requested" || (delegation is not null && row.DelegationId is not null);
                if (!rerun) return null;
                Revive(row, type == "subagent.spawn_requested" ? SubagentStatus.Queued : SubagentStatus.Running, _clock());
            }
        }
        row.Goal = goal ?? row.Goal;
        row.TaskIndex = index;
        row.TaskCount = Int(p, "task_count") ?? row.TaskCount;
        row.DelegationId = Str(p, "delegation_id") ?? row.DelegationId;
        row.ParentId = Str(p, "parent_id") ?? row.ParentId;
        row.Depth = Int(p, "depth") ?? row.Depth;
        row.Model = Str(p, "model") ?? row.Model;
        row.ToolCount = Int(p, "tool_count") ?? row.ToolCount;
        switch (type)
        {
            case "subagent.spawn_requested":
                break;
            case "subagent.complete":
                row.Status = Terminal(Str(p, "status"));
                if (row.DelegationId is { } finished) row.Retired.Add(finished);
                row.DurationSeconds = JsonNumber.Read(p["duration_seconds"]);
                row.Summary = Str(p, "summary")
                    ?? (Str(p, "status") == "timeout" && row.DurationSeconds is { } d ? $"Timed out after {Math.Round(d)}s" : null);
                if (row.Summary is { } summary) AddLine(row, Compact(summary, 220), thinking: false);
                break;
            default:
                row.Status = SubagentStatus.Running;
                if (type == "subagent.tool" && Str(p, "tool_name") is { } tool)
                    AddLine(row, ToolLine(tool, Str(p, "tool_preview") ?? Str(p, "text")), thinking: false);
                // A start's text is the goal again, which the row already shows.
                else if (Str(p, "text") is { } text && Compact(text, 220) is { Length: > 0 } line && !(type == "subagent.start" && text == row.Goal))
                    AddLine(row, line, thinking: type == "subagent.thinking");
                break;
        }
        return row;
    }

    /// <summary>
    /// Brings the rows in line with <c>subagent.list</c> (a chat reopened or a socket back): children it lists are
    /// added or updated, a live row it no longer lists finished where nothing watched it. A finished row keeps what
    /// its own completion said.
    /// </summary>
    /// <param name="toolFor">The <c>delegate_task</c> call a top-level goal belongs to, for a child first heard of here.</param>
    public bool Reconcile(JsonArray? snapshot, Func<string, string?>? toolFor = null)
    {
        // No list is no news; only a real list may say a child is gone.
        if (snapshot is null) return false;
        var changed = false;
        var seen = new HashSet<string>();
        foreach (var node in snapshot)
        {
            if (node is not JsonObject p || Str(p, "subagent_id") is not { } id) continue;
            seen.Add(id);
            var row = Find(id);
            var goal = Str(p, "goal") ?? row?.Goal ?? "Subagent";
            var depth = Int(p, "depth") ?? row?.Depth ?? 0;
            if (row is null)
            {
                var started = JsonNumber.Read(p["started_at"]) is { } at and > 0 ? DateTimeOffset.FromUnixTimeMilliseconds((long)(at * 1000)) : _clock();
                row = new SubagentState { Id = id, StartedAt = started, ToolId = depth == 0 ? toolFor?.Invoke(goal) : null };
                _rows.Add(row);
            }
            // Lost track of is not finished: what the list says now wins; only a real completion is final, unless
            // the list names a run we haven't seen (a continue) that is going.
            else
            {
                var delegation = Str(p, "delegation_id");
                var status = Str(p, "status")?.ToLowerInvariant();
                if (delegation is not null && row.Retired.Contains(delegation)) continue;
                if (!row.Live && row.Status != SubagentStatus.Dispatched)
                {
                    var going = status is null or "queued" or "running" or "active" or "pending";
                    if (!going || delegation is null || row.DelegationId is null) continue;
                    var at = JsonNumber.Read(p["started_at"]) is { } secs and > 0 ? DateTimeOffset.FromUnixTimeMilliseconds((long)(secs * 1000)) : _clock();
                    Revive(row, SubagentStatus.Running, at);
                }
            }
            row.Goal = goal;
            row.Depth = depth;
            row.ParentId = Str(p, "parent_id") ?? row.ParentId;
            row.DelegationId = Str(p, "delegation_id") ?? row.DelegationId;
            row.Model = Str(p, "model") ?? row.Model;
            row.ToolCount = Int(p, "tool_count") ?? row.ToolCount;
            row.AcceptingSteer = p["accepting_steer"]?.GetValueKind() != JsonValueKind.False;
            row.Status = Str(p, "status")?.ToLowerInvariant() switch
            {
                "queued" => SubagentStatus.Queued,
                null or "running" or "active" or "pending" => SubagentStatus.Running,
                var other => Terminal(other),
            };
            if (!row.Live && row.DelegationId is { } ended) row.Retired.Add(ended);
            if (row.Lines.Count == 0 && Str(p, "last_tool") is { } tool) AddLine(row, ToolLine(tool, null), thinking: false);
            changed = true;
        }
        foreach (var lost in _rows.Where(r => r.Live && !seen.Contains(r.Id)))
        {
            lost.Status = SubagentStatus.Dispatched;
            changed = true;
        }
        return changed;
    }

    // A finished child running again: a clean slate for the new run (own timer, summary, tool count), the earlier
    // activity kept above a divider so the row still reads as one child's history.
    private static void Revive(SubagentState row, SubagentStatus status, DateTimeOffset started)
    {
        row.Status = status;
        row.DelegationId = null;
        row.StartedAt = started;
        row.DurationSeconds = null;
        row.Summary = null;
        row.ToolCount = 0;
        row.AcceptingSteer = true;
        if (row.Lines.Count > 0 && row.Lines[^1] != ContinuedLine)
        {
            row.Lines.Add(ContinuedLine);
            if (row.Lines.Count > SubagentState.MaxLines) row.Lines.RemoveAt(0);
        }
        row.LastWasThinking = false;
    }

    /// <summary>Children in tree order: each parent, then its own children, with how deep each sits.</summary>
    public static IReadOnlyList<(SubagentState Row, int Level)> Tree(IReadOnlyList<SubagentState> rows)
    {
        var ids = rows.Select(r => r.Id).ToHashSet();
        var ordered = new List<(SubagentState, int)>();
        void Walk(SubagentState row, int level)
        {
            ordered.Add((row, level));
            foreach (var child in rows.Where(c => c.ParentId == row.Id)) Walk(child, level + 1);
        }
        // A child whose parent isn't listed (finished and dropped) stands at the top rather than vanishing.
        foreach (var root in rows.Where(r => r.ParentId is null || !ids.Contains(r.ParentId))) Walk(root, 0);
        return ordered;
    }

    // A run of reasoning chunks is one changing line, not a line per chunk.
    private static void AddLine(SubagentState row, string line, bool thinking)
    {
        if (thinking && row.Lines.Count > 0 && row.LastWasThinking) row.Lines[^1] = line;
        else row.Lines.Add(line);
        row.LastWasThinking = thinking;
        if (row.Lines.Count > SubagentState.MaxLines) row.Lines.RemoveAt(0);
    }

    /// <summary><c>store/subagents.ts:asStatus</c> for a completion: anything it can't place is a failure.</summary>
    public static SubagentStatus Terminal(string? status) => status?.Trim().ToLowerInvariant() switch
    {
        "completed" or "complete" or "ok" or "success" => SubagentStatus.Completed,
        "interrupted" or "cancelled" or "canceled" => SubagentStatus.Interrupted,
        _ => SubagentStatus.Failed,
    };

    /// <summary><c>Tool Name("preview")</c>, the reference client's activity line for a child's tool call.</summary>
    public static string ToolLine(string tool, string? preview)
    {
        var name = string.Join(' ', tool.Split('_', StringSplitOptions.RemoveEmptyEntries).Select(w => char.ToUpperInvariant(w[0]) + w[1..]));
        return preview is { Length: > 0 } ? $"{name}(\"{Compact(preview, 96)}\")" : name;
    }

    /// <summary>A model id in short: the name without its provider (<c>anthropic/claude-sonnet-4</c> → <c>claude-sonnet-4</c>).</summary>
    public static string ShortModel(string model)
    {
        var trimmed = model.Trim().TrimEnd('/');
        return trimmed[(trimmed.LastIndexOf('/') + 1)..];
    }

    public static string Compact(string text, int max)
    {
        var flat = Spaces().Replace(text, " ").Trim();
        return flat.Length <= max ? flat : flat[..(max - 1)].TrimEnd() + "…";
    }

    private static string? Str(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
    private static int? Int(JsonObject o, string key) => JsonNumber.Long(o[key]) is { } l ? (int)l : null;

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();
}

/// <summary>The end of a child's live transcript (<c>subagent.tail</c>, the last 16 KiB).</summary>
public sealed record SubagentTail(bool Available, string Text, bool Truncated);

/// <summary>One row of a <c>delegate_task</c> call's card.</summary>
public sealed record DelegateRow(string Goal, SubagentStatus Status, string? Model, double? DurationSeconds, string? LastLine,
    DateTimeOffset? StartedAt, string? SubagentId);

/// <summary>The card a <c>delegate_task</c> call shows in its turn (<c>components/assistant-ui/tool/delegate-model.ts</c>):
/// one row per task, live state from the children it spawned, else what the call itself says.</summary>
public static class DelegateCard
{
    public const string ToolName = "delegate_task";

    /// <summary>The rows, or null when the call names no task (a list/steer/stop action), which shows as a plain step.</summary>
    public static IReadOnlyList<DelegateRow>? Rows(ToolPart tool, IEnumerable<SubagentState> subagents,
        Func<string, int, (SubagentStatus Status, string? Error)?>? outcome = null)
    {
        if (tool.Name != ToolName) return null;
        var args = Parse(tool.Args);
        var result = Parse(tool.Result);
        var goals = Goals(args);
        if (goals.Count == 0 && result?["goals"] is JsonArray handed) goals = [.. handed.Select((g, i) => g?.GetValueKind() == JsonValueKind.String ? g.GetValue<string>() : $"Task {i + 1}")];
        if (goals.Count == 0) return null;
        var mine = subagents.Where(s => s.ToolId == tool.ToolId && s.Depth == 0).ToList();
        var settled = result?["results"] as JsonArray;
        var rows = new List<DelegateRow>();
        for (var i = 0; i < goals.Count; i++)
        {
            var goal = goals[i];
            var live = mine.Find(s => s.TaskIndex == i && s.Goal == goal) ?? mine.Find(s => s.TaskIndex == i) ?? mine.Find(s => s.Goal == goal);
            if (live is not null)
            {
                mine.Remove(live);
                rows.Add(new DelegateRow(goal, live.Status, live.Model, live.DurationSeconds, live.LastLine, live.StartedAt, live.Id));
                continue;
            }
            if (settled?.ElementAtOrDefault(i) is JsonObject done)
            {
                var ok = Str(done, "status") is "ok" or "completed" or "complete" or "success";
                rows.Add(new DelegateRow(goal, ok ? SubagentStatus.Completed : SubagentStatus.Failed, Str(done, "model"),
                    JsonNumber.Read(done["duration_seconds"]), Str(done, "summary") is { } s ? SubagentTracker.Compact(s, 220) : null, null, null));
                continue;
            }
            // A background delegation's task the gateway says has finished (subagent.list outcomes): settled, not "ran in the background".
            if (tool.Status != ToolStatus.Running && outcome is not null && UnitOf(result, i) is { } unit && outcome(unit, i) is { } ended)
            {
                rows.Add(new DelegateRow(goal, ended.Status, null, null, ended.Error is { } why ? SubagentTracker.Compact(why, 220) : null, null, null));
                continue;
            }
            // No child heard from: still starting while the call runs; afterwards it ran where nothing watched.
            rows.Add(new DelegateRow(goal, tool.Status == ToolStatus.Running ? SubagentStatus.Running : SubagentStatus.Dispatched, null, null, null, null, null));
        }
        return rows;
    }

    // The delegation a task was dispatched under: its unit's id when the call was split (units[].task_indexes), else the call's.
    private static string? UnitOf(JsonNode? result, int task)
    {
        if (result is not JsonObject r || Str(r, "status") != "dispatched") return null;
        foreach (var unit in r["units"] as JsonArray ?? [])
            if (unit is JsonObject u && (u["task_indexes"] as JsonArray ?? []).Any(t => t is JsonValue v && v.TryGetValue<int>(out var n) && n == task))
                return Str(u, "delegation_id");
        return Str(r, "delegation_id");
    }

    /// <summary>The goals a call names, in task order (empty for a list/steer/stop action).</summary>
    public static IReadOnlyList<string> GoalsOf(ToolPart tool) => tool.Name == ToolName ? Goals(Parse(tool.Args)) : [];

    private static List<string> Goals(JsonNode? args)
    {
        if (args is not JsonObject o) return [];
        if (o["tasks"] is JsonArray tasks && tasks.Count > 0)
            return [.. tasks.Select((t, i) => (t as JsonObject) is { } task && Str(task, "goal") is { } g ? g : $"Task {i + 1}")];
        return Str(o, "goal") is { } goal ? [goal] : [];
    }

    private static JsonNode? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var node = JsonNode.Parse(json);
            // A stored row may hold the JSON as a string.
            return node is JsonValue v && v.TryGetValue<string>(out var inner) ? Parse(inner) : node;
        }
        catch (JsonException) { return null; }
    }

    private static string? Str(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
}
