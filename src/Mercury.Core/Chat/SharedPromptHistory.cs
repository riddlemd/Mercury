using System.Text.Json;
using System.Text.Json.Nodes;
using Mercury.Core.Gateway;

namespace Mercury.Core.Chat;

/// <summary>
/// One machine's shared prompt history: the owner's typed prompts from every surface (the classic CLI, the TUI, Hermes
/// desktop, Mercury), kept by Hermes in <c>&lt;profile home&gt;/.hermes_history</c> and read and appended through
/// <c>prompt.history.list</c> / <c>prompt.history.add</c>. The composer's Up-arrow recall reaches it once a chat's own
/// messages run out, and every prompt sent from Mercury is added, so the CLI and TUI recall it too.
/// <para>
/// Cached per profile, newest first, for the connection it was read on, and re-read at most once a minute (as the
/// reference client does) so prompts typed in a terminal meanwhile show up. Only the machine's owner may read it: an
/// older gateway (-32601) or a refusal (a peer or bot login) turns it off for that connection, quietly.
/// </para>
/// </summary>
public sealed class SharedPromptHistory(Func<DateTimeOffset>? now = null)
{
    public static readonly TimeSpan RefreshAfter = TimeSpan.FromMinutes(1);
    public const int MaxEntries = 1000;

    private readonly Func<DateTimeOffset> _now = now ?? (() => DateTimeOffset.UtcNow);
    private readonly Lock _lock = new();
    private readonly Dictionary<string, (List<string> Entries, DateTimeOffset LoadedAt)> _byProfile = [];
    private IGatewayRpc? _rpc;
    private bool _unsupported;

    /// <summary>The owner's history for <paramref name="profile"/>, newest first; empty when the gateway can't serve it.</summary>
    public async Task<IReadOnlyList<string>> EntriesAsync(IGatewayRpc rpc, string profile, bool isDefaultProfile, CancellationToken ct = default)
    {
        lock (_lock)
        {
            Follow(rpc);
            if (_unsupported) return [];
            if (_byProfile.TryGetValue(profile, out var cached) && _now() - cached.LoadedAt < RefreshAfter) return [.. cached.Entries];
        }
        try
        {
            var answer = await rpc.RequestAsync("prompt.history.list", Scoped(new JsonObject(), profile, isDefaultProfile), TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            var fetched = Parse(answer);
            lock (_lock)
            {
                if (ReferenceEquals(_rpc, rpc)) _byProfile[profile] = (fetched, _now());
                return [.. fetched];
            }
        }
        catch (GatewayRpcException e) when (Unsupported(e))
        {
            lock (_lock) if (ReferenceEquals(_rpc, rpc)) _unsupported = true;
            return [];
        }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException or OperationCanceledException)
        {
            lock (_lock) return _byProfile.TryGetValue(profile, out var held) ? [.. held.Entries] : [];
        }
    }

    /// <summary>Adds a sent prompt to the owner's file. It is cached for recall only once the owner kept it: a prompt with a
    /// credential shape is left out there (<c>remembered: false</c>), and so here.</summary>
    public async Task RememberAsync(IGatewayRpc rpc, string profile, bool isDefaultProfile, string text)
    {
        text = text.Trim();
        if (text.Length == 0) return;
        lock (_lock)
        {
            Follow(rpc);
            if (_unsupported) return;
        }
        try
        {
            var answer = await rpc.RequestAsync("prompt.history.add", Scoped(new JsonObject { ["text"] = text }, profile, isDefaultProfile), TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            var kept = answer?["remembered"] is JsonValue v && v.GetValueKind() == JsonValueKind.True;
            lock (_lock)
            {
                if (!ReferenceEquals(_rpc, rpc) || !_byProfile.TryGetValue(profile, out var held)) return;
                var entries = kept ? Dedupe([text, .. held.Entries]) : held.Entries.Where(e => e != text).ToList();
                _byProfile[profile] = (entries, held.LoadedAt);
            }
        }
        catch (GatewayRpcException e) when (Unsupported(e))
        {
            lock (_lock) if (ReferenceEquals(_rpc, rpc)) _unsupported = true;
        }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException or OperationCanceledException) { }
    }

    /// <summary>The entries to add in front of a chat's own recall: the shared ones it doesn't already hold, oldest first
    /// (the order the composer steps back through).</summary>
    public static IReadOnlyList<string> Older(IReadOnlyList<string> sharedNewestFirst, IReadOnlyList<string> own)
    {
        var mine = own.ToHashSet(StringComparer.Ordinal);
        return [.. sharedNewestFirst.Where(e => !mine.Contains(e)).Reverse()];
    }

    internal static List<string> Parse(JsonNode? answer)
    {
        var entries = new List<string>();
        foreach (var node in answer?["entries"] as JsonArray ?? [])
            if (node is JsonValue v && v.TryGetValue<string>(out var text) && text.Trim() is { Length: > 0 } trimmed) entries.Add(trimmed);
        return Dedupe(entries);
    }

    // A new connection (after a drop or a sleep, or a remote's login changed) may be another principal or another
    // Hermes version: nothing read on the old one carries over.
    private void Follow(IGatewayRpc rpc)
    {
        if (ReferenceEquals(_rpc, rpc)) return;
        _rpc = rpc;
        _unsupported = false;
        _byProfile.Clear();
    }

    // An older gateway doesn't know the method; a login that isn't the machine's owner (or a profile the socket doesn't
    // serve) is refused, and stays refused on this connection.
    private static bool Unsupported(GatewayRpcException e) =>
        e.UnknownMethod || (e.ErrorData?["reason"] as JsonValue)?.ToString() is "permission_denied" or "profile_mismatch"
        || e.Reason is "permission_denied" or "profile_mismatch";

    private static JsonObject Scoped(JsonObject p, string profile, bool isDefaultProfile)
    {
        if (!isDefaultProfile) p["profile"] = profile;
        return p;
    }

    private static List<string> Dedupe(IEnumerable<string> entries) => [.. entries.Distinct(StringComparer.Ordinal).Take(MaxEntries)];
}
