using System.Text.RegularExpressions;

namespace Mercury.Core.Sessions;

public enum ProblemKind { NotSignedIn, SignInExpired, SignInRejected, RateLimited, Unknown, MemorySettings, DuplicateSignIns }

/// <summary>A failure in plain words: what happened, and the command that fixes it when one is known.</summary>
public sealed record ProblemWording(ProblemKind Kind, string Reason, string? Command)
{
    /// <summary>Failures that signing in again fixes; once the provider is signed in they are stale.</summary>
    public bool IsSignIn => Kind is ProblemKind.NotSignedIn or ProblemKind.SignInExpired or ProblemKind.SignInRejected;
}

/// <summary>
/// Turns the raw error a Hermes delivery receipt records into a plain reason and a fix command. The patterns follow Hermes's
/// own wording (<c>hermes_cli/runtime_provider.py</c> missing credentials, <c>agent/error_classifier.py</c> auth patterns,
/// <c>bots/failure_reasons.py</c> classifier order: auth outranks rate limit); the raw text itself is shown only under details.
/// </summary>
public static partial class AgentProblemWording
{
    public const string UnknownReason = "A message sent to it didn't run";

    // Display name and `hermes auth add` id of the providers whose names show up in error text.
    private static readonly (string Keyword, string Name, string Slug)[] Providers =
    [
        ("anthropic", "Anthropic", "anthropic"),
        ("claude", "Anthropic", "anthropic"),
        ("codex", "Codex", "openai-codex"),
        ("nous", "Nous Portal", "nous"),
        ("openrouter", "OpenRouter", "openrouter"),
        ("xai", "xAI", "xai-oauth"),
    ];

    /// <summary>A Honcho settings problem in plain words: the popover's title, the tooltip reason and the sentence.</summary>
    public sealed record MemoryWording(string Title, string Reason, string Text);

    public static MemoryWording ForMemory(HonchoMismatch memory, string agentLabel) => memory.Fixed
        ? new("Memory settings fixed", "Memory settings fixed", $"The memory settings for {agentLabel} are now saved under \"{memory.NewKey}\". Restart its gateway for memory to resume.")
        : new("Memory settings are under an old name", "Memory settings are under an old name",
            $"Honcho memory is paused for {agentLabel} because its settings are saved under \"{memory.OldKey}\" from before a rename. Fix moves them to \"{memory.NewKey}\"; nothing else changes.");

    /// <summary>Copies of an Anthropic sign-in in plain words: the popover's title, the tooltip reason and the sentence.</summary>
    public static MemoryWording ForDuplicates(SignInCleanup cleanup, string agentLabel) => new(
        $"{cleanup.Total} Anthropic sign-ins on {agentLabel}", $"{cleanup.Total} Anthropic sign-ins",
        "Each extra sign-in is a copy left by signing in again, and Hermes asks Anthropic about every one of them, which can get it rate limited. Hermes can't tell whether two sign-ins are the same account, so keep them if they are different accounts. These were never used:");

    public static string CommandFor(string profile, string slug, string flags = "") =>
        $"hermes -p {profile} auth add {slug}{flags}";

    public static ProblemWording ForSignIn(SignInProblem signIn, string profile) => signIn.Expired
        ? new(ProblemKind.SignInExpired, $"Sign-in expired for {signIn.Name}", CommandFor(profile, signIn.Slug))
        : new(ProblemKind.NotSignedIn, $"Not signed in to {signIn.Name}", CommandFor(profile, signIn.Slug));

