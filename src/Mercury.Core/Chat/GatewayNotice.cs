using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Mercury.Core.Chat;

/// <summary>
/// Rows the gateway writes in the person's name that nobody typed: a subagent or background process finishing, a
/// model or personality switch, a resumed turn. They show as one quiet line with the result folded under it, never as
/// the person's own message. <c>hidden</c> rows are model scaffolding and show not at all.
/// </summary>
public static partial class GatewayNotice
{
    public static readonly IReadOnlySet<string> Kinds = new HashSet<string>(StringComparer.Ordinal)
    {
        "async_delegation_complete", "process_complete", "internal_notification", "model_switch", "auto_continue", "personality_switch",
    };

    public const string Hidden = "hidden";

    public static bool IsNotice(string? displayKind) => displayKind is not null && Kinds.Contains(displayKind);

    /// <summary>The line's text: the gateway's own <c>display_text</c>, else the reference client's words for the kind.</summary>
    public static string Title(string kind, JsonNode? displayMetadata)
    {
        var meta = Metadata(displayMetadata);
        if (meta?["display_text"] is JsonValue v && v.TryGetValue<string>(out var text) && text.Trim().Length > 0) return text.Trim();
        var count = meta?["task_count"] is JsonValue c && c.TryGetValue<int>(out var n) ? n : (int?)null;
        return kind switch
        {
            "async_delegation_complete" => count is { } k ? $"{k} background agent{(k == 1 ? "" : "s")} finished" : "Background agent work finished",
            "process_complete" => "Background process finished",
            "model_switch" => "Model changed",
            "auto_continue" => "Resumed interrupted turn",
            "personality_switch" => "Personality changed",
            _ => "Hermes notice",
        };
    }

    /// <summary>What folds under the line: the results inside the raw text, without the gateway's envelope (the
    /// <c>[IMPORTANT: …]</c> wrapper, the batch and task headers, the transcript footer). Null when nothing is left.</summary>
    public static string? Body(string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return null;
        IEnumerable<string> bodies = [content];
        if (content.StartsWith("[IMPORTANT: ", StringComparison.Ordinal))
        {
            bodies = BlockSplit().Split(content)
                .Select(b => ImportantClose().Replace(ImportantOpen().Replace(b, ""), ""))
                .Where(b => !ProcessBatchHeader().IsMatch(b));
        }
        else if (content.StartsWith("[ASYNC DELEGATION", StringComparison.Ordinal))
        {
            if (content.StartsWith("[ASYNC DELEGATION BATCH COMPLETE", StringComparison.Ordinal))
                bodies = TaskHeader().Split(content).Skip(1);
            else
                bodies = ResultHeader().Match(content) is { Success: true } m ? [content[(m.Index + m.Length)..]] : [];
        }
        var text = string.Join("\n\n", bodies.Select(b => TranscriptFooter().Replace(b, "").Trim()).Where(b => b.Length > 0));
        return text.Length > 0 ? text : null;
    }

    // display_metadata may arrive as an object, or from an older backend as JSON text.
    private static JsonObject? Metadata(JsonNode? node) => node switch
    {
        JsonObject o => o,
        JsonValue v when v.TryGetValue<string>(out var s) => TryParse(s),
        _ => null,
    };

    private static JsonObject? TryParse(string s)
    {
        try { return JsonNode.Parse(s) as JsonObject; }
        catch (JsonException) { return null; }
    }

    [GeneratedRegex(@"\n\n(?=\[IMPORTANT: )")]
    private static partial Regex BlockSplit();

    [GeneratedRegex(@"^\[IMPORTANT:\s*")]
    private static partial Regex ImportantOpen();

    [GeneratedRegex(@"\]$")]
    private static partial Regex ImportantClose();

    [GeneratedRegex(@"^\d+ background processes completed\.")]
    private static partial Regex ProcessBatchHeader();

    // Task goals can span lines; stopping at a newline would leak the next goal into the body.
    [GeneratedRegex(@"^--- [✓✗⚠] TASK \d+/\d+(?:: [\s\S]*?)? {2}\(status=[^\n]*\) ---\r?\n", RegexOptions.Multiline)]
    private static partial Regex TaskHeader();

    [GeneratedRegex(@"^--- (?:RESULT|ERROR) ---\r?\n", RegexOptions.Multiline)]
    private static partial Regex ResultHeader();

    [GeneratedRegex(@"\nFull live transcript \(complete tool/assistant trace\): [^\n]*\n*$")]
    private static partial Regex TranscriptFooter();
}
