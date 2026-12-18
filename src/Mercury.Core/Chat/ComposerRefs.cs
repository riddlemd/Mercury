using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Mercury.Core.Chat;

/// <summary>
/// One row of the composer's <c>@</c> menu, ready to paint and to insert.
/// </summary>
/// <param name="Kind">What the row is, for its icon: file, folder, url, image, tool, git, diff, staged or simple.</param>
/// <param name="Display">The row's name: what the inserted reference reads as (a URL's host and path, a path without <c>./</c>).</param>
/// <param name="Meta">The gateway's note beside it (a starter's description, <c>dir</c>).</param>
/// <param name="Insert">The text a pick puts in place of the typed <c>@…</c> token, exactly as the reference client sends it.</param>
/// <param name="KeepOpen">A starter (<c>@file:</c>): the menu stays open to browse what comes after it.</param>
/// <param name="Value">The path or link after <c>@kind:</c> (empty for starters and simple refs): Tab on a folder walks into it.</param>
public sealed record AtCompletion(string Kind, string Display, string Meta, string Insert, bool KeepOpen, string Value);

/// <summary>
/// The composer's <c>@</c> references, ported from the reference client (<c>use-at-completions.ts</c>,
/// <c>directive-text.tsx</c>, <c>rich-editor.ts</c>, <c>path-refs.ts</c>): the gateway's <c>complete.path</c> items made
/// into menu rows, the reference text a pick inserts, and the bare <c>@dir/file</c> paths promoted to typed references
/// before a message is sent.
/// </summary>
public static partial class ComposerRefs
{
    /// <summary>The directive kinds a bare <c>@</c> offers to start (the reference client's <c>REF_STARTERS</c>).</summary>
    public static readonly IReadOnlyList<string> Starters = ["file", "folder", "url", "image", "tool", "git"];

    private static readonly Dictionary<string, string> s_starterMeta = new()
    {
        ["file"] = "Attach a file reference", ["folder"] = "Attach a folder reference", ["url"] = "Attach a URL reference",
        ["image"] = "Attach an image reference", ["tool"] = "Attach a tool reference", ["git"] = "Attach git context",
    };

    /// <summary>The <c>word</c> <c>complete.path</c> is asked for, from what follows the typed <c>@</c>: a bare starter
    /// name asks for its listing (<c>@folder</c> → <c>@folder:</c>).</summary>
    public static string Word(string query) => Starters.Contains(query) ? $"@{query}:" : $"@{query}";

    /// <summary>The starter rows whose kind begins with what is typed (all of them for a bare <c>@</c>).</summary>
    public static IReadOnlyList<AtCompletion> StarterRows(string query)
    {
        var q = query.Trim().ToLowerInvariant();
        return [.. Starters.Where(k => q.Length == 0 || k.StartsWith(q, StringComparison.Ordinal))
            .Select(k => new AtCompletion(k, $"@{k}:", s_starterMeta[k], $"@{k}:", true, ""))];
    }

    /// <summary>
    /// The menu for <paramref name="query"/> from a <c>complete.path</c> answer; with no items (no session yet, a remote
    /// backend, an error) the matching starters, as the reference client falls back.
    /// </summary>
    public static IReadOnlyList<AtCompletion> Rows(string query, JsonNode? answer)
    {
        var rows = (answer?["items"] as JsonArray ?? []).OfType<JsonObject>().Select(Row).OfType<AtCompletion>().ToList();
        return rows.Count > 0 ? rows : StarterRows(query);
    }

    // `@file:src/a.ts` → a typed reference; `@diff`, `@staged`, an agent mention → inserted as written.
    private static AtCompletion? Row(JsonObject entry)
    {
        if (Str(entry, "text") is not { Length: > 0 } text) return null;
        var meta = Str(entry, "meta") ?? "";
        if (KindRe().Match(text) is { Success: true } m)
        {
            var (kind, rest) = (m.Groups[1].Value, m.Groups[2].Value);
            if (rest.Length == 0) return new AtCompletion(kind, Str(entry, "display") ?? $"@{kind}:", meta, text, true, "");
            return new AtCompletion(kind, ChipLabel(kind, rest), meta, $"@{kind}:{QuoteRefValue(rest)}", false, rest);
        }
        var simple = text.StartsWith("@diff", StringComparison.Ordinal) ? "diff" : text.StartsWith("@staged", StringComparison.Ordinal) ? "staged" : "simple";
        // A plugin's `@prefix:` starter is browsed like the built-in ones.
        return new AtCompletion(simple, Str(entry, "display") ?? text, meta, text, text.EndsWith(':'), "");
    }

