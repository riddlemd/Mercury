using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Mercury.Core.Groups.Store;

namespace Mercury.Core.Sessions;

/// <summary>A delivered message an agent could not run: the receipt's id, the error it recorded and when it was written.</summary>
public sealed record DeliveryFailure(string DeliveryId, string Error, DateTimeOffset At);

/// <summary>
/// Reads one machine's Bot Chat delivery receipts (<c>&lt;profile home&gt;/runtime/bot_live_delivery/&lt;id&gt;.json</c>, written
/// by Hermes's session authority; <c>docs/bot-chat-protocol.md</c> § Failed deliveries) through its files API. A receipt's
/// <c>status</c> is <c>settled</c> when the turn ran and <c>failed</c> (with <c>error</c>) when it did not; it carries no time, so
/// the file's change time is its time. A finished receipt never changes, so it is read once; one still waiting is looked at by
/// its change stamp until it finishes.
/// </summary>
public sealed class DeliveryReceipts(IMachineFiles files)
{
    /// <summary>New receipts fetched per profile per pass: a folder with hundreds is read over a few passes, not one long burst.</summary>
    public const int MaxReadsPerPass = 100;

    private enum Kind { Success, Failure, Other, Pending }

    private sealed record Seen(Kind Kind, DateTimeOffset At, string Error, string Stamp);

    private readonly Dictionary<string, Seen> _seen = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();

    public static string FolderOf(string profileHome) => StorePaths.Join(profileHome, "runtime", "bot_live_delivery");

    /// <summary>
    /// The agent's newest failed delivery that no later success followed, or null. Only the newest is reported: dismissing it
    /// clears the notice, and older failures behind it never come back. A failure written in the same instant as a success
    /// stays shown (a missed problem costs more than a stale one). A refused listing throws <see cref="MachineFilesException"/>.
    /// </summary>
    public async Task<DeliveryFailure?> LatestFailureAsync(string profileHome, CancellationToken ct = default)
    {
        var folder = FolderOf(profileHome);
        var entries = await files.ListAsync(folder, ct).ConfigureAwait(false) ?? [];
        var receipts = entries.Where(e => e.Name.EndsWith(".json", StringComparison.Ordinal)).ToList();
        var prefix = folder + StorePaths.Separator(profileHome);
        var present = receipts.Select(e => e.Path).ToHashSet(StringComparer.Ordinal);
        lock (_lock)
            foreach (var gone in _seen.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal) && !present.Contains(k)).ToList())
                _seen.Remove(gone);

        var reads = 0;
        foreach (var receipt in receipts)
        {
            Seen? known;
            lock (_lock) _seen.TryGetValue(receipt.Path, out known);
            if (known is { Kind: Kind.Success or Kind.Failure or Kind.Other }) continue;
            if (reads >= MaxReadsPerPass) break;
            var stat = await files.StatAsync(receipt.Path, ct).ConfigureAwait(false);
            if (stat is null || known?.Stamp == stat.Stamp) continue;
            reads++;
            if (await ReadAsync(receipt.Path, stat, ct).ConfigureAwait(false) is { } read) lock (_lock) _seen[receipt.Path] = read;
        }

        List<(string Id, Seen Seen)> done;
        lock (_lock) done = [.. receipts.Where(r => _seen.ContainsKey(r.Path)).Select(r => (Id: r.Name[..^".json".Length], Seen: _seen[r.Path]))];
        DateTimeOffset? lastSuccess = done.Where(d => d.Seen.Kind == Kind.Success).Select(d => (DateTimeOffset?)d.Seen.At).Max();
        var newest = done.Where(d => d.Seen.Kind == Kind.Failure && (lastSuccess is null || d.Seen.At >= lastSuccess))
            .OrderByDescending(d => d.Seen.At).ThenByDescending(d => d.Id, StringComparer.Ordinal).FirstOrDefault();
        return newest.Seen is null ? null : new DeliveryFailure(newest.Id, newest.Seen.Error, newest.Seen.At);
    }

    // A file that can't be fetched or read as a receipt is left for the next pass or ignored; it never hides the other receipts.
    private async Task<Seen?> ReadAsync(string path, FileStat stat, CancellationToken ct)
    {
        string? text;
        try { text = await files.ReadTextAsync(path, ct).ConfigureAwait(false); }
        catch (MachineFilesException) { return null; }
        if (text is null) return null;
        var at = DateTimeOffset.FromUnixTimeMilliseconds((long)stat.MtimeMs);
        JsonNode? node;
        try { node = JsonNode.Parse(text); }
        catch (JsonException) { return new Seen(Kind.Other, at, "", stat.Stamp); }
        if (node is not JsonObject receipt) return new Seen(Kind.Other, at, "", stat.Stamp);
        var status = receipt["status"] is JsonValue s && s.TryGetValue<string>(out var text2) ? text2 : "";
        return status switch
        {
            "settled" => new Seen(Kind.Success, at, "", stat.Stamp),
            "failed" => new Seen(Kind.Failure, at, receipt["error"] is JsonValue e && e.TryGetValue<string>(out var error) ? error : "", stat.Stamp),
            "queued" or "claimed" or "ambiguous" => new Seen(Kind.Pending, at, "", stat.Stamp),
            _ => new Seen(Kind.Other, at, "", stat.Stamp),
        };
    }
}

