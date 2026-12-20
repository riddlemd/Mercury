using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Mercury.Core.Chat;

/// <summary>A file a turn changed, with its lines added and removed over every edit to it.</summary>
public sealed record ChangedFile(string Path, int Added, int Removed)
{
    public string Name => System.IO.Path.GetFileName(Path.TrimEnd('/')) is { Length: > 0 } name ? name : Path;
}

/// <summary>A labelled value a step shows (a search's folder, a question asked of an image).</summary>
public sealed record ToolField(string Label, string Value);

/// <summary>A file or folder a step touched, on the machine that ran it: shown as a link that opens it.</summary>
public sealed record ToolFile(string Path, bool IsImage = false, bool IsFolder = false)
{
    /// <summary>The path on this Mac: a leading <c>~</c> is the home folder. Null for anything not absolute.</summary>
    public string? Local(string home) =>
        Path.StartsWith("~/", StringComparison.Ordinal) ? System.IO.Path.Join(home, Path[2..])
        : Path == "~" ? home
        : System.IO.Path.IsPathRooted(Path) ? Path
        : null;
}

/// <summary>
/// A tool step as a person reads it, after the reference client's tool rows (<c>tool/fallback-model</c>): a title
/// that says what happened ("Ran", "Read", "Patched") with its target, the command a shell ran, an edit as a
/// coloured diff, and output as text. Options the tool took (timeouts, background flags) and the bookkeeping its
/// result carries for the app stay out of view; the raw call is still there behind "Raw details".
/// </summary>
public sealed record ToolView
{
    public required string Title { get; init; }

    /// <summary>What the step acted on: a command, a path, a query. Shown beside the title, one line.</summary>
    public string? Target { get; init; }

    /// <summary>The full command or code a shell tool ran.</summary>
    public string? Command { get; init; }

    /// <summary>The folder a command ran in, when it said.</summary>
    public string? WorkingDirectory { get; init; }

    public IReadOnlyList<DiffLine>? Diff { get; init; }
    public string? Output { get; init; }

    /// <summary>Output written by a terminal: colour codes are drawn, not shown.</summary>
    public bool OutputIsTerminal { get; init; }

    public string? Error { get; init; }
    public int? ExitCode { get; init; }
    public IReadOnlyList<ToolField> Fields { get; init; } = [];

    /// <summary>The files the step read, wrote or looked at, each one a link.</summary>
    public IReadOnlyList<ToolFile> Files { get; init; } = [];

    /// <summary>Right-hand meta: "+12 −3" for an edit, "exit 1", or the duration.</summary>
    public string? Meta { get; init; }

    /// <summary>One row per call when a bridge step ran several tools (a connector batch); empty for an ordinary step.</summary>
    public IReadOnlyList<ToolView> Steps { get; init; } = [];
}

public static partial class ToolViews
{
    private const int MaxOutput = 20_000;
    private const int MaxTarget = 160;

    // Options and bookkeeping a person doesn't need to read: how long to wait, whether to background, ids.
    private static readonly HashSet<string> s_technical = new(StringComparer.OrdinalIgnoreCase)
    {
        "timeout", "timeout_s", "background", "pty", "notify", "notify_on_complete", "persist_on_release", "heartbeat",
        "task_id", "session_id", "subagent_id", "request_id", "profile", "check_interval", "force", "watch_patterns",
        "limit", "offset", "replace_all", "success", "ok", "status", "lint", "resolved_path", "files_modified",
        "bytes_written", "dirs_created", "verified", "duration_s", "exit_code", "truncated", "total_lines",
        "file_size", "is_binary", "is_image", "not_found", "hint", "next_offset", "_warning", "approval",
    };

    private static readonly string[] s_textFields = ["output", "content", "text", "result", "message", "summary", "analysis", "answer", "markdown", "body"];