    /// <summary>What a reference reads as: a link's host and path, a path without the completer's <c>./</c>
    /// (a folder keeps its trailing <c>/</c>); the reference client's <c>refChipLabel</c>.</summary>
    public static string ChipLabel(string kind, string value)
    {
        if (kind == "url")
        {
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return value;
            var path = (uri.AbsolutePath + uri.Query).TrimEnd('/');
            var host = uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host;
            return host + path is { Length: > 0 } label ? label : value;
        }
        var trimmed = value.StartsWith("./", StringComparison.Ordinal) ? value[2..] : value;
        return trimmed.Length > 0 ? trimmed : value;
    }

    /// <summary>A reference value as a committed reference carries it: always quoted, in backticks unless it holds one
    /// (then double, then single quotes); the reference client's <c>quoteRefValue</c>.</summary>
    public static string QuoteRefValue(string value) =>
        !value.Contains('`') ? $"`{value}`"
        : !value.Contains('"') ? $"\"{value}\""
        : !value.Contains('\'') ? $"'{value}'"
        : value;

    /// <summary>A reference value quoted only when it must be (a space, bracket or quote in it); the reference client's
    /// <c>formatRefValue</c>, which an attached link's <c>@url:</c> ref uses.</summary>
    public static string FormatRefValue(string value) =>
        !NeedsQuoting().IsMatch(value) ? value
        : !value.Contains('`') ? $"`{value}`"
        : !value.Contains('"') ? $"\"{value}\""
        : !value.Contains('\'') ? $"'{value}'"
        : value;

    /// <summary>What the Add URL dialog accepts: a full link (the reference client's <c>URL_HINT</c>).</summary>
    public static bool LooksLikeUrl(string text) => UrlHint().IsMatch(text.Trim());

    [GeneratedRegex(@"[\s()\[\]{}<>""'`]")]
    private static partial Regex NeedsQuoting();

    [GeneratedRegex(@"^https?://", RegexOptions.IgnoreCase)]
    private static partial Regex UrlHint();

    /// <summary>
    /// Rewrites bare <c>@path</c> tokens holding a <c>/</c> (a folder walked into and never committed) as typed
    /// <c>@file:</c>/<c>@folder:</c> references, leaving tokens inside a reference alone; the reference client's
    /// <c>pathifyRefs</c>, applied to every draft on its way out. A handle (<c>@name</c>) is left as it is.
    /// </summary>
    public static string Pathify(string text)
    {
        var fenced = ReferenceRe().Matches(text).Select(m => (Start: m.Index, End: m.Index + m.Length)).ToList();
        return BarePathRe().Replace(text, m =>
        {
            var start = m.Index;
            var path = m.Groups[1].Value;
            var trimmed = path.TrimEnd('/');
            if (trimmed.Length == 0 || fenced.Any(f => start >= f.Start && start < f.End)) return m.Value;
            return $"@{(path.EndsWith('/') ? "folder" : "file")}:{QuoteRefValue(trimmed)}";
        });
    }

    private static string? Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    [GeneratedRegex(@"^@(file|folder|url|image|tool|git):(.*)$", RegexOptions.Singleline)]
    private static partial Regex KindRe();

    // The reference client's REFERENCE_PATTERN (reference-kinds.ts): quoted values are tried before a bare one.
    [GeneratedRegex(@"@(file|folder|url|image|tool|line|terminal|session):(`[^`\n]+`|""[^""\n]+""|'[^'\n]+'|\S+)")]
    private static partial Regex ReferenceRe();

    // path-refs.ts BARE_PATH_RE: an `@` not glued to a word, no kind prefix, and a `/` somewhere in the token.
    [GeneratedRegex(@"(?<![\w@/])@((?!(?:file|folder|url|image|tool|line|terminal|session|git):)[^\s@:]*/[^\s@:]*)")]
    private static partial Regex BarePathRe();
}
