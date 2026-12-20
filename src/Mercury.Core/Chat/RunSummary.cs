using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mercury.Core.Chat;

/// <summary>
/// The one line that stands in for a run of tool calls: "Explored 3 files, ran 5 commands". A port of the reference
/// client's <c>summarizeToolRun</c> (<c>tool/run-summary.ts</c>): skill calls first as their own clauses, then one
/// clause per kind of work in a fixed order, then the failures. While the run is live, the kind holding the call being
/// waited on speaks in the present tense ("Running dotnet test").
/// </summary>
public static class RunSummary
{
    private enum Kind { Edit, Explore, Search, Read, Browse, Interact, Analyze, Run, Delegate, Other }

    private sealed record Copy(string Singular, string Plural, string Past, string Present);

    private static readonly Dictionary<Kind, Copy> s_copy = new()
    {
        [Kind.Analyze] = new("image", "images", "Analyzed", "Analyzing"),
        [Kind.Browse] = new("page", "pages", "Opened", "Opening"),
        [Kind.Delegate] = new("task", "tasks", "Delegated", "Delegating"),
        [Kind.Edit] = new("file", "files", "Edited", "Editing"),
        [Kind.Explore] = new("file", "files", "Explored", "Exploring"),
        [Kind.Interact] = new("browser action", "browser actions", "Performed", "Performing"),
        [Kind.Other] = new("tool", "tools", "Used", "Using"),
        [Kind.Read] = new("page", "pages", "Read", "Reading"),
        [Kind.Run] = new("command", "commands", "Ran", "Running"),
        [Kind.Search] = new("query", "queries", "Searched", "Searching"),
    };

    // Routed by name, so a web search never counts as an explored file.
    private static readonly Dictionary<string, Kind> s_kinds = new(StringComparer.Ordinal)
    {
        ["browser_navigate"] = Kind.Browse, ["delegate_task"] = Kind.Delegate, ["execute_code"] = Kind.Run,
        ["list_files"] = Kind.Explore, ["read_file"] = Kind.Explore, ["search_files"] = Kind.Explore,
        ["session_search_recall"] = Kind.Search, ["terminal"] = Kind.Run, ["vision_analyze"] = Kind.Analyze,
        ["web_extract"] = Kind.Read, ["web_search"] = Kind.Search,
        ["edit_file"] = Kind.Edit, ["patch"] = Kind.Edit, ["write_file"] = Kind.Edit,
    };

    /// <summary>The run's line. <paramref name="live"/> is the caller's to say: a call left without a result by a
    /// turn that ended must read as finished, not as work still happening.</summary>
    public static string Of(IReadOnlyList<ToolPart> steps, bool live)
    {
        // A bridged call counts as the tool(s) it runs.
        IReadOnlyList<ToolPart> tools = [.. steps.SelectMany(BridgeCalls.Expand)];
        var narrating = live ? tools.FirstOrDefault(t => t.Status == ToolStatus.Running) ?? tools.LastOrDefault() : null;
        Kind? liveKind = narrating is null ? null : KindOf(narrating.Name);
        var skills = new List<string>();
        var byKind = new Dictionary<Kind, List<ToolPart>>();
        foreach (var tool in tools)
        {
            if (SkillClause(tool, live) is { } skill) { skills.Add(skill); continue; }
            var kind = KindOf(tool.Name);
            if (!byKind.TryGetValue(kind, out var group)) byKind[kind] = group = [];
            group.Add(tool);
        }
        var clauses = Enum.GetValues<Kind>().Where(byKind.ContainsKey).Select(k => Clause(k, byKind[k], k == liveKind)).ToList();
        var failed = tools.Count(t => t.Status == ToolStatus.Failed);
        if (failed > 0) clauses.Add($"{failed} tool call{(failed == 1 ? "" : "s")} failed");
        return string.Join(", ", skills.Concat(clauses).Select((text, i) => i == 0 || text.Length == 0 ? text : char.ToLowerInvariant(text[0]) + text[1..]));
    }

