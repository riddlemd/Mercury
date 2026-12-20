using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mercury.Core.Chat;

/// <summary>The gateway's own words for what a step does (<c>labels</c> on <c>tool.start</c>/<c>tool.complete</c> and on stored
/// tool rows; Hermes <c>tools/tool_labels.py</c>): for a bridged <c>tool_call</c> one per inner call, in call order.</summary>
public sealed record ToolLabel(string Kind, string App, string Action, string Emoji, string Text, string Name, string Preview)
{
    /// <summary>The labels in a payload; rows without an app and text are skipped, as the reference client does.</summary>
    public static IReadOnlyList<ToolLabel> Read(JsonNode? node)
    {
        if (node is not JsonArray rows) return [];
        var labels = new List<ToolLabel>();
        foreach (var row in rows.OfType<JsonObject>())
        {
            var app = Field(row, "app");
            var text = Field(row, "text");
            if (app is null || text is null) continue;
            labels.Add(new ToolLabel(Field(row, "kind") ?? "tool", app, Field(row, "action") ?? "", Field(row, "emoji") ?? "", text, Field(row, "name") ?? "", Field(row, "preview") ?? ""));
        }
        return labels;
    }

    private static string? Field(JsonObject o, string key) =>
        o[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;
}

/// <summary>One call a bridge <c>tool_call</c> runs.</summary>
internal sealed record InnerCall(string Name, JsonObject Arguments);

/// <summary>
/// Hermes's <c>tool_call</c> runs another tool. Its arguments are <c>{calls:[{name, arguments}]}</c> (or the legacy single
/// <c>{name, arguments}</c>). One local tool is re-dispatched as itself, so the step's result IS that tool's own result;
/// only connector batches (<c>connectors__app__tool</c>) answer <c>{results:[{index, name, response|error}]}</c>
/// (<c>tools/deferral.py</c>, <c>tools/connectors/dispatch.py</c>). <see cref="Expand"/> turns a step into the steps it
/// stands for, so every consumer (views, run summary, changed files) treats an inner call like a direct one.
/// </summary>
internal static class BridgeCalls
{
    public const string Connector = "connectors__";

    public static bool IsBridge(string name) => name is "tool_call" or "tool_search" or "tool_describe";

    /// <summary>The calls in a <c>tool_call</c>'s arguments; empty when they can't be read (Hermes refuses those whole).</summary>
    public static IReadOnlyList<InnerCall> Calls(JsonObject? args)
    {
        if (args is null) return [];
        var raw = args["calls"];
        if (raw is null) raw = args["name"] is null ? null : new JsonObject { ["name"] = args["name"]?.DeepClone(), ["arguments"] = args["arguments"]?.DeepClone() };
        if (raw is JsonValue text && text.TryGetValue<string>(out var json)) raw = Parse(json);
        if (raw is JsonObject single) raw = new JsonArray(single.DeepClone());
        if (raw is not JsonArray { Count: > 0 } entries) return [];
        var calls = new List<InnerCall>();
        foreach (var entry in entries)
        {
            if (entry is not JsonObject o || o["name"] is not JsonValue n || !n.TryGetValue<string>(out var name) || string.IsNullOrWhiteSpace(name)) return [];
            var arguments = o["arguments"];
            if (arguments is JsonValue s && s.TryGetValue<string>(out var argText)) arguments = string.IsNullOrWhiteSpace(argText) ? new JsonObject() : Parse(argText);
            if (arguments is null) arguments = new JsonObject();
            if (arguments is not JsonObject argObject) return [];
            calls.Add(new InnerCall(name.Trim(), argObject));
        }
        return calls;
    }

    private static JsonNode? Parse(string text)
    {
        try { return JsonNode.Parse(text); }
        catch (JsonException) { return null; }
    }

    /// <summary>The steps a bridge <c>tool_call</c> stands for (one per inner call); anything else, or a call whose
    /// arguments can't be read, is itself.</summary>
    public static IReadOnlyList<ToolPart> Expand(ToolPart tool)
    {
        if (tool.Name != "tool_call" || string.IsNullOrWhiteSpace(tool.Args)) return [tool];
        var calls = Calls(Parse(tool.Args!) as JsonObject);
        if (calls.Count == 0) return [tool];
        var record = tool.Result is null ? null : Parse(tool.Result) as JsonObject;
        var batch = calls.Any(c => c.Name.StartsWith(Connector, StringComparison.Ordinal));
        // Connector answers nest per call; every other tool's answer is the call's own.
        var results = batch ? record?["results"] as JsonArray : null;
        var whole = batch && results is null;
        var parts = new List<ToolPart>();
        for (var i = 0; i < calls.Count; i++)
        {
            var label = tool.Labels.Count == calls.Count ? tool.Labels[i] : null;
            var (status, result) = results is not null ? Entry(results, i) : (tool.Status, whole && calls.Count > 1 ? null : tool.Result);
            parts.Add(new ToolPart
            {
                ToolId = calls.Count == 1 ? tool.ToolId : $"{tool.ToolId}#{i}",
                Name = calls[i].Name,
                Args = calls[i].Arguments.ToJsonString(),
                Status = status,
                Result = result,
                DurationS = calls.Count == 1 ? tool.DurationS : null,
                InlineDiff = calls.Count == 1 ? tool.InlineDiff : null,
                At = tool.At,
                Labels = label is null ? [] : [label],
            });
        }
        return parts;
    }

    // One connector entry: its error (a failed call) or its response, as the text a direct call's result would be.
    private static (ToolStatus, string?) Entry(JsonArray results, int index)
    {
        var entry = results.OfType<JsonObject>().FirstOrDefault(e => e["index"] is JsonValue v && v.TryGetValue<int>(out var at) && at == index);
        if (entry is null) return (ToolStatus.Failed, new JsonObject { ["error"] = "No result was produced for this call." }.ToJsonString());
        if (entry["error"] is { } error)
        {
            var message = error is JsonObject e && e["message"] is JsonValue m && m.TryGetValue<string>(out var text) ? text : error.ToJsonString();
            return (ToolStatus.Failed, new JsonObject { ["error"] = message }.ToJsonString());
        }
        return (ToolStatus.Done, entry["response"]?.ToJsonString());
    }
}
