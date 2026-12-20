using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Mercury.Core.Gateway;

namespace Mercury.Core.Updates;

/// <summary>One machine's Hermes update routes (<c>docs/gateway-updates-protocol.md</c>). Reads are plain GETs; the three
/// writes (<see cref="StartAsync"/>, <see cref="CancelAsync"/>, <see cref="SetChannelAsync"/>) change the machine and
/// are only ever called from the update flow after the person confirmed.</summary>
public sealed class HermesUpdateClient(IRestClient http)
{
    public const string ActionName = "hermes-update";

    public async Task<UpdateCheck> CheckAsync(bool force = false, CancellationToken ct = default) =>
        UpdateParse.Check((await http.GetAsync(force ? "/api/hermes/update/check?force=true" : "/api/hermes/update/check", null, ct: ct).ConfigureAwait(false)).Body);

    public async Task<ActiveWork> ActiveWorkAsync(CancellationToken ct = default) =>
        UpdateParse.Work((await http.GetAsync("/api/hermes/update/active-work", null, ct: ct).ConfigureAwait(false)).Body);

    /// <summary>The last update's receipt; null when no update has run since receipts exist (the route answers 404).</summary>
    public async Task<UpdateReceipt?> ReceiptAsync(CancellationToken ct = default)
    {
        try { return UpdateParse.ReceiptRoute((await http.GetAsync("/api/hermes/update/receipt", null, ct: ct).ConfigureAwait(false)).Body); }
        catch (GatewayRpcException e) when (e.Code == 404) { return null; }
    }

    /// <summary>The update action's log tail and wait state (the progress the person sees).</summary>
    public async Task<UpdateStatus> StatusAsync(string? actionId, CancellationToken ct = default) =>
        UpdateParse.Status((await http.GetAsync(
            $"/api/actions/{ActionName}/status?lines=200" + (actionId is null ? "" : $"&action_id={Uri.EscapeDataString(actionId)}"), null, ct: ct).ConfigureAwait(false)).Body);

    /// <summary>The Hermes version from the public status route; for a gateway too old to have the update routes.</summary>
    public async Task<string?> StatusVersionAsync(CancellationToken ct = default) =>
        UpdateParse.Str((await http.GetAsync("/api/status", null, ct: ct).ConfigureAwait(false)).Body as JsonObject ?? [], "version");

    /// <summary>Starts <c>hermes update</c> on the machine (it checks, finalizes, then spawns; one at a time).</summary>
    public async Task<UpdateStart> StartAsync(CancellationToken ct = default) =>
        UpdateParse.Start(await http.SendAsync(HttpMethod.Post, "/api/hermes/update", new JsonObject(), null, ct).ConfigureAwait(false));

    /// <summary>Stops an update's wait for idle and applies it now (<c>escalate</c>: Hermes desktop's "Stop active work &amp; update now");
    /// the gateway answers 409 when nothing is waiting any more.</summary>
    public async Task<UpdateStart> EscalateAsync(string? actionId, CancellationToken ct = default)
    {
        var body = new JsonObject { ["force"] = true, ["escalate"] = true };
        if (actionId is not null) body["action_id"] = actionId;
        return UpdateParse.Start(await http.SendAsync(HttpMethod.Post, "/api/hermes/update", body, null, ct).ConfigureAwait(false));
    }

    /// <summary>Cancels the update before it has begun changing files; the gateway answers 409 after that.</summary>
    public async Task<UpdateCancel> CancelAsync(string? actionId, CancellationToken ct = default)
    {
        var body = new JsonObject();
        if (actionId is not null) body["action_id"] = actionId;
        return UpdateParse.Cancel(await http.SendAsync(HttpMethod.Post, "/api/hermes/update/cancel", body, null, ct).ConfigureAwait(false));
    }

    /// <summary>Saves the source install's update channel (<c>stable</c>, <c>canary</c>, <c>main</c>); the answer is a fresh check.</summary>
    public async Task<UpdateCheck> SetChannelAsync(string channel, CancellationToken ct = default) =>
        UpdateParse.Check(await http.SendAsync(HttpMethod.Post, "/api/hermes/update/channel", new JsonObject { ["channel"] = channel }, null, ct).ConfigureAwait(false));
}

/// <summary>A Hermes release version, as the gateway reports it (<c>1.0.4</c>, <c>1.0.4+12.gabc123</c>, <c>v1.0.4</c>).</summary>
public static partial class HermesVersion
{
    [GeneratedRegex(@"^v?(\d+)\.(\d+)\.(\d+)")]
    private static partial Regex Core();

    [GeneratedRegex(@"(\+\d+)\.g[0-9a-f]+(?:\.dirty)?$", RegexOptions.IgnoreCase)]
    private static partial Regex Commit();

    /// <summary>The short form every label uses (Hermes desktop's <c>shortVersion</c>): no leading <c>v</c>, no commit
    /// (<c>1.0.4+12.gabc</c> reads <c>1.0.4+12</c>). Null for nothing or "unknown".</summary>
    public static string? Short(string? version)
    {
        if (string.IsNullOrWhiteSpace(version) || version.Trim() == "unknown") return null;
        var v = version.Trim();
        if (v.StartsWith('v')) v = v[1..];
        return Commit().Replace(v, "$1");
    }

    /// <summary>The release triple, or null for a version that names none (a tagless checkout).</summary>
    public static (int Major, int Minor, int Patch)? Parse(string? version)
    {
        var m = Core().Match(version?.Trim() ?? "");
        return m.Success ? (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value)) : null;
    }

    /// <summary>True when <paramref name="version"/> names a release older than <paramref name="minimum"/>. The date-numbered
    /// releases (<c>2026.8.27</c>) that came before 1.0.0 count as older than every 1.x. A version that names no release is
    /// not judged.</summary>
    public static bool IsBelow(string? version, string minimum)
    {
        if (Parse(version) is not { } v || Parse(minimum) is not { } min) return false;
        var legacy = v.Major >= 2000;
        var minLegacy = min.Major >= 2000;
        if (legacy != minLegacy) return legacy;
        return (v.Major, v.Minor, v.Patch).CompareTo((min.Major, min.Minor, min.Patch)) < 0;
    }
}

/// <summary>What Mercury relies on that an old Hermes lacks, with the first release that has it. Releases are read from
/// Hermes's own history: the update wait and cancel routes (<c>active-work</c>, <c>cancel</c>, the status wait fields) landed in v1.0.0.</summary>
public sealed record HermesRequirement(string Feature, string MinVersion)
{
    public static readonly HermesRequirement Updating = new("updating from Mercury", "1.0.0");

    public static IReadOnlyList<HermesRequirement> All { get; } = [Updating];
}
