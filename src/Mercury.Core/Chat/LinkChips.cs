using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Mercury.Core.Chat;

public enum ChipKind { GithubPr, GithubIssue, Linear }

/// <summary>A link in a reply that reads better as a small chip: a GitHub pull request or issue, a Linear issue.</summary>
public sealed record LinkChip(ChipKind Kind, string Owner, string Repo, int Number, string Workspace, string Identifier, string Slug)
{
    /// <summary>The chip's own words: <c>owner/repo#12</c>, or <c>ENG-123</c>.</summary>
    public string Label => Kind == ChipKind.Linear ? Identifier : $"{Owner}/{Repo}#{Number}";

    /// <summary>One key per target, for caching previews.</summary>
    public string Key => Kind switch
    {
        ChipKind.Linear => $"linear:{Workspace.ToLowerInvariant()}/{Identifier.ToUpperInvariant()}",
        ChipKind.GithubPr => $"pr:{Owner.ToLowerInvariant()}/{Repo.ToLowerInvariant()}#{Number}",
        _ => $"issue:{Owner.ToLowerInvariant()}/{Repo.ToLowerInvariant()}#{Number}",
    };

    public string KindName => Kind switch { ChipKind.Linear => "linear", ChipKind.GithubPr => "pr", _ => "issue" };
}

/// <summary>Recognises the links that become chips, with the validation Hermes desktop applies before it asks anything.</summary>
public static class LinkChips
{
    private static readonly Regex s_owner = new(@"^[A-Za-z0-9](?:[A-Za-z0-9]|-(?=[A-Za-z0-9])){0,38}$", RegexOptions.Compiled);
    private static readonly Regex s_repo = new(@"^[A-Za-z0-9._-]{1,100}$", RegexOptions.Compiled);
    private static readonly Regex s_workspace = new(@"^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$", RegexOptions.Compiled);
    private static readonly Regex s_identifier = new(@"^[A-Za-z][A-Za-z0-9]{0,9}-[1-9][0-9]{0,9}$", RegexOptions.Compiled);
    private static readonly Regex s_githubPath = new(@"^/([^/]+)/([^/]+)/(pull|issues)/(\d{1,10})(?:/[^?#]*)?/?$", RegexOptions.Compiled);
    private static readonly Regex s_linearPath = new(@"^/([^/]+)/issue/([^/]+)(?:/([^/]*))?/?$", RegexOptions.Compiled);
    private static readonly Regex s_restatedShort = new(@"^(?:(?:pr|pull request|issue)\s*)?#(\d+)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary><c>https://github.com/owner/repo/pull/N</c> (or <c>/issues/N</c>, with a tab or fragment) and
    /// <c>https://linear.app/workspace/issue/ABC-1[/slug]</c>; anything else is an ordinary link.</summary>
    public static LinkChip? Classify(string? href)
    {
        if (string.IsNullOrWhiteSpace(href) || !Uri.TryCreate(href.Trim(), UriKind.Absolute, out var url)) return null;
        if (url.Scheme is not ("https" or "http") || url.UserInfo.Length > 0 || !url.IsDefaultPort) return null;
        var host = url.Host.ToLowerInvariant();
        var path = Uri.UnescapeDataString(url.AbsolutePath);
        if (host is "github.com" or "www.github.com")
        {
            var m = s_githubPath.Match(path);
            if (!m.Success) return null;
            var (owner, repo, digits) = (m.Groups[1].Value, m.Groups[2].Value, m.Groups[4].Value);
            if (!s_owner.IsMatch(owner) || !s_repo.IsMatch(repo) || digits.StartsWith('0')) return null;
            if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number < 1) return null;
            return new LinkChip(m.Groups[3].Value == "pull" ? ChipKind.GithubPr : ChipKind.GithubIssue, owner, repo, number, "", "", "");
        }
        if (host is "linear.app" or "www.linear.app")
        {
            var m = s_linearPath.Match(path);
            if (!m.Success) return null;
            var (workspace, identifier) = (m.Groups[1].Value, m.Groups[2].Value);
            if (!s_workspace.IsMatch(workspace) || !s_identifier.IsMatch(identifier)) return null;
            return new LinkChip(ChipKind.Linear, "", "", 0, workspace.ToLowerInvariant(), identifier.ToUpperInvariant(), m.Groups[3].Value);
        }
        return null;
    }

