using System.Text;
using System.Text.RegularExpressions;

namespace Mercury.Core.ChatItems;

public enum ChatArtifactKind { Code, Html, Svg }

/// <summary>What a fenced block turned out to be: a page, a large graphic or long code.</summary>
public sealed record ArtifactDetection(ChatArtifactKind Kind, string Language, string Title);

/// <summary>A page, graphic or long piece of code the agent wrote in the chat; a changed rewrite of it is a new version.</summary>
/// <param name="Versions">Oldest first; the last is the current one.</param>
public sealed record ChatArtifact(string Id, ChatArtifactKind Kind, string Language, string Title, DateTimeOffset Time, IReadOnlyList<string> Versions);

/// <summary>
/// Hermes desktop's artifacts (<c>lib/artifact-detect.ts</c>, <c>store/artifacts.ts</c>): a fenced block in an assistant
/// message that is unambiguously a document, a large standalone graphic, or long enough to drown the conversation.
/// One artifact is one (kind, language, title) slug; the same slug with new content appends a version.
/// </summary>
public static partial class ChatItemArtifacts
{
    public const int HtmlDocMinChars = 160, HtmlFragmentMinChars = 1200, SvgMinChars = 2000, CodeMinLines = 48, CodeMinChars = 3000;
    public const int MaxArtifacts = 24, MaxVersions = 20;

    private static readonly HashSet<string> s_htmlLanguages = ["html", "htm", "xhtml"];

    // Fences with their own renderer, or prose-ish ones, are never artifacts.
    private static readonly HashSet<string> s_nonArtifact =
        ["", "console", "diff", "listing", "log", "logs", "markdown", "md", "mermaid", "output", "patch", "plain", "plaintext", "shell-session", "stdout", "text", "txt"];

    private static readonly HashSet<string> s_nonCodeFence = ["", "text", "plain", "plaintext", "md", "markdown"];

    private static readonly HashSet<string> s_commonCode =
    [
        "bash", "c", "cpp", "css", "diff", "go", "html", "java", "javascript", "js", "json", "jsx", "markdown", "md", "php", "python", "py", "ruby", "rust", "rs",
        "sh", "sql", "swift", "tsx", "ts", "typescript", "xml", "yaml", "yml",
    ];

    [GeneratedRegex(@"<!doctype\s+html|<html[\s>]|<head[\s>]|<body[\s>]", RegexOptions.IgnoreCase)] private static partial Regex HtmlDoc();
    [GeneratedRegex(@"<[a-z][a-z0-9-]*(\s[^>]*)?>", RegexOptions.IgnoreCase)] private static partial Regex HtmlTag();
    [GeneratedRegex(@"<svg[\s>]", RegexOptions.IgnoreCase)] private static partial Regex SvgTag();
    [GeneratedRegex(@"^[a-z0-9][a-z0-9+#-]*$", RegexOptions.IgnoreCase)] private static partial Regex ValidLanguage();
    [GeneratedRegex(@"(?:^|\n)\s*(?:export\s+)?(?:default\s+)?(?:async\s+)?(?:function|class|struct|interface|enum|trait|impl|def|fn)\s+([A-Za-z_$][\w$]*)")] private static partial Regex CodeDeclaration();
    [GeneratedRegex(@"^\s*(?://|#|--|<!--|/\*)\s*([\w./-]+\.[a-z0-9]{1,8})\b", RegexOptions.IgnoreCase)] private static partial Regex FilenameComment();
    [GeneratedRegex(@"(^|\s)(const|let|var|function|class|import|export|return|if|for|while|switch)\b", RegexOptions.IgnoreCase | RegexOptions.Multiline)] private static partial Regex SignalKeywords();
    [GeneratedRegex(@"=>|==|===|!=|!==|\{|\}|;|</?[a-z][^>]*>", RegexOptions.IgnoreCase)] private static partial Regex SignalSymbols();
    [GeneratedRegex(@"^\s*(#include|SELECT|INSERT|UPDATE|DELETE|CREATE|DROP)\b", RegexOptions.IgnoreCase | RegexOptions.Multiline)] private static partial Regex SignalStatements();
    [GeneratedRegex(@"\*\*[^*]+\*\*")] private static partial Regex Bold();
    [GeneratedRegex(@"`[^`\n]+`")] private static partial Regex InlineCode();
    [GeneratedRegex(@"^\s*[-*]\s+\S+", RegexOptions.Multiline)] private static partial Regex BulletLine();
    [GeneratedRegex(@"[.!?](?:\s|$)")] private static partial Regex SentenceEnd();
    [GeneratedRegex(@"^[A-Za-z0-9_][\w.-]*\s*[:=]\s*\S")] private static partial Regex ConfigSeparator();
    [GeneratedRegex(@"^[A-Za-z0-9_][\w.-]*$")] private static partial Regex ConfigKey();

