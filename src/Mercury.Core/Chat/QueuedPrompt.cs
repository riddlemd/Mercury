using System.Text.Json.Nodes;

namespace Mercury.Core.Chat;

/// <summary>
/// A message waiting behind the running turn: one of the gateway's <c>pending</c> admissions with status
/// <c>queued</c>, or a send of ours still on its way (<see cref="Local"/>, no admission id yet).
/// <see cref="CanSteer"/> and <see cref="CanEdit"/> are the verbs the gateway serves for the row.
/// <para>
/// A <see cref="Lost"/> row is an admission the gateway fenced <c>unknown</c>: its turn was running when the gateway
/// restarted, so whether the agent acted on it is not known. The queue behind it waits until someone acknowledges it
/// (<c>prompt.resolve_unknown</c>, at <see cref="Generation"/>); it is never sent again. A <see cref="Held"/> one
/// belongs to a worker that may have survived the restart: the gateway checks it on its own until
/// <see cref="ChecksUntil"/>, and after that only <c>prompt.recheck_detached_hold</c> can release it.
/// </para>
/// </summary>
public sealed record QueuedPrompt(string Id, string Text, bool Local = false, bool CanSteer = false, bool CanEdit = false, string? From = null,
    bool Automation = false, IReadOnlyList<MessageAttachment>? Files = null, bool Lost = false, long? Generation = null, bool Held = false,
    DateTimeOffset? ChecksUntil = null)
{
    /// <summary>A lost turn the person can acknowledge now: not held, and the gateway named its generation.</summary>
    public bool CanResolve => Lost && !Held && Generation is not null;

    /// <summary>A held turn whose automatic checks are over, so a manual check may release it.</summary>
    public bool CanRecheck(DateTimeOffset now) => Lost && Held && Generation is not null && (ChecksUntil is not { } until || until <= now);

    /// <summary>One <c>pending</c> entry; null when it has no id. <paramref name="now"/> turns a hold's
    /// <c>remaining_s</c> (owner clock) into a local deadline.</summary>
    public static (QueuedPrompt Prompt, string Status, bool Steering)? FromPending(JsonObject entry, DateTimeOffset? now = null)
    {
        if (entry["admission_id"] is not JsonValue idValue || !idValue.TryGetValue<string>(out var id) || id.Length == 0) return null;
        var controls = (entry["controls"] as JsonArray ?? []).OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null).ToHashSet();
        var raw = entry["text"] is JsonValue t && t.TryGetValue<string>(out var s) ? s : "";
        // An entry with files carries their @file: refs in its text; the strip shows the words and the names.
        var (text, files) = Attachments.Split(raw);
        if (files.Count > 0 && text.Length == 0) text = string.Join(", ", files.Select(f => f.Name));
        var status = entry["status"] is JsonValue st && st.TryGetValue<string>(out var ss) ? ss : "";
        var steering = entry["steering"] is JsonValue sv && sv.TryGetValue<bool>(out var b) && b;
        // Admitted by the gateway for an automation (a background process or subagent finishing, a bot wake): its
        // notice marking rides only the turn's message.start, never this entry.
        var automation = entry["automation"] is JsonValue a && a.TryGetValue<bool>(out var auto) && auto;
        var from = entry["client"]?["label"] is JsonValue l && l.TryGetValue<string>(out var label) ? label : automation ? "automation" : null;
        var lost = status == "unknown";
        long? generation = entry["execution_generation"] is JsonValue g && g.TryGetValue<long>(out var gen) ? gen : null;
        var hold = lost ? entry["detached_hold"] as JsonObject : null;
        DateTimeOffset? checksUntil = hold?["remaining_s"] is JsonValue r && r.TryGetValue<double>(out var remaining)
            ? (now ?? DateTimeOffset.UtcNow).AddSeconds(Math.Max(0, remaining)) : null;
        // A lost row takes no queue verbs: steering or editing a turn that may already have run means nothing.
        return (new QueuedPrompt(id, text, false, !lost && controls.Contains("steer"), !lost && controls.Contains("replace"), from, automation,
            files.Count > 0 ? files : null, lost, lost ? generation : null, hold is not null, checksUntil), status, steering);
    }
}

/// <summary>What <c>prompt.recheck_detached_hold</c> found: the worker is running, gone (the queue moves on),
/// or still can't be told apart (the chat stays paused).</summary>
public enum HoldCheck { Alive, Dead, Unverified, Failed, Unsupported }
