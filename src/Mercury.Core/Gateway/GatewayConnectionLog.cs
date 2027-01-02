using System.Globalization;
using System.Text.RegularExpressions;

namespace Mercury.Core.Gateway;

/// <summary>
/// The connection log lines a <see cref="GatewayService"/> writes to <c>peer-links.log</c> (one per connect attempt and one
/// per drop of a live link), so an outage can be read back afterwards. Never a token, a header value or a full address:
/// addresses shrink to host and port, and the target's own secrets are blanked wherever they appear.
/// </summary>
public static partial class GatewayConnectionLog
{
    private const int MaxError = 240;

    /// <summary>How a machine is named in the log when its service has no label: this device, or a remote's host only.</summary>
    public static string HostLabel(GatewayTarget target) => target is GatewayTarget.Remote r ? r.BaseUrl.Host : "This device";

    /// <summary>One attempt's line: its number since the link was last up, how it ended, how long it took, whether a nudge
    /// cut the wait before it, how long the link had been down (on success after a drop), the pause before the next try,
    /// and <c>hello</c> when the open chats caught up through one <c>client.hello</c>.</summary>
    public static string Attempt(int attempt, string result, TimeSpan took, string? error, TimeSpan? next, bool afterNudge, TimeSpan? down, GatewayTarget target,
        bool hello = false)
    {
        var line = $"gateway attempt={attempt} result={result} took={Span(took)}";
        if (afterNudge) line += " nudged";
        if (down is { } d) line += $" down={Span(d)}";
        if (hello) line += " hello";
        if (next is { } n) line += $" next={Span(n)}";
        return line + ErrorPart(error, target);
    }

    /// <summary>A live link ended: how long it had been up and why.</summary>
    public static string Drop(TimeSpan? up, string? error, GatewayTarget target) =>
        "gateway dropped" + (up is { } u ? $" up={Span(u)}" : "") + ErrorPart(error, target);

    private static string ErrorPart(string? error, GatewayTarget target) =>
        string.IsNullOrWhiteSpace(error) ? "" : $" error=\"{Clean(error, target)}\"";

    /// <summary>Under a minute in tenths of a second, then minutes and seconds, then hours and minutes.</summary>
    public static string Span(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        if (t.TotalSeconds < 60) return t.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + "s";
        if (t.TotalHours < 1) return $"{(int)t.TotalMinutes}m{t.Seconds:00}s";
        return $"{(int)t.TotalHours}h{t.Minutes:00}m";
    }

    /// <summary>An error made safe for the log: one line, secrets blanked, addresses as host:port, quotes made single, capped.</summary>
    public static string Clean(string error, GatewayTarget target)
    {
        var text = error;
        if (target is GatewayTarget.Remote remote)
        {
            foreach (var secret in new[] { remote.SessionToken }.Concat(remote.Headers?.Values ?? []))
                if (!string.IsNullOrEmpty(secret)) text = text.Replace(secret, "***", StringComparison.Ordinal);
        }
        text = Address().Replace(text, m => m.Groups["host"].Value);
        text = Credential().Replace(text, m => m.Groups["key"].Value + "=***");
        text = text.Replace('\r', ' ').Replace('\n', ' ').Replace('"', '\'');
        text = Spaces().Replace(text, " ").Trim();
        return text.Length > MaxError ? text[..MaxError] + "…" : text;
    }

    // scheme://[userinfo@]host[:port][/path][?query][#frag] → host[:port]
    [GeneratedRegex(@"[a-zA-Z][a-zA-Z0-9+.-]*://(?:[^\s/@]*@)?(?<host>[^\s/?#:]+(?::\d+)?)[^\s]*")]
    private static partial Regex Address();

    [GeneratedRegex(@"(?<key>token|ticket|key|secret|password)=[^&\s'""]*", RegexOptions.IgnoreCase)]
    private static partial Regex Credential();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex Spaces();
}