    public static string SanitizeLanguage(string tag)
    {
        var first = tag.Trim().Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        return ValidLanguage().IsMatch(first) && first.Length <= 16 ? first.ToLowerInvariant() : "";
    }

    private static int CountLines(string text) => text.Count(c => c == '\n') + 1;

    private static string StripTags(string value) => Regex.Replace(Regex.Replace(value, "<[^>]*>", " "), @"\s+", " ").Trim();

    private static string TitleFromTag(string content, string tag)
    {
        var match = Regex.Match(content, $@"<{tag}[^>]*>([\s\S]*?)</{tag}>", RegexOptions.IgnoreCase);
        if (!match.Success) return "";
        var text = StripTags(match.Groups[1].Value);
        return text.Length > 80 ? text[..80] : text;
    }

    private static string CodeTitle(string language, string content)
    {
        var head = content.Length > 2000 ? content[..2000] : content;
        if (FilenameComment().Match(head) is { Success: true } file) return file.Groups[1].Value;
        if (CodeDeclaration().Match(head) is { Success: true } decl) return decl.Groups[1].Value;
        return language;
    }

    /// <summary>Whether the fenced block is an artifact, and which: null for an ordinary snippet.</summary>
    public static ArtifactDetection? Detect(string? language, string? code)
    {
        var trimmed = (code ?? "").Trim();
        if (trimmed.Length == 0) return null;
        var clean = SanitizeLanguage(language ?? "");

        if (s_htmlLanguages.Contains(clean))
        {
            var isDocument = HtmlDoc().IsMatch(trimmed);
            if ((isDocument && trimmed.Length >= HtmlDocMinChars) || (!isDocument && trimmed.Length >= HtmlFragmentMinChars && HtmlTag().IsMatch(trimmed)))
            {
                var title = TitleFromTag(trimmed, "title");
                if (title.Length == 0) title = TitleFromTag(trimmed, "h1");
                return new(ChatArtifactKind.Html, clean, title.Length > 0 ? title : "HTML");
            }
            return null;
        }

        if (clean == "svg")
        {
            // A small svg fence keeps its inline embed; only a large standalone graphic graduates.
            if (trimmed.Length >= SvgMinChars && SvgTag().IsMatch(trimmed))
                return new(ChatArtifactKind.Svg, clean, TitleFromTag(trimmed, "title") is { Length: > 0 } t ? t : "SVG");
            return null;
        }

        if (s_nonArtifact.Contains(clean)) return null;
        if (trimmed.Length < CodeMinChars && CountLines(trimmed) < CodeMinLines) return null;
        if (IsLikelyProseCodeBlock(clean, trimmed)) return null;
        return new(ChatArtifactKind.Code, clean, CodeTitle(clean, trimmed));
    }

    // ---- prose check (lib/markdown-code.ts isLikelyProseCodeBlock) ----

    private sealed record Signals(int BulletLines, int CodeSignals, bool HasMarkdown, int ProseLines, string Trimmed);

    private static Signals SignalsOf(string body)
    {
        var trimmed = body.Trim();
        var prose = trimmed.Split('\n').Count(line => line.Trim() is { Length: > 0 } l && (char.IsAsciiLetterOrDigit(l[0]) || l[0] is '"' or '\'' or '`' or '*' or '-'));
        return new(BulletLine().Matches(trimmed).Count,
            SignalKeywords().Matches(trimmed).Count + SignalSymbols().Matches(trimmed).Count + SignalStatements().Matches(trimmed).Count,
            Bold().Matches(trimmed).Count + InlineCode().Matches(trimmed).Count > 0, prose, trimmed);
    }

    private static bool IsConfigDirectiveLine(string line)
    {
        var trimmed = line.Trim();
        if (ConfigSeparator().IsMatch(trimmed)) return true;
        var tokens = Regex.Split(trimmed, @"\s+");
        return tokens.Length is >= 2 and <= 3 && ConfigKey().IsMatch(tokens[0]);
    }