    private static Kind KindOf(string name)
    {
        var bare = name.StartsWith("mcp__", StringComparison.Ordinal) ? name.Split("__")[^1] : name;
        return s_kinds.TryGetValue(bare, out var kind) ? kind : bare.StartsWith("browser_", StringComparison.Ordinal) ? Kind.Interact : Kind.Other;
    }

    // A kind holding one thing says what it was ("Edited wiring.tsx"); more counts ("explored 3 files"). A finished
    // command is the exception: "ran 1 command" reads better than an old command line.
    private static string Clause(Kind kind, List<ToolPart> tools, bool live)
    {
        var copy = s_copy[kind];
        var verb = live ? copy.Present : copy.Past;
        var count = tools.Sum(Units);
        var target = count == 1 && kind != Kind.Interact ? Target(kind, tools[0]) : null;
        if (!string.IsNullOrEmpty(target) && (live || kind != Kind.Run)) return $"{verb} {target}";
        return $"{verb} {count} {(count == 1 ? copy.Singular : copy.Plural)}";
    }

    // One call is one thing, except a page read, which fetches each of its urls.
    private static int Units(ToolPart tool) =>
        tool.Name == "web_extract" && Args(tool)["urls"] is JsonArray { Count: > 0 } urls ? urls.Count : 1;

    private static string? Target(Kind kind, ToolPart tool)
    {
        var args = Args(tool);
        switch (kind)
        {
            case Kind.Run:
                return (Str(args, "command") ?? Str(args, "code")) is { } command ? ToolViews.Summarize(command) : null;
            case Kind.Search:
                return (Str(args, "query") ?? Str(args, "search_term")) is { } query ? $"“{Compact(query, 48)}”" : null;
            case Kind.Read or Kind.Browse:
                return FirstUrl(args) is { } url && Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : null;
            default:
                var path = Str(args, "path") ?? Str(args, "file") ?? Str(args, "filepath");
                return path is not null ? BaseName(path) : Str(args, "query") ?? Str(args, "url");
        }
    }

    // Loading a skill's instructions, reading one of its files and listing skills each say so, with the skill named.
    private static string? SkillClause(ToolPart tool, bool live)
    {
        if (tool.Name is not ("skill_view" or "skills_list")) return null;
        var args = Args(tool);
        var failed = tool.Status == ToolStatus.Failed;
        var pending = live && tool.Status == ToolStatus.Running;
        var missing = !pending && tool.Status == ToolStatus.Running;
        var file = Str(args, "file_path");
        var target = string.Join(" → ", new[] { Str(args, "name"), file }.Where(s => !string.IsNullOrEmpty(s)));
        var (doing, done, failure) = tool.Name == "skills_list" ? ("Listing skills", "Listed skills", "Failed to list skills")
            : file is not null ? ("Reading skill resource", "Read skill resource", "Failed to read skill resource")
            : ("Loading skill", "Loaded skill", "Failed to load skill");
        var label = failed ? failure : missing ? "Skill result unavailable" : pending ? doing : done;
        return target.Length > 0 ? $"{label}: {target}" : label;
    }

    private static JsonObject Args(ToolPart tool)
    {
        if (string.IsNullOrWhiteSpace(tool.Args)) return [];
        try { return JsonNode.Parse(tool.Args) as JsonObject ?? []; }
        catch (JsonException) { return []; }
    }

    private static string? Str(JsonObject args, string key) =>
        args[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;

    private static string? FirstUrl(JsonObject args) =>
        (args["urls"] as JsonArray)?.Select(u => u is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).FirstOrDefault(s => s is not null)
        ?? Str(args, "url");

    private static string BaseName(string path)
    {
        var parts = path.Replace('\\', '/').Trim().Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 ? parts[^1] : path.Trim();
    }

    private static string Compact(string text, int max)
    {
        var line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length > max ? line[..(max - 1)] + "…" : line;
    }
}
