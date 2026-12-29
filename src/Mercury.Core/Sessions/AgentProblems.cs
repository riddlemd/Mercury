using System.Text.Json;
using System.Text.Json.Nodes;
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

/// <summary>An agent's current provider that can't run turns: <see cref="Expired"/> is a sign-in that has to be redone, otherwise there is none.</summary>
public sealed record SignInProblem(string Slug, string Name, bool Expired)
{
    /// <summary>
    /// What the person's dismissal is kept under: machine, agent, provider and which of the two states it is in, so the
    /// notice stays hidden until the problem changes (missing becoming expired, another provider) and returns then.
    /// </summary>
    public string DismissKey(string hostId, string profile) => $"sign-in:{hostId}:{profile}:{Slug}:{(Expired ? "expired" : "missing")}";
}

/// <summary>Whether an agent's current provider has a sign-in, read from <c>GET /api/model/options</c> (Hermes's own picker payload).</summary>
public static class ProviderSignIn
{
    /// <summary>
    /// The sign-in problem of an agent whose current provider can't run turns, or null. A current provider row that says
    /// <c>authenticated: false</c> is the problem (<c>reauth_required</c> reads as expired); a current provider the list omits entirely
    /// is one too (Hermes drops a provider that lost its credentials). A row that doesn't say is taken as fine.
    /// </summary>
    public static SignInProblem? Problem(JsonNode? modelOptions)
    {
        if (modelOptions is not JsonObject options) return null;
        var providers = (options["providers"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        var current = providers.FirstOrDefault(p => Flag(p["is_current"]) == true);
        if (current is not null)
        {
            if (Flag(current["authenticated"]) != false) return null;
            var slug = Str(current["slug"]);
            var name = Str(current["name"]) ?? slug ?? "provider";
            return new SignInProblem(slug ?? name, name, Flag(current["reauth_required"]) == true);
        }
        var chosen = Str(options["provider"]);
        if (chosen is null) return null;
        return providers.Any(p => Str(p["slug"]) == chosen) ? null : new SignInProblem(chosen, chosen, Expired: false);
    }

    /// <summary>The current provider positively reports it is signed in (and needs no new sign-in): a failure about signing in is then fixed.</summary>
    public static bool IsSignedIn(JsonNode? modelOptions)
    {
        if (modelOptions is not JsonObject options) return false;
        var current = (options["providers"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(p => Flag(p["is_current"]) == true);
        return current is not null && Flag(current["authenticated"]) == true && Flag(current["reauth_required"]) != true;
    }

    private static bool? Flag(JsonNode? node) => node is JsonValue v && v.GetValueKind() is JsonValueKind.True or JsonValueKind.False ? v.GetValueKind() == JsonValueKind.True : null;

    private static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) && s.Trim() is { Length: > 0 } t ? t : null;
}

/// <summary>What is wrong with one agent: a delivered message it couldn't run, its provider having no sign-in, and/or its Honcho memory settings saved under an old name.</summary>
public sealed record AgentProblem(string Profile, DeliveryFailure? Delivery, SignInProblem? SignIn, HonchoMismatch? Memory = null, SignInCleanup? Cleanup = null)
{
    private const string NotRerun = "That message won't run again by itself. Send it again once signed in.";

    /// <summary>The problem without what the person dismissed; null when nothing is left, the same instance when nothing changed.</summary>
    public AgentProblem? Without(IReadOnlySet<string> dismissed, string hostId = "")
    {
        var delivery = Delivery is { } d && dismissed.Contains(d.DeliveryId) ? null : Delivery;
        var signIn = SignIn is { } s && dismissed.Contains(s.DismissKey(hostId, Profile)) ? null : SignIn;
        var memory = Memory is { } m && dismissed.Contains(m.DismissKey(hostId)) ? null : Memory;
        var cleanup = Cleanup;
        if (cleanup is { Unused.Count: > 0 } && dismissed.Contains(cleanup.DismissKey(hostId, Profile))) cleanup = cleanup with { Unused = [] };
        // Dead rows are only offered beside the sign-in problem they belong to.
        if (cleanup is { Unused.Count: 0 } && (cleanup.Stale.Count == 0 || signIn is null)) cleanup = null;
        if (ReferenceEquals(delivery, Delivery) && ReferenceEquals(signIn, SignIn) && ReferenceEquals(memory, Memory) && ReferenceEquals(cleanup, Cleanup)) return this;
        return delivery is null && signIn is null && memory is null && cleanup is null ? null : this with { Delivery = delivery, SignIn = signIn, Memory = memory, Cleanup = cleanup };
    }

    /// <summary>The popover's content: sign-in first, then the failed delivery; raw Hermes text only in <see cref="ProblemNotice.Raw"/>.</summary>
    public ProblemNotice Notice(string hostId, string agentLabel, string machine, DateTimeOffset now)
    {
        var items = new List<ProblemItem>();
        var reasons = new List<string>();
        ProblemWording? signInWording = null;
        if (SignIn is { } signIn)
        {
            var wording = signInWording = AgentProblemWording.ForSignIn(signIn, Profile);
            items.Add(new(wording.Kind, $"{wording.Reason} on {machine}.", wording.Command, signIn.DismissKey(hostId, Profile)));
            reasons.Add(wording.Reason);
        }
        string? raw = null, hint = null;
        if (Delivery is { } delivery)
        {
            var wording = AgentProblemWording.ForError(delivery.Error, Profile);
            var ago = $"A message sent to it {When(delivery.At, now)} didn't run";
            var first = items.Count == 0;
            var text = wording.Kind == ProblemKind.Unknown
                ? (first ? $"{ago} on {machine}." : $"{ago}.")
                : signInWording?.Reason == wording.Reason ? $"{ago}."
                : first ? $"{wording.Reason} on {machine}. {ago}." : $"{wording.Reason}. {ago}.";
            items.Add(new(wording.Kind, text, wording.Command, delivery.DeliveryId));
            reasons.Add(wording.Reason);
            raw = delivery.Error.Trim() is { Length: > 0 } trimmed ? trimmed : null;
            if (wording.IsSignIn) hint = NotRerun;
        }
        if (Memory is { } memory)
        {
            var wording = AgentProblemWording.ForMemory(memory, agentLabel);
            items.Add(new(ProblemKind.MemorySettings, wording.Text, null, memory.DismissKey(hostId)));
            reasons.Add(wording.Reason);
        }
        var rows = new List<string>();
        if (Cleanup is { } cleanup)
        {
            if (SignIn is not null) rows.AddRange(cleanup.Stale.Select(r => $"{r.Label} · {r.Id} · expired"));
            if (cleanup.Unused.Count > 0)
            {
                var wording = AgentProblemWording.ForDuplicates(cleanup, agentLabel);
                items.Add(new(ProblemKind.DuplicateSignIns, wording.Text, null, cleanup.DismissKey(hostId, Profile)));
                reasons.Add(wording.Reason);
                rows.AddRange(cleanup.Unused.Select(r => $"{r.Label} · {r.Id} · never used"));
            }
        }
        var kinds = items.Select(i => i.Kind).ToList();
        var title = kinds.All(k => k == ProblemKind.MemorySettings) ? AgentProblemWording.ForMemory(Memory!, agentLabel).Title
            : kinds.All(k => k == ProblemKind.DuplicateSignIns) ? AgentProblemWording.ForDuplicates(Cleanup!, agentLabel).Title
            : kinds.All(k => k is ProblemKind.MemorySettings or ProblemKind.DuplicateSignIns) ? $"{agentLabel} needs attention"
            : kinds.Any(k => k is ProblemKind.NotSignedIn or ProblemKind.SignInExpired or ProblemKind.SignInRejected) ? $"{agentLabel} can't run messages"
            : kinds.All(k => k == ProblemKind.RateLimited) ? $"{agentLabel} is being rate limited"
            : $"A message to {agentLabel} didn't run";
        return new ProblemNotice(title, string.Join(" · ", reasons.Distinct()), items, [.. items.Select(i => i.Command).OfType<string>().Distinct()], raw, hint, rows);
    }

    /// <summary>How long ago: the panel's short form with "ago" (<c>5m ago</c>), <c>just now</c>, or a date once it is a week old.</summary>
    public static string When(DateTimeOffset at, DateTimeOffset now)
    {
        var age = now - at;
        if (age < TimeSpan.FromMinutes(1)) return "just now";
        var short1 = RelativeTime.Format(at, now);
        return age < TimeSpan.FromDays(7) ? $"{short1} ago" : short1;
    }

}

/// <summary>An agent and its profile home on a machine.</summary>
public sealed record AgentHome(string Profile, string Home);

/// <summary>
/// One machine's problem scan over its agents (<see cref="DeliveryReceipts"/> and <see cref="ProviderSignIn"/>): read-only, a few
/// agents at a time. Each part of each agent fails on its own and quietly (an older Hermes without the files API, one slow
/// agent), so what can be read still shows; only Mercury's own stop propagates.
/// </summary>
public sealed class MachineProblemScan(IMachineFiles files, Func<string, CancellationToken, Task<JsonNode?>> modelOptions, Func<string, CancellationToken, Task<JsonNode?>>? credentialPool = null)
{
    private const int AtOnce = 4;
    private readonly DeliveryReceipts _receipts = new(files);
    private readonly Func<string, CancellationToken, Task<JsonNode?>>? _pool = credentialPool;

    /// <summary>The Honcho settings check of this machine (also used to apply its fix).</summary>
    public HonchoSettings Memory { get; } = new(files);

    /// <summary>The agents that have a problem, in the order given.</summary>
    public async Task<IReadOnlyList<AgentProblem>> ScanAsync(IReadOnlyList<AgentHome> agents, CancellationToken ct = default) =>
        await ScanAsync(agents, null, ct).ConfigureAwait(false);

    /// <summary><paramref name="renamedFrom"/> maps an agent's name to the name it had before Mercury renamed it: that name's memory block is its candidate.</summary>
    public async Task<IReadOnlyList<AgentProblem>> ScanAsync(IReadOnlyList<AgentHome> agents, IReadOnlyDictionary<string, string>? renamedFrom, CancellationToken ct = default)
    {
        using var gate = new SemaphoreSlim(AtOnce);
        var results = await Task.WhenAll(agents.Select(async agent =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try { return await OneAsync(agent, agents, renamedFrom?.GetValueOrDefault(agent.Profile), ct).ConfigureAwait(false); }
            finally { gate.Release(); }
        })).ConfigureAwait(false);
        return [.. results.OfType<AgentProblem>()];
    }

    private async Task<AgentProblem?> OneAsync(AgentHome agent, IReadOnlyList<AgentHome> all, string? renamedFrom, CancellationToken ct)
    {
        DeliveryFailure? delivery = null;
        SignInProblem? signIn = null;
        HonchoMismatch? memory = null;
        SignInCleanup? cleanup = null;
        try { memory = await Memory.CheckAsync(agent, all, renamedFrom, ct).ConfigureAwait(false); }
        catch (MachineFilesException) { }
        try { delivery = await _receipts.LatestFailureAsync(agent.Home, ct).ConfigureAwait(false); }
        catch (MachineFilesException) { }
        try
        {
            var options = await modelOptions(agent.Profile, ct).ConfigureAwait(false);
            signIn = ProviderSignIn.Problem(options);
            // A failure about signing in is fixed once the provider reports it is signed in: not a dismissal, so it comes back if the sign-in goes again.
            if (delivery is not null && ProviderSignIn.IsSignedIn(options) && AgentProblemWording.ForError(delivery.Error, agent.Profile).IsSignIn) delivery = null;
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { }
        // Hermes older than the pool routes, or a pool that won't answer: the other problems still show.
        if (_pool is not null)
            try { cleanup = SignInPool.Cleanup(await _pool(agent.Profile, ct).ConfigureAwait(false), signIn); }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { }
        return delivery is null && signIn is null && memory is null && cleanup is null ? null : new AgentProblem(agent.Profile, delivery, signIn, memory, cleanup);
    }
}