    public static ToolView For(ToolPart tool, string? inlineDiff = null)
    {
        var name = tool.Name.StartsWith("mcp__", StringComparison.Ordinal) ? tool.Name.Split("__")[^1] : tool.Name;
        var args = Parse(tool.Args) as JsonObject ?? [];
        var result = Parse(tool.Result);
        var record = result as JsonObject ?? [];
        var running = tool.Status == ToolStatus.Running;
        // A bridge's step is the tool(s) it runs, drawn as a direct call would be.
        if (name == "tool_call" && BridgeCalls.Expand(tool) is var inner && !(inner.Count == 1 && ReferenceEquals(inner[0], tool)))
            return BridgeStep(tool, inner, inlineDiff);
        var error = ErrorOf(tool, record);
        var view = name switch
        {
            "process_manage" => ProcessManage(tool, args, record, running),
            "tool_search" => SearchTools(args, record, running),
            "tool_describe" => DescribeTools(args, record, running),
            "terminal" or "execute_code" => Shell(name, args, record, tool.Result, running),
            "patch" or "write_file" or "edit_file" => Edit(name, args, record, inlineDiff ?? tool.InlineDiff, running),
            "read_file" => new ToolView
            {
                Title = running ? "Reading" : "Read", Target = FileName(Str(args, "path")) ?? tool.Context,
                Fields = Range(args), Files = Files(Str(args, "path")), Output = TextOf(record, result),
            },
            "search_files" => new ToolView
            {
                Title = running ? "Searching files" : "Searched files", Target = Str(args, "pattern") ?? tool.Context,
                Fields = Pick(args, ("file_glob", "Files"), ("target", "Looking at")), Files = Files(Str(args, "path"), folder: true),
                Output = Matches(record) ?? TextOf(record, result),
            },
            "web_search" => new ToolView
            {
                Title = running ? "Searching the web" : "Searched the web", Target = Quote(Str(args, "query") ?? Str(args, "search_term") ?? tool.Context),
                Output = SearchResults(record) ?? TextOf(record, result),
            },
            "web_extract" => new ToolView
            {
                Title = running ? "Reading" : "Read", Target = Hosts(args) ?? tool.Context, Output = TextOf(record, result),
            },
            "browser_exec" => BrowserExec(args, record, result, running, tool.Context),
            "vision_analyze" => new ToolView
            {
                Title = running ? "Looking at an image" : "Looked at an image", Target = FileName(Str(args, "image_url")) ?? tool.Context,
                Fields = Pick(args, ("question", "Asked")), Files = Files(Str(args, "image_url"), image: true), Output = TextOf(record, result),
            },
            "skill_view" => new ToolView { Title = running ? "Loading skill" : "Loaded skill", Target = Str(args, "name") ?? tool.Context },
            _ => Generic(name, tool.Context, args, record, result, running, tool.Labels.FirstOrDefault()),
        };
        var meta = view.Meta ?? (view.ExitCode is { } code and not 0 ? $"exit {code}" : null) ?? Duration(tool, record);
        // A file a result names (a screenshot taken, an image made) is a link too.
        var files = view.Files.Concat(ResultFiles(record)).DistinctBy(f => f.Path).ToList();
        return view with { Error = error ?? view.Error, Meta = running ? "running" : meta, Files = files };
    }

    private static ToolView Shell(string name, JsonObject args, JsonObject record, string? raw, bool running)
    {
        var command = Str(args, "command") ?? Str(args, "code") ?? "";
        var output = Ansi.TerminalOutput(name, raw);
        return new ToolView
        {
            Title = name == "execute_code" ? (running ? "Running code" : "Ran code") : (running ? "Running" : "Ran"),
            Target = name == "execute_code" ? FirstLine(command) : Summarize(command),
            Command = command.Length > 0 ? command : null,
            WorkingDirectory = Str(args, "workdir") ?? Str(args, "cwd"),
            Output = output is null ? null : Clip(output),
            OutputIsTerminal = true,
            ExitCode = Int(record, "exit_code"),
        };
    }

    private static ToolView Edit(string name, JsonObject args, JsonObject record, string? inlineDiff, bool running)
    {
        var path = EditPath(args, record);
        var lines = EditLines(name, args, record, inlineDiff);
        var (added, removed) = Diff.Stats(lines);
        var verb = name == "write_file" ? (running ? "Writing" : "Wrote") : (running ? "Editing" : "Edited");
        return new ToolView
        {
            Title = path is null && Str(args, "patch") is not null ? (running ? "Patching files" : "Patched files") : verb,
            Target = path is null ? null : FileName(path),
            Files = path is not null ? Files(path) : [.. PatchedPaths(Str(args, "patch")).Select(p => new ToolFile(p))],
            Diff = lines.Count > 0 ? lines : null,
            Meta = lines.Count > 0 ? $"+{added} −{removed}" : null,
        };
    }