/// <summary>Whether an agent's current provider has a sign-in, read from <c>GET /api/model/options</c> (Hermes's own picker payload).</summary>
public static class ProviderSignIn
{
    /// <summary>
    /// The plain line for an agent whose current provider can't run turns, or null. A current provider row that says
    /// <c>authenticated: false</c> is the problem (<c>reauth_required</c> reads as expired); a current provider the list omits entirely
    /// is one too (Hermes drops a provider that lost its credentials). A row that doesn't say is taken as fine.
    /// </summary>
    public static string? Problem(JsonNode? modelOptions)
    {
        if (modelOptions is not JsonObject options) return null;
        var providers = (options["providers"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var current = providers.FirstOrDefault(p => Flag(p["is_current"]) == true);
        if (current is not null)
        {
            if (Flag(current["authenticated"]) != false) return null;
            var name = Str(current["name"]) ?? Str(current["slug"]) ?? "provider";
            return Flag(current["reauth_required"]) == true ? $"Can't run turns: {name} sign-in expired" : $"Can't run turns: no {name} sign-in";
        }
        var slug = Str(options["provider"]);
        if (slug is null) return null;
        return providers.Any(p => Str(p["slug"]) == slug) ? null : $"Can't run turns: no {slug} sign-in";
    }

    private static bool? Flag(JsonNode? node) => node is JsonValue v && v.GetValueKind() is JsonValueKind.True or JsonValueKind.False ? v.GetValueKind() == JsonValueKind.True : null;

    private static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) && s.Trim() is { Length: > 0 } t ? t : null;
}

/// <summary>What is wrong with one agent: a delivered message it couldn't run, and/or its provider having no sign-in.</summary>
public sealed partial record AgentProblem(string Profile, DeliveryFailure? Delivery, string? SignIn)
{
    /// <summary>The error text kept on the line; a provider's own message can run to a page.</summary>
    public const int MaxErrorLength = 160;

    /// <summary>The problem without a delivery the person dismissed; null when nothing is left, the same instance when nothing changed.</summary>
    public AgentProblem? Without(IReadOnlySet<string> dismissed)
    {
        if (Delivery is not { } delivery || !dismissed.Contains(delivery.DeliveryId)) return this;
        return SignIn is null ? null : this with { Delivery = null };
    }

    /// <summary>The failed delivery as one short line.</summary>
    public static string DeliveryText(DeliveryFailure failure)
    {
        var error = Whitespace().Replace(failure.Error, " ").Trim();
        if (error.Length == 0) return "Couldn't run a delivered message";
        if (error.Length > MaxErrorLength) error = error[..MaxErrorLength].TrimEnd() + "…";
        return $"Couldn't run a delivered message: {error}";
    }

    /// <summary>How long ago: the panel's short form with "ago" (<c>5m ago</c>), <c>just now</c>, or a date once it is a week old.</summary>
    public static string When(DateTimeOffset at, DateTimeOffset now)
    {
        var age = now - at;
        if (age < TimeSpan.FromMinutes(1)) return "just now";
        var short1 = RelativeTime.Format(at, now);
        return age < TimeSpan.FromDays(7) ? $"{short1} ago" : short1;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}

/// <summary>An agent and its profile home on a machine.</summary>
public sealed record AgentHome(string Profile, string Home);

/// <summary>
/// One machine's problem scan over its agents (<see cref="DeliveryReceipts"/> and <see cref="ProviderSignIn"/>): read-only, a few
/// agents at a time. Each part of each agent fails on its own and quietly (an older Hermes without the files API, one slow
/// agent), so what can be read still shows; only Mercury's own stop propagates.
/// </summary>
public sealed class MachineProblemScan(IMachineFiles files, Func<string, CancellationToken, Task<JsonNode?>> modelOptions)
{
    private const int AtOnce = 4;
    private readonly DeliveryReceipts _receipts = new(files);

    /// <summary>The agents that have a problem, in the order given.</summary>
    public async Task<IReadOnlyList<AgentProblem>> ScanAsync(IReadOnlyList<AgentHome> agents, CancellationToken ct = default)
    {
        using var gate = new SemaphoreSlim(AtOnce);
        var results = await Task.WhenAll(agents.Select(async agent =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try { return await OneAsync(agent, ct).ConfigureAwait(false); }
            finally { gate.Release(); }
        })).ConfigureAwait(false);
        return [.. results.OfType<AgentProblem>()];
    }

    private async Task<AgentProblem?> OneAsync(AgentHome agent, CancellationToken ct)
    {
        DeliveryFailure? delivery = null;
        string? signIn = null;
        try { delivery = await _receipts.LatestFailureAsync(agent.Home, ct).ConfigureAwait(false); }
        catch (MachineFilesException) { }
        try { signIn = ProviderSignIn.Problem(await modelOptions(agent.Profile, ct).ConfigureAwait(false)); }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { }
        return delivery is null && signIn is null ? null : new AgentProblem(agent.Profile, delivery, signIn);
    }
}
