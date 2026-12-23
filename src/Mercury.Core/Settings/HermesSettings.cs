using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mercury.Core.Settings;

/// <summary>
/// The Hermes-owned fields the Settings page edits, read from one agent's config record (<c>GET /api/config</c>).
/// The record holds secrets: only these named fields are read, and it is never kept, logged or shown. Missing keys take
/// Hermes's defaults (<c>hermes_cli/config_defaults.py</c>).
/// </summary>
public sealed record HermesSettings(
    bool AutoArchive, int AutoArchiveDays,
    string? Model,
    bool CompressionEnabled, double CompressionThreshold, int ProtectLastN,
    string? DelegationModel, string? DelegationProvider, int MaxConcurrentChildren, int ChildTimeoutSeconds, string DelegationEffort,
    string? DelegationBaseUrl = null)
{
    public const int DefaultArchiveDays = 3;
    public const double DefaultThreshold = 0.50;
    public const int DefaultProtectLastN = 20;
    public const int DefaultConcurrentChildren = 10;

    public static HermesSettings Parse(JsonNode? config)
    {
        var sessions = config?["sessions"] as JsonObject;
        var compression = config?["compression"] as JsonObject;
        var delegation = config?["delegation"] as JsonObject;
        // The reference client's auto-archive reader: a positive number rounds, anything else is the default.
        var days = JsonNumber.Read(sessions?["auto_archive_days"]) is { } d && d > 0 ? (int)Math.Round(d, MidpointRounding.AwayFromZero) : DefaultArchiveDays;
        return new HermesSettings(
            Bool(sessions, "auto_archive", false), days,
            ConfiguredModel(config),
            Bool(compression, "enabled", true),
            JsonNumber.Read(compression?["threshold"]) is { } t && t > 0 ? t : DefaultThreshold,
            Whole(compression?["protect_last_n"]) ?? DefaultProtectLastN,
            Blank(Str(delegation, "model")), Blank(Str(delegation, "provider")),
            Whole(delegation?["max_concurrent_children"]) ?? DefaultConcurrentChildren,
            Whole(delegation?["child_timeout_seconds"]) ?? 0,
            Str(delegation, "reasoning_effort")?.Trim() ?? "",
            Blank(Str(delegation, "base_url")));
    }

    /// <summary>The configured model: a bare string, or the first non-blank of the block's <c>default</c>, <c>model</c>, <c>name</c>
    /// (Hermes's own read order, so both settings parsers agree).</summary>
    internal static string? ConfiguredModel(JsonNode? config) => config?["model"] switch
    {
        JsonValue v when v.GetValueKind() == JsonValueKind.String => Blank(v.GetValue<string>()),
        JsonObject o => new[] { "default", "model", "name" }.Select(k => Blank(Str(o, k))).FirstOrDefault(m => m is not null),
        _ => null,
    };

    private static string? Str(JsonObject? o, string key) =>
        o?[key] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static bool Bool(JsonObject? o, string key, bool fallback) => o?[key] is JsonValue v
        ? v.GetValueKind() switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => fallback }
        : fallback;

    private static int? Whole(JsonNode? n) => JsonNumber.Int(n);
}

/// <summary>The rows' choices and the text a field accepts, in the reference client's words.</summary>
public static class SettingValues
{
    /// <summary>The periods the reference client's archive select offers (<c>AUTO_ARCHIVE_PERIODS</c>).</summary>
    public static readonly IReadOnlyList<int> ArchivePeriods = [1, 3, 7, 14, 30, 90];

    public const string Never = "off";

    /// <summary>The archive select's periods: the standard ones plus a configured value outside them, in order.</summary>
    public static IReadOnlyList<int> ArchiveChoices(int days) => [.. ArchivePeriods.Append(days).Distinct().Order()];

    public static string ArchiveLabel(int days) => days == 1 ? "After 1 day" : $"After {days} days";

    /// <summary>The select's value: <see cref="Never"/> while off, else the days.</summary>
    public static string ArchiveValue(HermesSettings s) => s.AutoArchive ? s.AutoArchiveDays.ToString(CultureInfo.InvariantCulture) : Never;

    /// <summary>The config patch a pick writes. Both keys go together, as the reference client sends them; Never keeps
    /// the days. Null for a value the select doesn't offer.</summary>
    public static JsonObject? ArchivePatch(string choice, int currentDays)
    {
        if (choice == Never) return ConfigPatch.Of(("sessions.auto_archive", false), ("sessions.auto_archive_days", currentDays));
        return int.TryParse(choice, NumberStyles.None, CultureInfo.InvariantCulture, out var days) && days > 0
            ? ConfigPatch.Of(("sessions.auto_archive", true), ("sessions.auto_archive_days", days))
            : null;
    }