    private static string? EditPath(JsonObject args, JsonObject record) =>
        Str(args, "path") ?? Str(args, "file") ?? Str(args, "filepath") ?? Str(record, "resolved_path") ?? Str(args, "file_path") ?? Str(record, "path");

    // The gateway's own diff of what changed wins; the call's arguments stand in while it runs or when it stored none.
    private static IReadOnlyList<DiffLine> EditLines(string name, JsonObject args, JsonObject record, string? inlineDiff)
    {
        var diffText = Str(record, "diff") is { Length: > 0 } d ? d : Diff.Clean(inlineDiff) is { Length: > 0 } c ? c : null;
        return diffText is not null ? Diff.Parse(diffText)
            : Str(args, "patch") is { Length: > 0 } v4a ? Diff.Parse(v4a)
            : name == "write_file" ? Diff.Created(Str(args, "content"))
            : Diff.Replacement(Str(args, "old_string"), Str(args, "new_string"));
    }

    /// <summary>The files a finished turn changed, for its changed-files card: each file once, in the order it was
    /// first touched, its edits' +/− summed (the reference client's <c>changed-files.ts</c>). Only edits that went
    /// through count; a multi-file patch with no path of its own counts each file it names.</summary>
    public static IReadOnlyList<ChangedFile> ChangedFiles(IEnumerable<ToolPart> tools)
    {
        var files = new List<ChangedFile>();
        foreach (var tool in tools.SelectMany(BridgeCalls.Expand))
        {
            var name = tool.Name.StartsWith("mcp__", StringComparison.Ordinal) ? tool.Name.Split("__")[^1] : tool.Name;
            if (name is not ("patch" or "write_file" or "edit_file") || tool.Status != ToolStatus.Done) continue;
            var args = Parse(tool.Args) as JsonObject ?? [];
            var record = Parse(tool.Result) as JsonObject ?? [];
            if (EditPath(args, record) is { } path)
                Add(files, path, Diff.Stats(EditLines(name, args, record, tool.InlineDiff)));
            else
                foreach (var (file, section) in PatchSections(Str(args, "patch")))
                    Add(files, file, Diff.Stats(Diff.Parse(section)));
        }
        return files;

        static void Add(List<ChangedFile> files, string path, (int Added, int Removed) stats)
        {
            var at = files.FindIndex(f => f.Path == path);
            if (at < 0) files.Add(new ChangedFile(path, stats.Added, stats.Removed));
            else files[at] = files[at] with { Added = files[at].Added + stats.Added, Removed = files[at].Removed + stats.Removed };
        }
    }

    // A V4A patch's per-file sections: each "*** Update/Add/Delete File:" header and the lines until the next.
    private static IEnumerable<(string Path, string Body)> PatchSections(string? patch)
    {
        if (patch is null) yield break;
        var matches = PatchedFile().Matches(patch);
        for (var i = 0; i < matches.Count; i++)
        {
            var start = matches[i].Index + matches[i].Length;
            var end = i + 1 < matches.Count ? matches[i + 1].Index : patch.Length;
            yield return (matches[i].Groups[1].Value.Trim(), patch[start..end].Replace("*** End Patch", ""));
        }
    }

    private static ToolView BrowserExec(JsonObject args, JsonObject record, JsonNode? result, bool running, string? context)
    {
        // The tool asks the model to open its code with a one-line "# what this step does" comment: that's the title.
        var code = Str(args, "code") ?? "";
        var label = code.Split('\n').FirstOrDefault()?.Trim() is { } first && first.StartsWith('#') ? first.TrimStart('#').Trim() : null;
        return new ToolView
        {
            Title = label is { Length: > 0 } ? label : running ? "Using the browser" : "Used the browser",
            Target = label is { Length: > 0 } ? null : context,
            Command = code.Length > 0 ? code : null,
            Output = TextOf(record, result),
        };
    }

