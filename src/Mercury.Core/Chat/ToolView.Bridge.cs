using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Mercury.Core.Chat;

/// <summary>How a person says what a <c>process_manage</c> call does (Hermes <c>tools/process_manage_tool.py</c>): shared by the
/// step's title and the activity strip, so the two never disagree.</summary>
public static class ProcessWording
{
    /// <summary>The title while the call runs and after it ran.</summary>
    public static (string Doing, string Done) Titles(string? action) => action switch
    {
        "wait" => ("Waiting for a background process", "Waited for a background process"),
        "poll" or "log" => ("Checking a background process", "Checked a background process"),
        "kill" => ("Stopping a background process", "Stopped a background process"),
        "write" or "submit" => ("Sending input to a background process", "Sent input to a background process"),
        "close" => ("Closing a background process's input", "Closed a background process's input"),
        "handoff" => ("Handing off a background process", "Handed off a background process"),
        "list" => ("Listing background processes", "Listed background processes"),
        _ => ("Managing a background process", "Managed a background process"),
    };

    /// <summary>A process id short enough for a header: <c>proc_a38aa0808bba</c> → <c>proc_a38…</c>.</summary>
    public static string? ShortId(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null : id.Trim() is { Length: > 9 } full ? full[..8] + "…" : id.Trim();
}

public static partial class ToolViews
{
    private static readonly Regex s_waitCap = WaitCap();

    [GeneratedRegex(@"clamped to configured limit of (\d+)s")]
    private static partial Regex WaitCap();

    // ---- bridge tools

    // A bridge tool_call is the call(s) it runs: one is that tool's own step; several are one step with a row per call.
    private static ToolView BridgeStep(ToolPart tool, IReadOnlyList<ToolPart> parts, string? inlineDiff)
    {
        if (parts.Count == 1) return For(parts[0], inlineDiff);
        var record = Parse(tool.Result) as JsonObject ?? [];
        var steps = parts.Select(p => For(p)).ToList();
        var running = tool.Status == ToolStatus.Running;
        var failed = parts.Count(p => p.Status == ToolStatus.Failed);
        return new ToolView
        {
            Title = $"{steps[0].Title} +{parts.Count - 1}",
            Steps = steps,
            // The bridge's own refusal of the whole batch (a refusal of one call sits on that call's row, not in the record).
            Error = ErrorOf(tool, record),
            Meta = running ? "running" : failed > 0 ? $"{failed} failed" : Duration(tool, record),
        };
    }

    private static ToolView SearchTools(JsonObject args, JsonObject record, bool running)
    {
        var queries = StringList(args["queries"]);
        var groups = (record["results"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        string Matches(JsonObject g) => g["matches"] is JsonArray { Count: > 0 } m ? string.Join(", ", m.Select(n => n?.ToString())) : "no matches";
        var output = groups.Count == 0 ? null
            : groups.Count == 1 ? Matches(groups[0])
            : string.Join('\n', groups.Select(g => $"{Quote(Str(g, "query"))}: {Matches(g)}"));
        return new ToolView
        {
            Title = running ? "Searching tools" : "Searched tools",
            Target = queries.Count == 0 ? null : string.Join(", ", queries.Select(q => Quote(q))),
            Output = output,
        };
    }

    private static ToolView DescribeTools(JsonObject args, JsonObject record, bool running)
    {
        var names = StringList(args["names"]);
        if (names.Count == 0 && record["tools"] is JsonObject loaded) names = [.. loaded.Select(kv => kv.Key)];
        var problems = new List<string>();
        if (record["not_found"] is JsonArray { Count: > 0 } missing) problems.Add($"Not found: {string.Join(", ", missing.Select(n => n?.ToString()))}");
        if (record["errors"] is JsonObject errors) problems.AddRange(errors.Select(kv => $"{kv.Key}: {kv.Value}"));
        return new ToolView
        {
            Title = running ? "Loading tool details" : "Loaded tool details",
            Target = names.Count == 0 ? null : string.Join(", ", names),
            Output = problems.Count == 0 ? null : string.Join('\n', problems),
        };
    }

    private static List<string> StringList(JsonNode? node) => node switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) => [s],
        JsonArray a => [.. a.OfType<JsonValue>().Select(e => e.TryGetValue<string>(out var s) ? s : null).OfType<string>().Where(s => !string.IsNullOrWhiteSpace(s))],
        _ => [],
    };

    // ---- process_manage

    private static ToolView ProcessManage(ToolPart tool, JsonObject args, JsonObject record, bool running)
    {
        var action = Str(args, "action") ?? "";
        var (doing, done) = ProcessWording.Titles(action);
        var fields = new List<ToolField>();
        if (action == "wait")
        {
            if (running) { if (Int(args, "timeout") is { } asked) fields.Add(new ToolField("Waiting up to", Span(asked))); }
            else if (tool.DurationS is { } waited) fields.Add(new ToolField("Waited", Span(waited)));
            if (Str(record, "timeout_note") is { } note && s_waitCap.Match(note) is { Success: true } cap)
                fields.Add(new ToolField("Note", $"wait capped at {cap.Groups[1].Value} s"));
        }
        var output = action == "list" ? ProcessList(record) : Str(record, action == "poll" ? "output_preview" : "output") ?? Str(record, "output");
        return new ToolView
        {
            Title = running ? doing : done,
            Target = ProcessWording.ShortId(Str(args, "session_id")),
            Command = Str(record, "command") is { Length: > 0 } command ? command : null,
            Fields = fields,
            Output = string.IsNullOrWhiteSpace(output) ? null : Clip(output.Trim()),
            OutputIsTerminal = action != "list",
            Meta = ProcessOutcome(record),
        };
    }

    private static string? ProcessOutcome(JsonObject record)
    {
        var stillRunning = record["process_running"] is JsonValue p && p.GetValueKind() == JsonValueKind.True;
        return Str(record, "status") switch
        {
            "exited" => Int(record, "exit_code") is { } code ? $"finished, exit {code}" : "finished",
            "already_exited" => "already finished",
            "timeout" => "timed out",
            "interrupted" => stillRunning ? "still running" : "interrupted",
            "running" => "still running",
            "killed" => "stopped",
            "not_found" => "not found",
            _ => null,
        };
    }

    private static string? ProcessList(JsonObject record) =>
        record["processes"] is JsonArray { Count: > 0 } rows
            ? string.Join('\n', rows.OfType<JsonObject>().Select(r => string.Join(" · ",
                new[] { ProcessWording.ShortId(Str(r, "session_id")), Str(r, "status"), Str(r, "command") }.Where(s => !string.IsNullOrEmpty(s)))))
            : null;

    // 400 → "6 min 40 s".
    private static string Span(double seconds)
    {
        var total = (int)Math.Round(seconds);
        var parts = new List<string>();
        if (total >= 3600) parts.Add($"{total / 3600} h");
        if (total % 3600 / 60 > 0) parts.Add($"{total % 3600 / 60} min");
        if (total % 60 > 0 || parts.Count == 0) parts.Add($"{total % 60} s");
        return string.Join(' ', parts);
    }
}
