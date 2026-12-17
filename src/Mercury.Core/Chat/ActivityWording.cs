namespace Mercury.Core.Chat;

/// <summary>
/// The words the activity strip shows, in the reference client's phrasing: a wait is named by what it is waiting on
/// and how long it has lasted (the same thresholds), and a tool by what it is doing ("Running command", "Reading file").
/// </summary>
public static class ActivityWording
{
    /// <summary>Before the first token: after this long the label says it is the first token being waited on.</summary>
    public static readonly TimeSpan FirstTokenAfter = TimeSpan.FromSeconds(10);

    /// <summary>Thinking or reviewing a tool's output this long becomes "still thinking" / "continuing".</summary>
    public static readonly TimeSpan SustainedAfter = TimeSpan.FromSeconds(25);

    /// <summary>Any unnamed wait this long says it is taking longer than usual.</summary>
    public static readonly TimeSpan LongAfter = TimeSpan.FromSeconds(45);

    private static readonly Dictionary<string, string> s_toolPending = new(StringComparer.Ordinal)
    {
        ["browser_click"] = "Clicking page element", ["browser_fill"] = "Filling form field", ["browser_navigate"] = "Opening page",
        ["browser_snapshot"] = "Capturing page snapshot", ["browser_take_screenshot"] = "Capturing screenshot", ["browser_type"] = "Typing on page",
        ["clarify"] = "Asking a question", ["cronjob"] = "Scheduling cron job", ["edit_file"] = "Editing file", ["execute_code"] = "Scripting",
        ["image_generate"] = "Generating image", ["list_files"] = "Listing files", ["memory"] = "Saving to memory", ["patch"] = "Patching file",
        ["read_file"] = "Reading file", ["search_files"] = "Searching files", ["session_search_recall"] = "Searching session history",
        ["terminal"] = "Running command", ["todo"] = "Updating todos", ["vision_analyze"] = "Analyzing image", ["web_extract"] = "Reading webpage",
        ["web_search"] = "Searching web", ["write_file"] = "Editing file", ["delegate_task"] = "Delegating",
    };

    /// <summary>A running tool's action: the known phrase, else "Running name". MCP prefixes are dropped.</summary>
    public static string ToolPending(string? name)
    {
        var bare = string.IsNullOrEmpty(name) ? "tool" : name.StartsWith("mcp__", StringComparison.Ordinal) ? name.Split("__")[^1] : name;
        return s_toolPending.TryGetValue(bare, out var phrase) ? phrase : $"Running {bare.Replace('_', ' ')}";
    }

    /// <summary>The strip's label for <paramref name="activity"/> after <paramref name="stepElapsed"/> in this step.</summary>
    public static (string Label, bool Prolonged) Label(TurnActivity activity, TimeSpan stepElapsed, string? model)
    {
        var name = string.IsNullOrWhiteSpace(model) ? null : ModelName(model);
        var prolonged = stepElapsed >= LongAfter;
        switch (activity.Kind)
        {
            case ActivityKind.Waiting:
                if (prolonged) return (name is null ? "Taking longer than usual" : $"Waiting for {name} · taking longer than usual", true);
                if (stepElapsed >= FirstTokenAfter && name is not null) return ($"Waiting for {name} · first token", false);
                return (name is null ? "Waiting for response" : $"Waiting for {name}", false);
            case ActivityKind.Reviewing:
                if (prolonged) return (name is null ? "Taking longer than usual" : $"Waiting for {name} · taking longer than usual", true);
                if (stepElapsed < SustainedAfter) return ("Reviewing tool output", false);
                return (name is null ? "Continuing…" : $"Continuing with {name}", false);
            case ActivityKind.Thinking:
                return (stepElapsed >= SustainedAfter ? "Still thinking" : "Thinking", prolonged);
            default:
                return (activity.Text, false);
        }
    }

    /// <summary>A model id as people say it: "claude-opus-5-5" → "Claude Opus 5.5"; a path keeps its last segment.</summary>
    public static string ModelName(string model)
    {
        var id = model.Replace('\\', '/').Split('/')[^1];
        var words = id.Split('-', StringSplitOptions.RemoveEmptyEntries).ToList();
        // Trailing single-digit parts are a version ("5-5" → "5.5").
        var version = new List<string>();
        while (words.Count > 1 && words[^1].All(char.IsAsciiDigit) && words[^1].Length <= 2) { version.Insert(0, words[^1]); words.RemoveAt(words.Count - 1); }
        var head = string.Join(' ', words.Select(w => w.Length > 0 && char.IsAsciiLetterLower(w[0]) ? char.ToUpperInvariant(w[0]) + w[1..] : w));
        return version.Count > 0 ? $"{head} {string.Join('.', version)}" : head;
    }
}
