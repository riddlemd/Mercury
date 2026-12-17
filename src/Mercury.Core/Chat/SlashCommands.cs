using System.Text.Json.Nodes;

namespace Mercury.Core.Chat;

/// <summary>One completion for a partly typed slash command, as <c>complete.slash</c> lists it.</summary>
public sealed record SlashCompletion(string Name, string Display, string Description);

/// <summary>What the window does after a slash command that is not the chat's own to run.</summary>
public enum CommandOutcome { Done, NewChat, OpenModelPicker, Stop }

/// <summary>
/// Slash commands. Most run on the gateway (<c>slash.exec</c>: text to show, or a prompt to send); the few the
/// gateway leaves to the client (compression, new chat, model, stop, title) are mapped to their own requests here.
/// </summary>
public static class SlashCommands
{
    /// <summary>"/compress here 3" → ("compress", "here 3"); null when the text is not a command.</summary>
    public static (string Name, string Arg)? Parse(string text)
    {
        var t = text.Trim();
        // "//" escapes a message that starts with a slash; a bare "/" or "/ x" is not a command either.
        if (t.Length < 2 || t[0] != '/' || t[1] == '/' || char.IsWhiteSpace(t[1])) return null;
        var space = t.IndexOfAny([' ', '\n', '\t']);
        var name = (space < 0 ? t[1..] : t[1..space]).ToLowerInvariant();
        var arg = space < 0 ? "" : t[(space + 1)..].Trim();
        return (name, arg);
    }

    /// <summary>The text to send for a message typed with the "//" escape: one slash dropped.</summary>
    public static string Unescape(string text) => text.TrimStart().StartsWith("//", StringComparison.Ordinal) ? text.TrimStart()[1..] : text;

    /// <summary>The commands the gateway refuses because a client runs them; the rest go to <c>slash.exec</c>.</summary>
    public static readonly IReadOnlySet<string> ClientCommands = new HashSet<string>(StringComparer.Ordinal)
    {
        "compress", "compact", "new", "reset", "clear", "model", "stop", "title",
    };

    public static IReadOnlyList<SlashCompletion> ParseCompletions(JsonNode? result) =>
        [.. (result?["items"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(i => i["kind"] is not JsonValue k || k.GetValue<string>() is "command" or "skill" or "plugin")
            .Select(i => (Name: Str(i, "text"), Display: Str(i, "display"), Meta: Str(i, "meta") ?? ""))
            .Where(i => i.Name is { Length: > 0 })
            .Select(i => new SlashCompletion(i.Name!, i.Display ?? "/" + i.Name, i.Meta))];

    /// <summary>A compression result in words: its headline, the preview's lines, or why nothing changed.</summary>
    public static string CompressReport(JsonObject? result)
    {
        if (result is null) return "Compressed.";
        if (Str(result, "status") == "preview")
            return "**Preview** (nothing changed)\n\n" + string.Join("\n", (result["lines"] as JsonArray ?? []).OfType<JsonValue>().Select(v => v.ToString()));
        var summary = result["summary"] as JsonObject;
        if (Str(result, "status") == "noop" || summary?["noop"] is JsonValue { } n && n.TryGetValue<bool>(out var noop) && noop)
            return Str(summary, "headline") ?? "Nothing to compress yet.";
        return Str(summary, "headline") ?? Str(result, "headline") ?? "Compressed.";
    }

    private static string? Str(JsonObject? o, string key) =>
        o?[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
}