    /// <summary>True when a link's visible text only restates its target (empty, the bare URL, <c>#12</c>, <c>PR #12</c>, the
    /// Linear identifier), so the chip may put its own label there. Any other authored label is kept.</summary>
    public static bool IsRestated(string? label, LinkChip chip)
    {
        var text = (label ?? "").Trim();
        if (text.Length == 0) return true;
        if (chip.Kind == ChipKind.Linear && text.Equals(chip.Identifier, StringComparison.OrdinalIgnoreCase)) return true;
        var other = Classify(Regex.IsMatch(text, "^https?://", RegexOptions.IgnoreCase) ? text : "https://" + text);
        if (other is not null && other.Key == chip.Key) return true;
        if (chip.Kind == ChipKind.Linear) return false;
        var short_ = s_restatedShort.Match(text);
        return short_.Success && short_.Groups[1].Value == chip.Number.ToString(CultureInfo.InvariantCulture);
    }
}

/// <summary>How a chip's target stands, as the gateway reports it: the state word, the CSS state and the title.</summary>
public sealed record LinkPreview(string State, string Title, string Detail)
{
    /// <summary>A pull request answer of <c>GET /api/git/github-pr</c>: draft and merged win over <c>state</c>.</summary>
    public static LinkPreview? FromPullRequest(JsonNode? body)
    {
        if (body is not JsonObject o || o["title"] is not JsonValue t || !t.TryGetValue<string>(out var title)) return null;
        var state = Flag(o, "merged") ? "merged" : Flag(o, "draft") ? "draft" : o["state"]?.ToString() == "closed" ? "closed" : "open";
        return new LinkPreview(state, title, "");
    }

    /// <summary>A Linear answer of <c>GET /api/linear/issue</c>: the team's own state name, else its type.</summary>
    public static LinkPreview? FromLinear(JsonNode? body)
    {
        if (body is not JsonObject o || o["title"] is not JsonValue t || !t.TryGetValue<string>(out var title)) return null;
        var type = o["stateType"]?.ToString() ?? "";
        if (type is not ("backlog" or "canceled" or "completed" or "started" or "triage" or "unstarted")) return null;
        var name = o["stateName"]?.ToString();
        var fallback = type switch
        {
            "backlog" => "Backlog", "canceled" => "Canceled", "completed" => "Completed", "started" => "In progress",
            "triage" => "Triage", _ => "Todo",
        };
        return new LinkPreview(type, title, string.IsNullOrWhiteSpace(name) ? fallback : name);
    }

    private static bool Flag(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
}

/// <summary>
/// Chip previews through the gateway, as Hermes desktop does: the gateway holds the GitHub and Linear credentials and
/// makes the call, Mercury only reads <c>/api/git/github-pr</c> and <c>/api/linear/issue</c>. One lookup per target is
/// shared by every chip that names it; a definite answer is kept, a failure is retried after a minute. GitHub issues
/// have no preview route (desktop has none either), so they stay plain chips.
/// </summary>
public sealed class LinkPreviews(Func<string, string?, CancellationToken, Task<JsonNode?>> fetch, Func<DateTimeOffset>? clock = null)
{
    private static readonly TimeSpan s_retryAfter = TimeSpan.FromMinutes(1);
    private readonly Dictionary<string, (Task<LinkPreview?> Task, DateTimeOffset? FailedAt)> _cache = new(StringComparer.Ordinal);
    private readonly Func<DateTimeOffset> _now = clock ?? (() => DateTimeOffset.UtcNow);

    /// <summary>The preview, or null when there is none (an issue, an unknown target, no credentials, offline).</summary>
    public Task<LinkPreview?> GetAsync(LinkChip chip, string? profile, CancellationToken ct = default)
    {
        if (chip.Kind == ChipKind.GithubIssue) return Task.FromResult<LinkPreview?>(null);
        var key = $"{profile}|{chip.Key}";
        lock (_cache)
        {
            if (_cache.TryGetValue(key, out var held) && (held.FailedAt is null || _now() - held.FailedAt < s_retryAfter)) return held.Task;
            var task = LoadAsync(chip, profile, key, ct);
            _cache[key] = (task, null);
            return task;
        }
    }

    private async Task<LinkPreview?> LoadAsync(LinkChip chip, string? profile, string key, CancellationToken ct)
    {
        var path = chip.Kind == ChipKind.Linear
            ? $"/api/linear/issue?workspace={Uri.EscapeDataString(chip.Workspace)}&identifier={Uri.EscapeDataString(chip.Identifier)}"
            : $"/api/git/github-pr?owner={Uri.EscapeDataString(chip.Owner)}&repo={Uri.EscapeDataString(chip.Repo)}&number={chip.Number}";
        LinkPreview? preview = null;
        await Task.Yield(); // the entry is stored before a failure can rewrite it
        try
        {
            var body = await fetch(path, profile, ct).ConfigureAwait(false);
            preview = chip.Kind == ChipKind.Linear ? LinkPreview.FromLinear(body) : LinkPreview.FromPullRequest(body);
        }
        catch (Exception e) when (e is not OperationCanceledException) { }
        if (preview is null)
            lock (_cache) _cache[key] = (Task.FromResult<LinkPreview?>(null), _now());
        return preview;
    }
}