    public static ProblemWording ForError(string? error, string profile)
    {
        var text = error ?? "";
        var command = CommandIn(text);

        if (MissingProvider().Match(text) is { Success: true } provider)
        {
            var slug = provider.Groups[1].Value;
            return new(ProblemKind.NotSignedIn, $"Not signed in to {slug}", FixFor(profile, command, slug));
        }

        if (MissingNamed().Match(text) is { Success: true } named)
        {
            var name = OAuthSuffix().Replace(named.Groups[1].Value.Trim(), "");
            var slug = ProviderNamed(name)?.Slug ?? (name.Contains(' ') ? null : name.ToLowerInvariant());
            return new(ProblemKind.NotSignedIn, $"Not signed in to {name}", FixFor(profile, command, slug));
        }
        var known = ProviderIn(text);
        if (Expired().IsMatch(text))
            return new(ProblemKind.SignInExpired, known is null ? "Sign-in expired" : $"Sign-in expired for {known.Value.Name}", FixFor(profile, command, known?.Slug));
        if (Rejected().IsMatch(text))
            return new(ProblemKind.SignInRejected, $"{known?.Name ?? "The provider"} rejected the sign-in", FixFor(profile, command, known?.Slug));
        if (RateLimited().IsMatch(text))
            return new(ProblemKind.RateLimited, known is null ? "Hit the provider's rate limit" : $"Hit {known.Value.Name}'s rate limit", null);
        return new(ProblemKind.Unknown, UnknownReason, null);
    }

    // The command the error itself names wins (it may carry --type oauth); it is re-aimed at this agent's profile.
    private static string? FixFor(string profile, (string Slug, string Flags)? fromText, string? slug) =>
        fromText is { } t ? CommandFor(profile, t.Slug, t.Flags) : slug is null ? null : CommandFor(profile, slug);

    private static (string Slug, string Flags)? CommandIn(string text) =>
        AuthAdd().Match(text) is { Success: true } m ? (m.Groups[1].Value, m.Groups[2].Success ? " --type oauth" : "") : null;

    private static (string Keyword, string Name, string Slug)? ProviderIn(string text)
    {
        foreach (var p in Providers)
            if (Regex.IsMatch(text, $@"\b{p.Keyword}\b", RegexOptions.IgnoreCase)) return p;
        return null;
    }

    private static (string Keyword, string Name, string Slug)? ProviderNamed(string name)
    {
        foreach (var p in Providers)
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) return p;
        return null;
    }

    [GeneratedRegex(@"\bNo (.+?) credentials (?:found|stored)", RegexOptions.IgnoreCase)]
    private static partial Regex MissingNamed();

    [GeneratedRegex(@"credentials found for provider '([^']+)'", RegexOptions.IgnoreCase)]
    private static partial Regex MissingProvider();

    [GeneratedRegex(@"\s+OAuth$", RegexOptions.IgnoreCase)]
    private static partial Regex OAuthSuffix();

    [GeneratedRegex(@"hermes\s+(?:(?:-p|--profile)\s+\S+\s+)?auth\s+add\s+([\w.:-]+)(\s+--type\s+oauth)?", RegexOptions.IgnoreCase)]
    private static partial Regex AuthAdd();

    [GeneratedRegex(@"refresh token[^.]*\b(?:invalid|expired|revoked|consumed)\b|access token has been revoked|reauth_required|token (?:expired|revoked)|session expired|sign-?in (?:has )?expired|invalid_grant", RegexOptions.IgnoreCase)]
    private static partial Regex Expired();

    [GeneratedRegex(@"authentication_error|invalid[ _]api[ _]key|unauthorized|(?:error code:?\s*|status(?:\s*code)?:?\s*|http\s*)(?:401|403)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Rejected();

    [GeneratedRegex(@"rate.?limit|(?:error code:?\s*|status(?:\s*code)?:?\s*|http\s*)429\b", RegexOptions.IgnoreCase)]
    private static partial Regex RateLimited();
}

/// <summary>One line of an agent's problem popover.</summary>
public sealed record ProblemItem(ProblemKind Kind, string Text, string? Command, string DismissKey);

/// <summary>An agent's problem as the popover shows it; everything here is plain words except <see cref="Raw"/>.</summary>
public sealed record ProblemNotice(string Title, string Tooltip, IReadOnlyList<ProblemItem> Items, IReadOnlyList<string> Commands, string? Raw, string? Hint, IReadOnlyList<string>? Rows = null)
{
    public string CopyText => string.Join("\n", Commands);
    public IReadOnlyList<string> DismissKeys => [.. Items.Select(i => i.DismissKey)];
}
