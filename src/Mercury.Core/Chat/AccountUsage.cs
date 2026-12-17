using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mercury.Core.Chat;

/// <summary>One subscription usage window: how much of it is spent and when it rolls over.</summary>
public sealed record UsageWindow(string Label, double UsedPercent, DateTimeOffset? ResetsAt);

/// <summary>One login of a provider's credential pool and its windows (empty while the gateway doesn't know them).</summary>
public sealed record UsageAccount(string Label, string State, IReadOnlyList<UsageWindow> Windows);

/// <summary>A provider's plan limits as <c>model.options</c> reports them in each row's <c>usage</c>.</summary>
public sealed record ProviderUsage(string Slug, string Name, IReadOnlyList<UsageWindow> Windows, IReadOnlyList<UsageAccount> Accounts)
{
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
                    accounts.Add(new UsageAccount(Str(account, "label") ?? "", Str(account, "state") ?? "unknown", Windows(account["windows"])));
            list.Add(new ProviderUsage(slug, Str(row, "name") ?? slug, Windows(usage["windows"]), accounts));
        }
        return list;
    }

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
