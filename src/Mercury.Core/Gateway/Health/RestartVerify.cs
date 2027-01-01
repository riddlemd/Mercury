namespace Mercury.Core.Gateway.Health;

/// <summary>A platform that was serving before a restart and isn't after it, with Hermes's error for it.</summary>
public sealed record PlatformBreak(string Name, string? Error);

/// <summary>
/// Did the gateway come back whole? A restart can leave a platform parked (the old process still held its port when the new gateway
/// bound it, so Hermes logs "address already in use" and parks the platform until the next restart) while the gateway itself answers.
/// The answer compares the platforms that were up just before the restart with the ones after it, so a platform that was already
/// down beforehand is never blamed on the restart.
/// </summary>
public static class RestartVerify
{
    private const int ErrorChars = 80;

    /// <summary>The names of the platforms serving in <paramref name="facts"/>: the snapshot taken right before a restart.</summary>
    public static IReadOnlySet<string> UpBefore(GatewayFacts facts) =>
        facts.Platforms.Where(GatewayHealthRules.IsUp).Select(p => p.Name).ToHashSet(StringComparer.Ordinal);

    /// <summary>Platforms expected up that Hermes now reports parked or failed.</summary>
    public static IReadOnlyList<PlatformBreak> Broken(IReadOnlySet<string> expectedUp, GatewayFacts after) =>
    [
        .. after.Platforms.Where(p => expectedUp.Contains(p.Name) && GatewayHealthRules.IsFailed(p))
            .OrderBy(p => p.Name, StringComparer.Ordinal).Select(p => new PlatformBreak(p.Name, p.ErrorMessage ?? p.ErrorCode)),
    ];

    /// <summary>A platform expected up hasn't settled yet (still connecting, or not listed yet), so the look proves nothing.</summary>
    public static bool Pending(IReadOnlySet<string> expectedUp, GatewayFacts after) =>
        expectedUp.Any(name => !after.Platforms.Any(p => p.Name == name && (GatewayHealthRules.IsUp(p) || GatewayHealthRules.IsFailed(p))));

    /// <summary>\"api_server didn't start after the restart (address already in use)\"; the first error stands for all.</summary>
    public static string Summary(IReadOnlyList<PlatformBreak> broken)
    {
        var names = broken.Count == 1 ? broken[0].Name : string.Join(", ", broken.Take(broken.Count - 1).Select(b => b.Name)) + " and " + broken[^1].Name;
        var why = broken.Select(b => b.Error).FirstOrDefault(e => !string.IsNullOrWhiteSpace(e));
        return $"{names} didn't start after the restart" + (why is null ? "" : $" ({Short(why)})");
    }

    // Hermes words a taken port as "Could not bind <ip>:<port>: address already in use": the address is noise in a narrow line.
    private static string Short(string error) =>
        error.Contains("already in use", StringComparison.OrdinalIgnoreCase) ? "address already in use"
        : error.Length <= ErrorChars ? error : error[..ErrorChars].TrimEnd() + "…";
}
