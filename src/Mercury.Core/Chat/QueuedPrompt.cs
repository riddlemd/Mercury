using System.Text.Json.Nodes;

namespace Mercury.Core.Chat;

/// <summary>
/// A message waiting behind the running turn: one of the gateway's <c>pending</c> admissions with status
/// <c>queued</c>, or a send of ours still on its way (<see cref="Local"/>, no admission id yet).
/// <see cref="CanSteer"/> and <see cref="CanEdit"/> are the verbs the gateway serves for the row.
/// </summary>
public sealed record QueuedPrompt(string Id, string Text, bool Local = false, bool CanSteer = false, bool CanEdit = false, string? From = null,
    bool Automation = false, IReadOnlyList<MessageAttachment>? Files = null)
{
    /// <summary>One <c>pending</c> entry; null when it has no id.</summary>
    public static (QueuedPrompt Prompt, string Status, bool Steering)? FromPending(JsonObject entry)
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
        return (new QueuedPrompt(id, text, false, controls.Contains("steer"), controls.Contains("replace"), from, automation, files.Count > 0 ? files : null), status, steering);
    }
}
