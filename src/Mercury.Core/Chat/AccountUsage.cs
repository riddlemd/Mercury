using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mercury.Core.Chat;

/// <summary>One subscription usage window: how much of it is spent and when it rolls over.</summary>
public sealed record UsageWindow(string Label, double UsedPercent, DateTimeOffset? ResetsAt);

/// <summary>One login of a provider's credential pool and its windows (empty while the gateway doesn't know them).</summary>
public sealed record UsageAccount(string Label, string State, IReadOnlyList<UsageWindow> Windows, string? Id = null, UsageLastKnown? Remembered = null);

/// <summary>The last good reading Hermes sends after a failed or throttled refresh (<c>usage.last_known</c>): dated,
/// never live, shown until <see cref="ExpiresAt"/>. <see cref="Reason"/> is <c>throttled</c> or <c>failed</c>.</summary>
public sealed record UsageLastKnown(IReadOnlyList<UsageWindow> Windows, DateTimeOffset AsOf, DateTimeOffset ExpiresAt, string Reason, DateTimeOffset? RetryAt, bool Remembered = false);

/// <summary>A provider's plan limits as <c>model.options</c> reports them in each row's <c>usage</c>.</summary>
public sealed record ProviderUsage(string Slug, string Name, IReadOnlyList<UsageWindow> Windows, IReadOnlyList<UsageAccount> Accounts,
    UsageLastKnown? LastKnown = null)
{
    /// <summary><see cref="Find(string)"/>, else the last good reading's window while it is current: not expired, not
    /// rolled over, and never for a pool (one login's old numbers say nothing about which serves next).</summary>
    public (UsageAccount? Account, UsageWindow Window, UsageLastKnown? Stale)? Find(string label, DateTimeOffset now)
    {
        if (Find(label) is var (account, window)) return (account, window, null);
        if (Accounts.Count > 0)
        {
            foreach (var login in Accounts)
                if (login.Remembered is { } memory && memory.ExpiresAt > now
                    && memory.Windows.FirstOrDefault(w => w.Label == label && (w.ResetsAt is null || w.ResetsAt > now)) is { } kept)
                    return (login, kept, memory);
            return null;
        }
        if (LastKnown is not { } last || last.ExpiresAt <= now) return null;
        return last.Windows.FirstOrDefault(w => w.Label == label && (w.ResetsAt is null || w.ResetsAt > now)) is { } old
            ? (null, old, last) : null;
    }

    /// <summary>The window named <paramref name="label"/> of the login whose limits apply: the provider's own windows
    /// when it reports them, else the first usable account that has that window.</summary>
    public (UsageAccount? Account, UsageWindow Window)? Find(string label)
    {
        if (Windows.FirstOrDefault(w => w.Label == label) is { } own) return (null, own);
        foreach (var account in Accounts)
            if (account.State is "ready" or "limited" && account.Windows.FirstOrDefault(w => w.Label == label) is { } window)
                return (account, window);
        return null;
    }
}

/// <summary>
/// Plan limits (Anthropic's 5-hour session and weekly caps, Codex's, …) from the model catalog the gateway already
/// serves: each provider row's <c>usage</c> carries its windows, or each pooled login's. Nothing extra is fetched.
/// </summary>
public static class AccountUsage
{
    /// <summary>The window labels Hermes gives Anthropic's limits (<c>agent/account_usage.py</c>).</summary>
    public const string Session = "Current session";
    public const string Week = "Current week";

    public static IReadOnlyList<ProviderUsage> Parse(JsonNode? modelOptions)
    {
        var list = new List<ProviderUsage>();
        foreach (var node in modelOptions?["providers"] as JsonArray ?? [])
        {
            if (node is not JsonObject row || Str(row, "slug") is not { Length: > 0 } slug || row["usage"] is not JsonObject usage) continue;
            var accounts = new List<UsageAccount>();
            foreach (var a in usage["accounts"] as JsonArray ?? [])
                if (a is JsonObject account)
                    accounts.Add(new UsageAccount(Str(account, "label") ?? "", Str(account, "state") ?? "unknown", Windows(account["windows"]), Str(account, "id")));
            list.Add(new ProviderUsage(slug, Str(row, "name") ?? slug, Windows(usage["windows"]), accounts, LastKnown(usage["last_known"])));
        }
        return list;
    }

    /// <summary>Whether the gateway is still reading some provider's usage in the background: a row with
    /// <c>usage_pending</c>, or a pooled login whose state is still <c>unknown</c>.</summary>
    public static bool Pending(JsonNode? modelOptions) =>
        (modelOptions?["providers"] as JsonArray ?? []).OfType<JsonObject>().Any(row =>
            row["usage_pending"] is JsonValue p && p.GetValueKind() == JsonValueKind.True
            || (row["usage"]?["accounts"] as JsonArray ?? []).OfType<JsonObject>().Any(a => Str(a, "state") == "unknown"));

    private static UsageLastKnown? LastKnown(JsonNode? node)
    {
        if (node is not JsonObject o || Time(o, "as_of") is not { } asOf || Time(o, "expires_at") is not { } expires) return null;
        var windows = Windows(o["windows"]);
        return windows.Count == 0 ? null : new UsageLastKnown(windows, asOf, expires, Str(o, "reason") ?? "failed", Time(o, "retry_at"));
    }

    private static DateTimeOffset? Time(JsonObject o, string key) =>
        Str(o, key) is { } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            ? at : null;

    private static List<UsageWindow> Windows(JsonNode? node)
    {
        var windows = new List<UsageWindow>();
        foreach (var w in node as JsonArray ?? [])
        {
            if (w is not JsonObject o || Str(o, "label") is not { Length: > 0 } label) continue;
            if (o["used_percent"] is not JsonValue v || v.GetValueKind() != JsonValueKind.Number) continue;
            var resets = Str(o, "resets_at") is { } text && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
                ? at : (DateTimeOffset?)null;
            windows.Add(new UsageWindow(label, v.GetValue<double>(), resets));
        }
        return windows;
    }

    /// <summary>Why a shown reading is a past one, worded as Hermes desktop's <c>staleAllowanceNote</c>.</summary>
    public static string StaleNote(UsageLastKnown last, DateTimeOffset now)
    {
        var ago = now - last.AsOf < TimeSpan.FromMinutes(1) ? "just now" : Until(now + (now - last.AsOf), now) + " ago";
        if (last.Remembered && last.RetryAt is null) return $"Last read {ago}, not live.";
        var next = last.RetryAt is { } at && at > now ? "in " + Until(at, now) : "now";
        var why = last.Reason == "throttled"
            ? $"Usage reads are rate limited (next try {next})"
            : $"Usage could not be refreshed (next try {next})";
        return $"Last read {ago}, not live. {why}.";
    }

    /// <summary>"2h 10m", "3d 4h", "45m": how long until a window rolls over, for the footer.</summary>
    public static string Until(DateTimeOffset resetsAt, DateTimeOffset now)
    {
        var left = resetsAt - now;
        if (left <= TimeSpan.Zero) return "now";
        if (left.TotalDays >= 1) return $"{(int)left.TotalDays}d {left.Hours}h";
        if (left.TotalHours >= 1) return $"{(int)left.TotalHours}h {left.Minutes}m";
        return $"{Math.Max(1, (int)Math.Ceiling(left.TotalMinutes))}m";
    }

    private static string? Str(JsonObject o, string key) =>
        o[key] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
}