    /// <summary>The subagent effort choices (<c>ENUM_OPTIONS['delegation.reasoning_effort']</c>): empty inherits.</summary>
    public static readonly IReadOnlyList<string> Efforts = ["", "minimal", "low", "medium", "high", "xhigh", "max", "ultra"];

    public static string EffortLabel(string effort) => effort.Length == 0 ? "Inherit" : Chat.ModelCatalog.EffortLabel(effort);

    /// <summary>The threshold ratio as the whole percent the field shows.</summary>
    public static int Percent(double ratio) => (int)Math.Round(ratio * 100, MidpointRounding.AwayFromZero);

    /// <summary>A typed percent as the ratio Hermes stores: 1–100.</summary>
    public static double Threshold(string text) =>
        double.TryParse(text.Trim().TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out var p) && p >= 1 && p <= 100
            ? p / 100
            : throw new SettingInputException("Enter a percent from 1 to 100.");

    /// <summary>A whole number from <paramref name="min"/> to <paramref name="max"/>.</summary>
    public static int Whole(string text, int min, int max) =>
        int.TryParse(text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) && n >= min && n <= max
            ? n
            : throw new SettingInputException($"Enter a whole number from {min} to {max}.");

    /// <summary>The subagent timeout: 0 (no limit) or 30 seconds and up, as Hermes floors it.</summary>
    public static int ChildTimeout(string text)
    {
        var n = Whole(text, 0, 86_400);
        return n == 0 || n >= 30 ? n : throw new SettingInputException("Enter 0 for no limit, or at least 30 seconds.");
    }

    /// <summary>The value of a model select's option: <c>provider|model</c>; <see cref="Inherit"/> for none.</summary>
    public static string RouteValue(string? provider, string? model) =>
        string.IsNullOrWhiteSpace(model) ? Inherit : $"{provider?.Trim()}|{model.Trim()}";

    public const string Inherit = "";

    /// <summary>A picked option back as its provider and model; null for an option the select can't have sent.</summary>
    public static (string Provider, string Model)? ParseRoute(string? value) =>
        value == Inherit ? ("", "")
        : value?.Split('|', 2) is [var provider, var model] && model.Trim().Length > 0 ? (provider.Trim(), model.Trim())
        : null;

    /// <summary>The subagent route a pick writes, as the reference client's <c>applyDelegationRoute</c>: model and
    /// provider together (Inherit clears both), and leaving a direct endpoint clears its address, key and protocol so
    /// the next route never inherits them.</summary>
    public static JsonObject DelegationPatch(string provider, string model, bool hadEndpoint)
    {
        var fields = new List<(string, JsonNode?)> { ("delegation.model", model), ("delegation.provider", provider) };
        if (hadEndpoint) fields.AddRange([("delegation.base_url", ""), ("delegation.api_key", ""), ("delegation.api_mode", "")]);
        return ConfigPatch.Of([.. fields]);
    }
}

/// <summary>A sparse config write: <c>PUT /api/config</c> deep-merges the body over the file, so only the changed keys go
/// (the reference client's sparse patch; echoing a whole record would overwrite keys another surface changed).</summary>
public static class ConfigPatch
{
    public static JsonObject Of(params (string Path, JsonNode? Value)[] fields)
    {
        var root = new JsonObject();
        foreach (var (path, value) in fields)
        {
            var keys = path.Split('.');
            var node = root;
            foreach (var key in keys[..^1])
            {
                if (node[key] is not JsonObject child) node[key] = child = new JsonObject();
                node = child;
            }
            node[keys[^1]] = value;
        }
        return root;
    }
}

/// <summary>A machine's line on the Machines area: what state it is in, in a few words.</summary>
public static class MachineStatus
{
    public static (string Text, bool Online) Of(string? problem, Gateway.GatewayState? state, bool authRejected = false) => (problem, state) switch
    {
        ({ } p, _) => (p, false),
        (_, null) => ("Not connected", false),
        (_, Gateway.GatewayState.Connected) => ("Connected", true),
        (_, Gateway.GatewayState.Failed) => (authRejected ? "Sign-in refused" : "Offline", false),
        _ => ("Connecting…", false),
    };

    /// <summary>An assembly's informational version without its build metadata ("1.2.0-preview.3+abc" → "1.2.0-preview.3").</summary>
    public static string CleanVersion(string? version) =>
        string.IsNullOrWhiteSpace(version) ? "unknown" : version.Split('+')[0].Trim();
}
