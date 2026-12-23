using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Mercury.Core.Groups.Store;

namespace Mercury.Core.Groups.Requests;

public enum CollabRequestKind { AddMemberNew, AddMemberExisting, RemoveMember, CreateGroup }

public enum CollabRequestState { Pending, Approved, Done, Declined, Failed }

/// <summary>One member a request names: where it runs and, for an existing agent, its profile; for a new one, its name and the agent to copy.</summary>
public sealed record CollabMemberSpec(string Machine, string? Name, string? CloneFrom, string? Profile, IReadOnlyList<string> Tags);

/// <summary>
/// A change an agent asked Mercury for through the plugin's <c>collab_groups</c> tool (<c>plugins/mercury/collab.py</c>). Mercury never
/// acts on it before the person approves. <see cref="Verified"/> is false when the plugin could not check the group against its own
/// copy of the store, so the card says Mercury checks it when approved.
/// </summary>
public sealed record CollabRequest(string Id, CollabRequestKind Kind, string Group, string? GroupId, bool Verified, string AskerProfile, string AskerSession,
    DateTimeOffset CreatedAt, CollabMemberSpec? Member, string? Instructions, string? RemoveName, string? RemoveProfile, string? RemoveMachine,
    string? Goal, string? Repo, IReadOnlyList<CollabMemberSpec> Members);

/// <summary>What the person's answer (or the work) left on a request: read from <c>&lt;id&gt;.result.json</c>.</summary>
public sealed record CollabResult(CollabRequestState State, string? Reason, string? By);

/// <summary>
/// The request files on a Hermes machine, under its root home: <c>mercury/requests/&lt;id&gt;.json</c> (written once by the agent's
/// plugin) and <c>&lt;id&gt;.result.json</c> (written by Mercury). One writer per file, in a folder apart from the group store, so
/// neither races the store's own writes. Design: <c>docs/mercury-plugin.md</c> § collab_groups.
/// </summary>
public static partial class CollabRequestFiles
{
    public const int Version = 1;

    public static string Folder(string home) => StorePaths.Join(home, "mercury", "requests");

    public static string Request(string home, string id) => StorePaths.Join(home, "mercury", "requests", id + ".json");

    public static string Result(string home, string id) => StorePaths.Join(home, "mercury", "requests", id + ".result.json");

    public static bool ValidId(string? id) => id is not null && IdShape().IsMatch(id);

