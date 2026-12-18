using System.Text.RegularExpressions;

namespace Mercury.Core.Agents;

/// <summary>Reading a provider sign-in's progress (<c>GET /api/providers/oauth/&lt;id&gt;/poll/&lt;session&gt;</c>).</summary>
public static class OAuthFlow
{
    /// <summary>Null while the sign-in is still waiting on the person; empty once approved; else why it ended.</summary>
    public static string? Finished(OAuthPoll poll) => poll.Status switch
    {
        "pending" => null,
        "approved" => "",
        "expired" => "The sign-in timed out. Try again.",
        "cancelled" => "The sign-in was cancelled.",
        _ => poll.Error is { } error ? $"Couldn't sign in: {error}" : "Couldn't sign in.",
    };
}

/// <summary>Which <c>.env</c> keys the keys list shows, and what a new key may be called.</summary>
public static partial class EnvNames
{
    [GeneratedRegex("^[A-Z_][A-Z0-9_]{0,127}$")]
    private static partial Regex Name();

    /// <summary>An environment variable name: upper-case letters, digits and underscores, not starting with a digit.</summary>
    public static bool Valid(string name) => Name().IsMatch(name);

    /// <summary>Model providers' keys (or, with <paramref name="all"/>, every key but the ones a chat app's own setup
    /// owns), narrowed to those whose name, provider or description holds the filter.</summary>
    public static IEnumerable<EnvKey> Shown(IReadOnlyList<EnvKey> keys, bool all, string filter)
    {
        var text = filter.Trim();
        return keys.Where(k => !k.ChannelManaged && (all || k.Category == "provider" || k.IsSet && k.Category == "custom"))
            .Where(k => text.Length == 0 || k.Key.Contains(text, StringComparison.OrdinalIgnoreCase)
                || k.ProviderLabel.Contains(text, StringComparison.OrdinalIgnoreCase) || k.Description.Contains(text, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>A login's site as the vault stores it: an origin with its scheme (the gateway refuses a bare host).</summary>
public static class VaultLogins
{
    public static string Origin(string site)
    {
        var text = site.Trim().TrimEnd('/');
        return text.Contains("://", StringComparison.Ordinal) ? text : $"https://{text}";
    }
}
