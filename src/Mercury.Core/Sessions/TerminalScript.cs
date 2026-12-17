using System.Text.RegularExpressions;

namespace Mercury.Core.Sessions;

/// <summary>
/// "Open in terminal": a launcher script that resumes the chat in Hermes's terminal UI, as the reference client
/// writes (<c>hermes [--profile p] --tui --resume id</c>). Ids and profiles are checked before they reach a shell.
/// </summary>
public static partial class TerminalScript
{
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$")]
    private static partial Regex SafeToken();

    /// <summary>The script's text; null when the id or profile would not be a plain token.</summary>
    public static string? Build(string hermes, string profile, string sessionId, string launchProfile = SessionActions.LaunchProfile)
    {
        if (!SafeToken().IsMatch(sessionId) || !SafeToken().IsMatch(profile)) return null;
        var args = profile == launchProfile ? "" : $" --profile {Quote(profile)}";
        return $"#!/bin/sh\ncd \"$HOME\" || exit 1\nexec {Quote(hermes)}{args} --tui --resume {Quote(sessionId)}\n";
    }

    /// <summary>Single-quoted for /bin/sh: a quote inside closes, escapes and reopens.</summary>
    public static string Quote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
}