    /// <summary>Config, key/value and indented listings are structured text, not wrapped prose.</summary>
    public static bool IsLikelyStructuredText(string body)
    {
        var lines = body.Split('\n').Where(l => l.Trim().Length > 0).ToArray();
        if (lines.Length < 2) return false;
        if (lines.Any(l => Regex.IsMatch(l, @"^\s+\S"))) return true;
        if (lines.Any(l => SentenceEnd().IsMatch(l.Trim()))) return false;
        var config = lines.Count(IsConfigDirectiveLine);
        return config >= Math.Max(2, (int)Math.Ceiling(lines.Length * 0.6));
    }

    public static bool IsLikelyProseCodeBlock(string? language, string? code)
    {
        var clean = SanitizeLanguage(language ?? "");
        var s = SignalsOf(code ?? "");
        if (s.Trimmed.Length == 0 || s.CodeSignals >= 3) return false;
        if (s.BulletLines >= 1 && (s.HasMarkdown || s.ProseLines >= 2)) return true;
        if (IsLikelyStructuredText(code ?? "")) return false;
        if (s_nonCodeFence.Contains(clean)) return s.ProseLines >= 3 && s.CodeSignals == 0;
        return !s_commonCode.Contains(clean) && s.ProseLines >= 2 && s.CodeSignals <= 1;
    }

    // ---- identity and versions ----

    /// <summary>The same (kind, language, title) in a chat is one artifact the model keeps iterating on.</summary>
    public static string Slug(ArtifactDetection d)
    {
        var title = Regex.Replace(d.Title.ToLowerInvariant(), @"[^\p{L}\p{N}]+", "-").Trim('-');
        if (title.Length > 48) title = title[..48];
        return $"{d.Kind.ToString().ToLowerInvariant()}:{d.Language}:{(title.Length == 0 ? "untitled" : title)}";
    }

    /// <summary>The fenced blocks in a text as (language, body); an unclosed fence runs to the end, as a stream's last one does.</summary>
    public static IReadOnlyList<(string Language, string Body)> Fences(string text)
    {
        var result = new List<(string, string)>();
        string? marker = null; // the fence's character run
        string language = "";
        var body = new StringBuilder();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var stripped = line.TrimStart(' ');
            var indent = line.Length - stripped.Length;
            if (marker is null)
            {
                if (indent <= 3 && (stripped.StartsWith("```", StringComparison.Ordinal) || stripped.StartsWith("~~~", StringComparison.Ordinal)))
                {
                    var run = stripped.TakeWhile(c => c == stripped[0]).Count();
                    marker = new string(stripped[0], run);
                    language = stripped[run..].Trim();
                    body.Clear();
                }
                continue;
            }
            var closing = indent <= 3 && stripped.Length >= marker.Length && stripped.All(c => c == marker[0]);
            if (closing)
            {
                result.Add((language, body.ToString().TrimEnd('\n')));
                marker = null;
                continue;
            }
            body.Append(line).Append('\n');
        }
        if (marker is not null) result.Add((language, body.ToString().TrimEnd('\n')));
        return result;
    }

    /// <summary>The artifacts in these assistant texts, in order, newest first. Same slug and same content is one version;
    /// same slug with new content appends one; the newest title that has one wins.</summary>
    public static IReadOnlyList<ChatArtifact> Collect(IEnumerable<(string Text, DateTimeOffset Time)> assistantTexts)
    {
        var bySlug = new Dictionary<string, (ChatArtifact Artifact, List<string> Versions)>();
        var order = new List<string>();
        foreach (var (text, time) in assistantTexts)
        {
            if (!text.Contains("```", StringComparison.Ordinal) && !text.Contains("~~~", StringComparison.Ordinal)) continue;
            foreach (var (language, body) in Fences(text))
            {
                if (Detect(language, body) is not { } detection) continue;
                var content = body.Trim();
                var slug = Slug(detection);
                if (bySlug.TryGetValue(slug, out var held))
                {
                    if (held.Versions.Contains(content)) continue;
                    held.Versions.Add(content);
                    if (held.Versions.Count > MaxVersions) held.Versions.RemoveAt(0);
                    bySlug[slug] = (held.Artifact with { Title = detection.Title.Length > 0 ? detection.Title : held.Artifact.Title, Time = time }, held.Versions);
                }
                else
                {
                    bySlug[slug] = (new ChatArtifact(slug, detection.Kind, detection.Language, detection.Title, time, []), [content]);
                    order.Add(slug);
                }
            }
        }
        return [.. order.Select(s => bySlug[s]).Select(p => p.Artifact with { Versions = [.. p.Versions] })
            .Select((a, i) => (a, i)).OrderByDescending(p => p.a.Time).ThenByDescending(p => p.i).Select(p => p.a).Take(MaxArtifacts)];
    }
}
