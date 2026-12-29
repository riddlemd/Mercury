using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mercury.Core.Sessions;

/// <summary>One row of an agent's credential pool as Hermes lists it (<c>GET /api/credentials/pool</c>); <see cref="Index"/> is 1-based and shifts when a row is removed.</summary>
public sealed record PoolRow(int Index, string Id, string Label, string AuthType, string Source, int Priority, string? Status, int Requests);

/// <summary>Which of the two cleanups a removal run performs.</summary>
public enum CleanupKind { Stale, Unused }

/// <summary>
/// What can be cleaned from an agent's Anthropic sign-ins: dead Hermes logins (<see cref="Stale"/>), and copies of a login that
/// were never used (<see cref="Unused"/>), out of <see cref="Total"/> live Hermes logins. Compared by the rows it lists.
/// </summary>
public sealed record SignInCleanup(IReadOnlyList<PoolRow> Stale, IReadOnlyList<PoolRow> Unused, int Total)
{
    /// <summary>What the person's dismissal is kept under: machine, agent and the exact copies, so a new copy brings the card back.</summary>
    public string DismissKey(string hostId, string profile) => $"sign-in-copies:{hostId}:{profile}:{string.Join(",", Unused.Select(r => r.Id))}";

    public bool Equals(SignInCleanup? other) =>
        other is not null && Total == other.Total && Stale.SequenceEqual(other.Stale) && Unused.SequenceEqual(other.Unused);

    public override int GetHashCode() => HashCode.Combine(Total, Stale.Count, Unused.Count, string.Join(",", Stale.Concat(Unused).Select(r => r.Id)));
}

/// <summary>
/// The rules for an agent's Anthropic sign-ins in Hermes's credential pool. Hermes's <c>auth add anthropic</c> always appends a
/// row, so signing in again stacks copies, and Hermes then asks Anthropic for usage once per row. Only logins Hermes made itself
/// (OAuth, source <c>manual:hermes_pkce</c> or <c>hermes_pkce</c>) are ever touched: a <c>claude_code</c> row is read from Claude
/// Code's own keychain and comes back by itself, and API keys are somebody's choice. A rate-limited (<c>exhausted</c>) row recovers
/// by itself; only <c>dead</c> (Hermes's terminal failure) is stale.
/// </summary>
public static class SignInPool
{
    public const string Anthropic = "anthropic";
    private const string Dead = "dead";

    /// <summary>The rows of <paramref name="slug"/> in a pool listing; empty when the listing isn't one.</summary>
    public static IReadOnlyList<PoolRow> Parse(JsonNode? body, string slug = Anthropic)
    {
        if (body is not JsonObject root || root["providers"] is not JsonArray providers) return [];
        var rows = new List<PoolRow>();
        foreach (var provider in providers.OfType<JsonObject>().Where(p => Str(p["provider"]) == slug))
            foreach (var entry in (provider["entries"] as JsonArray ?? []).OfType<JsonObject>())
                if (Str(entry["id"]) is { } id)
                    rows.Add(new PoolRow(Int(entry["index"]), id, Str(entry["label"]) ?? id, Str(entry["auth_type"]) ?? "", Str(entry["source"]) ?? "", Int(entry["priority"]), Str(entry["last_status"]), Int(entry["request_count"])));
        return rows;
    }

    /// <summary>A sign-in Hermes made itself (OAuth through <c>auth add</c> or the dashboard): the only kind this ever removes.</summary>
    public static bool IsHermesLogin(PoolRow row) => row.AuthType == "oauth" && row.Source is "manual:hermes_pkce" or "hermes_pkce";

    /// <summary>Hermes logins that failed for good (<c>dead</c>): what signing in again leaves behind.</summary>
    public static IReadOnlyList<PoolRow> Stale(IReadOnlyList<PoolRow> rows) => [.. rows.Where(r => IsHermesLogin(r) && r.Status == Dead)];

    /// <summary>
    /// With two or more live Hermes logins, the one with the most requests is kept (tie: the lower priority number, then the one
    /// listed first); the others that were never used are the copies. A copy that has served requests stays: it may be another account.
    /// </summary>
    public static IReadOnlyList<PoolRow> Unused(IReadOnlyList<PoolRow> rows)
    {
        var live = Live(rows);
        if (live.Count < 2) return [];
        var keep = live.OrderByDescending(r => r.Requests).ThenBy(r => r.Priority).ThenBy(r => r.Index).First();
        return [.. live.Where(r => r != keep && r.Requests == 0)];
    }

    private static List<PoolRow> Live(IReadOnlyList<PoolRow> rows) => [.. rows.Where(r => IsHermesLogin(r) && r.Status != Dead)];

    /// <summary>
    /// What to offer for an agent, or null for nothing. Dead rows are offered only while the agent's own sign-in problem is about
    /// Anthropic (that is when the person is signing in again); unused copies are offered whatever the current provider is.
    /// </summary>
    public static SignInCleanup? Cleanup(JsonNode? body, SignInProblem? signIn)
    {
        var rows = Parse(body);
        IReadOnlyList<PoolRow> stale = signIn?.Slug == Anthropic ? Stale(rows) : [];
        var unused = Unused(rows);
        return stale.Count == 0 && unused.Count == 0 ? null : new SignInCleanup(stale, unused, Live(rows).Count);
    }

    /// <summary>
    /// Removes the rows named by <paramref name="ids"/> that still qualify for <paramref name="kind"/>, one at a time: the pool is
    /// listed again before each removal and the row is found by its id (an index shifts after a removal), and the rules are applied
    /// to the fresh listing, so a copy used since the card was drawn stays. Returns how many were removed; an error from the
    /// listing or a removal stops the run and propagates.
    /// </summary>
    public static async Task<int> RemoveAsync(CleanupKind kind, IReadOnlyCollection<string> ids, Func<CancellationToken, Task<JsonNode?>> list, Func<int, CancellationToken, Task> delete, CancellationToken ct = default)
    {
        var tried = new HashSet<string>(StringComparer.Ordinal);
        var removed = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var rows = Parse(await list(ct).ConfigureAwait(false));
            var next = (kind == CleanupKind.Stale ? Stale(rows) : Unused(rows)).FirstOrDefault(r => ids.Contains(r.Id) && !tried.Contains(r.Id));
            if (next is null) return removed;
            tried.Add(next.Id);
            await delete(next.Index, ct).ConfigureAwait(false);
            removed++;
        }
    }

    private static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) && s.Trim() is { Length: > 0 } t ? t : null;

    private static int Int(JsonNode? node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.Number && v.TryGetValue<int>(out var n) ? n : 0;
}