    /// <summary>The request in a file's text, or null for anything Mercury doesn't understand (another version, an unknown kind, a bad id).</summary>
    public static CollabRequest? Parse(string? text)
    {
        try
        {
            if (JsonNode.Parse(text ?? "") is not JsonObject o || (int?)o["version"] != Version) return null;
            var id = Str(o, "id");
            var group = Str(o, "group");
            if (!ValidId(id) || group is null) return null;
            var kind = Str(o, "kind") switch
            {
                "add_member_new" => CollabRequestKind.AddMemberNew,
                "add_member_existing" => CollabRequestKind.AddMemberExisting,
                "remove_member" => CollabRequestKind.RemoveMember,
                "create_group" => CollabRequestKind.CreateGroup,
                _ => (CollabRequestKind?)null,
            };
            if (kind is null || o["args"] is not JsonObject args || o["asker"] is not JsonObject asker || Str(asker, "profile") is not { } profile) return null;
            var created = DateTimeOffset.TryParse(Str(o, "created_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : DateTimeOffset.MinValue;
            var member = kind is CollabRequestKind.AddMemberNew or CollabRequestKind.AddMemberExisting ? Spec(args) : null;
            if (kind is CollabRequestKind.AddMemberNew or CollabRequestKind.AddMemberExisting && member is null) return null;
            if (kind == CollabRequestKind.RemoveMember && Str(args, "member") is null) return null;
            var members = args["members"] is JsonArray list ? [.. list.OfType<JsonObject>().Select(Spec).OfType<CollabMemberSpec>()] : new List<CollabMemberSpec>();
            return new CollabRequest(id!, kind.Value, group, Str(o, "group_id"), o["verified"]?.GetValue<bool>() ?? true, profile, Str(asker, "session_id") ?? "", created,
                member, Str(args, "instructions"), Str(args, "member"), Str(args, "profile"), Str(args, "machine"), Str(args, "goal"), Str(args, "repo"), members);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { return null; }
    }

    private static CollabMemberSpec? Spec(JsonObject o) =>
        Str(o, "machine") is { } machine
            ? new CollabMemberSpec(machine, Str(o, "name"), Str(o, "clone_from"), Str(o, "profile"),
                o["tags"] is JsonArray tags ? [.. tags.Select(t => t?.ToString().Trim().ToLowerInvariant()).Where(t => !string.IsNullOrEmpty(t)).Select(t => t!)] : [])
            : null;

    private static string? Str(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Trim().Length > 0 ? s.Trim() : null;

    public static string ResultJson(string id, CollabRequestState state, string? reason, InstanceIdentity by, DateTimeOffset at)
    {
        var o = new JsonObject
        {
            ["version"] = Version, ["id"] = id, ["state"] = state.ToString().ToLowerInvariant(),
            ["at"] = at.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture), ["by"] = by.Name, ["instance_id"] = by.Id,
        };
        if (!string.IsNullOrWhiteSpace(reason)) o["reason"] = reason;
        return o.ToJsonString();
    }

    /// <summary>A result file's state, or null when it names a state the plugin doesn't know.</summary>
    public static CollabResult? ParseResult(string? text)
    {
        try
        {
            if (JsonNode.Parse(text ?? "") is not JsonObject o) return null;
            var state = Str(o, "state") switch
            {
                "pending" => CollabRequestState.Pending, "approved" => CollabRequestState.Approved, "done" => CollabRequestState.Done,
                "declined" => CollabRequestState.Declined, "failed" => CollabRequestState.Failed, _ => (CollabRequestState?)null,
            };
            return state is { } s ? new CollabResult(s, Str(o, "reason"), Str(o, "by")) : null;
        }
        catch (JsonException) { return null; }
    }

    [GeneratedRegex("^cr-[0-9a-f]{8}$")]
    private static partial Regex IdShape();
}

/// <summary>The plain words of a request for the confirm card.</summary>
public static class CollabRequestWording
{
    /// <param name="machineLabel">Turns the machine as the agent typed it into how Mercury names it (the label it shows).</param>
    public static string Describe(CollabRequest r, Func<string, string> machineLabel) => r.Kind switch
    {
        CollabRequestKind.AddMemberNew => $"{r.Group}: create {NewAgent(r.Member!, machineLabel)} and add it",
        CollabRequestKind.AddMemberExisting => $"{r.Group}: add {Existing(r.Member!, machineLabel)}",
        CollabRequestKind.RemoveMember => $"{r.Group}: remove {r.RemoveName} from the group (the agent is not deleted)",
        _ => $"Create the group “{r.Group}”{(r.Goal is { } goal ? $" ({goal})" : "")}"
            + (r.Members.Count > 0 ? $" with {r.Members.Count} member{(r.Members.Count == 1 ? "" : "s")}: {string.Join(", ", r.Members.Select(m => m.Profile is null ? NewAgent(m, machineLabel) : Existing(m, machineLabel)))}" : ""),
    };

    private static string NewAgent(CollabMemberSpec m, Func<string, string> label) =>
        $"a new agent{(m.Name is { } n ? $" “{n}”" : "")} on {label(m.Machine)}{(m.CloneFrom is { } c ? $" (copied from {c})" : "")}";

    private static string Existing(CollabMemberSpec m, Func<string, string> label) => $"the existing agent “{m.Profile}” on {label(m.Machine)}";

    /// <summary>A note when the plugin could not check the request against its own copy of the store.</summary>
    public static string Caveat(CollabRequest r) => r.Verified ? "" : "Not checked against the group yet: Mercury checks it when you approve.";
}