    private static ToolView Generic(string name, string? context, JsonObject args, JsonObject record, JsonNode? result, bool running, ToolLabel? label = null)
    {
        // A path among the options is a link, not a field.
        var pathKey = new[] { "path", "file_path", "image_path" }.FirstOrDefault(k => Str(args, k) is { Length: > 0 });
        var fields = args.Where(kv => !s_technical.Contains(kv.Key) && kv.Key != pathKey).Select(kv => (kv.Key, Value: Scalar(kv.Value)))
            .Where(kv => kv.Value is { Length: > 0 and <= 400 } && kv.Value != label?.Preview).Select(kv => new ToolField(Label(kv.Key), kv.Value!)).Take(6).ToList();
        return new ToolView
        {
            // The gateway's own words for a tool with no view of ours (a bridged or MCP call): its label and the primary argument.
            Title = label is not null ? (running ? $"{label.Text}…" : label.Text) : running ? $"{TitleCase(name)}…" : TitleCase(name),
            Target = label is not null ? (label.Preview.Length > 0 ? label.Preview : null) : string.IsNullOrWhiteSpace(context) ? null : context,
            Fields = fields,
            Files = pathKey is null ? [] : Files(Str(args, pathKey)),
            Output = TextOf(record, result) ?? (label is not null ? ResponseText(result) : null),
        };
    }

    // ---- reading the call and its result

    private static string? ErrorOf(ToolPart tool, JsonObject record)
    {
        var error = Str(record, "error") ?? Str(record, "stderr_error");
        if (error is { Length: > 0 }) return error;
        return tool.Status == ToolStatus.Failed && record.Count == 0 && tool.Result is { Length: > 0 } text ? Clip(text) : null;
    }

    /// <summary>The readable part of a result: its text field, else plain text; never the bookkeeping around it.</summary>
    private static string? TextOf(JsonObject record, JsonNode? result)
    {
        if (result is JsonValue v && v.TryGetValue<string>(out var plain)) return string.IsNullOrWhiteSpace(plain) ? null : Clip(plain.Trim());
        foreach (var key in s_textFields)
            if (Str(record, key) is { Length: > 0 } text && text.Trim().Length > 0) return Clip(text.Trim());
        return null;
    }

    // A result with no text of its own (a connector's response object): shown as indented JSON.
    private static string? ResponseText(JsonNode? result) =>
        result is JsonObject { Count: > 0 } o && Str(o, "error") is null ? Clip(o.ToJsonString(s_pretty)) : null;

    private static readonly JsonSerializerOptions s_pretty = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string? Matches(JsonObject record) =>
        record["matches"] is JsonArray { Count: > 0 } matches
            ? Clip(string.Join('\n', matches.OfType<JsonObject>().Select(m =>
                string.Join(":", new[] { Str(m, "path"), Int(m, "line")?.ToString(System.Globalization.CultureInfo.InvariantCulture), Str(m, "content")?.Trim() }.Where(s => !string.IsNullOrEmpty(s))))))
            : record["files"] is JsonArray { Count: > 0 } files ? Clip(string.Join('\n', files.Select(f => f?.ToString()))) : null;

    private static string? SearchResults(JsonObject record)
    {
        var list = record["results"] as JsonArray ?? record["data"]?["web"] as JsonArray;
        if (list is not { Count: > 0 }) return null;
        return Clip(string.Join('\n', list.OfType<JsonObject>().Select(r => $"{Str(r, "title") ?? Str(r, "url")} — {Str(r, "url")}")));
    }

    // A path the step names, as a link; a web address or inline data is not a file.
    private static IReadOnlyList<ToolFile> Files(string? path, bool image = false, bool folder = false)
    {
        if (string.IsNullOrWhiteSpace(path) || path.Contains("://", StringComparison.Ordinal) || path.StartsWith("data:", StringComparison.Ordinal)) return [];
        return [new ToolFile(path.Trim(), image || Attachments.KindByExtension(path) == AttachmentKind.Image, folder)];
    }

    private static readonly string[] s_resultPathFields = ["screenshot_path", "image_path", "output_path", "saved_path", "file_path"];

    private static IEnumerable<ToolFile> ResultFiles(JsonObject record) =>
        s_resultPathFields.SelectMany(k => Files(Str(record, k)));

    [GeneratedRegex(@"^\*\*\* (?:Update|Add|Delete) File: (.+)$", RegexOptions.Multiline)]
    private static partial Regex PatchedFile();

