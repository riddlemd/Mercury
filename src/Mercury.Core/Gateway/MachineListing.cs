namespace Mercury.Core.Gateway;

/// <summary>
/// When the chats panel lists a machine's agents and chats. A machine that is offline lists nothing (its last catalog is
/// stale and its chats can't be opened), shown as one "Offline · last connected …" line; one that just dropped keeps its
/// list through a short grace so a blip doesn't make the panel flicker.
/// </summary>
public static class MachineListing
{
    /// <summary>
    /// How long a dropped connection keeps its list while "Reconnecting…". It equals the longest pause between retries
    /// (<see cref="GatewayService.MaxRetry"/>), so a machine that doesn't answer a retry cycle is offline, while a sleep/wake or
    /// network change (which retries at once) comes back well inside it.
    /// </summary>
    public static readonly TimeSpan Grace = GatewayService.MaxRetry;

    /// <summary>The panel's status once the grace is applied: a reconnecting machine whose list is in becomes offline after <see cref="Grace"/>.</summary>
    /// <param name="status">The panel's status (<c>offline</c>, <c>connecting</c>, or null for online).</param>
    /// <param name="hadList">Its catalog was loaded (so "connecting" means reconnecting, not a first connect).</param>
    /// <param name="lostFor">How long it has been down; null when unknown.</param>
    public static string? Settle(string? status, bool hadList, TimeSpan? lostFor) =>
        status == "connecting" && hadList && lostFor >= Grace ? "offline" : status;

    /// <summary>Whether the group body lists agents and chats.</summary>
    public static bool ShowList(string? status) => status != "offline";

    /// <summary>The line shown instead of the list.</summary>
    /// <param name="fixedReason">Why, when retrying can't help (unusable registry entry, refused token); shown as is.</param>
    public static string OfflineLine(string? fixedReason, DateTimeOffset? lastConnected, DateTimeOffset now)
    {
        if (!string.IsNullOrWhiteSpace(fixedReason)) return fixedReason;
        if (lastConnected is not { } at) return "Never connected";
        return $"Offline · last connected {Ago(now - at)}";
    }

    private static string Ago(TimeSpan age) =>
        age.TotalSeconds < 60 ? "just now"
        : age.TotalMinutes < 60 ? $"{(int)age.TotalMinutes} min ago"
        : age.TotalHours < 24 ? $"{(int)age.TotalHours} h ago"
        : $"{(int)age.TotalDays} day{((int)age.TotalDays == 1 ? "" : "s")} ago";
}