    // A multi-file patch names each file it touches on its own "*** Update File:" line.
    private static IEnumerable<string> PatchedPaths(string? patch) =>
        patch is null ? [] : PatchedFile().Matches(patch).Select(m => m.Groups[1].Value.Trim()).Distinct();

    private static IReadOnlyList<ToolField> Range(JsonObject args)
    {
        var offset = Int(args, "offset");
        var limit = Int(args, "limit");
        if (offset is null && limit is null) return [];
        var from = offset ?? 1;
        return [new ToolField("Lines", limit is { } n ? $"{from}–{from + n - 1}" : $"from {from}")];
    }

    private static IReadOnlyList<ToolField> Pick(JsonObject args, params (string Key, string Label)[] keys) =>
        [.. keys.Select(k => (k.Label, Value: Scalar(args[k.Key]))).Where(k => !string.IsNullOrWhiteSpace(k.Value)).Select(k => new ToolField(k.Label, k.Value!))];

    private static string? Hosts(JsonObject args)
    {
        var urls = (args["urls"] as JsonArray)?.Select(u => u?.ToString()).OfType<string>().ToList() ?? [];
        if (Str(args, "url") is { } one) urls.Add(one);
        var hosts = urls.Select(u => Uri.TryCreate(u, UriKind.Absolute, out var uri) ? uri.Host : u).Distinct().ToList();
        return hosts.Count == 0 ? null : string.Join(", ", hosts);
    }

    private static string? Duration(ToolPart tool, JsonObject record)
    {
        var s = tool.DurationS ?? JsonNumber.Read(record["duration_s"]);
        return s is { } d ? (d < 1 ? $"{d * 1000:0} ms" : $"{d:0.0} s") : null;
    }

    // ---- text helpers

    /// <summary>A command as one line: a heredoc's body and continuation lines fold away (the reference client's
    /// <c>summarizeShellCommand</c> keeps the leading command).</summary>
    public static string Summarize(string command)
    {
        var first = HeredocStart().Match(command) is { Success: true } heredoc ? command[..(heredoc.Index + heredoc.Length)] + " …" : command;
        var flat = Whitespace().Replace(first.Replace("\\\n", " "), " ").Trim();
        return flat.Length <= MaxTarget ? flat : flat[..(MaxTarget - 1)].TrimEnd() + "…";
    }

    [GeneratedRegex(@"<<-?\s*['""]?\w+['""]?")]
    private static partial Regex HeredocStart();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    private static string? FirstLine(string text) =>
        text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) is { } line ? (line.Length <= MaxTarget ? line : line[..(MaxTarget - 1)] + "…") : null;

    private static string? Quote(string? text) => string.IsNullOrWhiteSpace(text) ? null : $"“{text.Trim()}”";

    private static string? FileName(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var name = Path.GetFileName(path.TrimEnd('/'));
        return name.Length > 0 ? name : path;
    }

    private static string TitleCase(string name) =>
        string.Join(' ', name.Split('_', StringSplitOptions.RemoveEmptyEntries).Select((w, i) => i == 0 ? char.ToUpperInvariant(w[0]) + w[1..] : w));

    private static string Label(string key) => TitleCase(key);

    private static string Clip(string text) => text.Length <= MaxOutput ? text : text[..MaxOutput] + $"\n… ({text.Length - MaxOutput:N0} more characters)";

    private static string? Scalar(JsonNode? node) => node switch
    {
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>(),
        JsonValue v when v.GetValueKind() is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => v.ToJsonString(),
        JsonArray a when a.All(e => e is JsonValue ev && ev.GetValueKind() == JsonValueKind.String) => string.Join(", ", a.Select(e => e!.GetValue<string>())),
        _ => null,
    };

    private static JsonNode? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.TrimStart();
        if (t[0] is not ('{' or '[' or '"')) return JsonValue.Create(text);
        try { return JsonNode.Parse(text); }
        catch (JsonException) { return JsonValue.Create(text); }
    }

    private static string? Str(JsonObject? o, string key) =>
        o?[key] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    private static int? Int(JsonObject? o, string key) => JsonNumber.Read(o?[key]) is { } n ? (int)n : null;
}
