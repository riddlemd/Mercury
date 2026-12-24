using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mercury.Core.Groups.Store;

/// <summary>One agent a machine reports (<c>GET /api/profiles</c>): its profile name and its own Hermes home on that machine.</summary>
public sealed record MachineAgent(string Profile, string Home);

/// <summary>
/// An agent's permanent id: <c>&lt;profile home&gt;/mercury/agent-id.json</c> = <c>{"id": "&lt;guid&gt;"}</c>, written by Mercury inside the
/// agent's own Hermes home. One id per agent, shared by every group it is in. Hermes's profile rename moves the whole home folder,
/// so the id moves with the agent and Mercury can find it again under its new name. The file is made only when absent and an
/// existing one is never overwritten. Rules: <c>docs/collab-groups.md</c> § Agent ids.
/// </summary>
public static class AgentIdFile
{
    public const string FileName = "agent-id.json";

    /// <summary>The id file of the agent whose home is <paramref name="profileHome"/>.</summary>
    public static string Path(string profileHome) => StorePaths.Join(profileHome, "mercury", FileName);

    /// <summary>The id in the file's text, or null when it holds none Mercury could have written (blank, not JSON, no <c>id</c>).</summary>
    public static string? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try { return JsonNode.Parse(text)?["id"] is JsonValue v && v.TryGetValue<string>(out var id) ? Clean(id) : null; }
        catch (JsonException) { return null; }
    }

    /// <summary>The file's text for an id.</summary>
    public static string Text(string id) => new JsonObject { ["id"] = id }.ToJsonString() + "\n";

    /// <summary>A fresh id.</summary>
    public static string NewId() => Guid.NewGuid().ToString("D");

    // An id is one line of letters, digits and dashes (a guid as Mercury writes it); anything else is no id.
    private static string? Clean(string id) =>
        id.Trim() is { Length: > 0 and <= 64 } t && t.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ? t.ToLowerInvariant() : null;

    /// <summary>The agent's id, or null when its home has no id file (or one without an id).</summary>
    public static async Task<string?> ReadAsync(IMachineFiles files, string profileHome, CancellationToken ct = default) =>
        Parse(await files.ReadTextAsync(Path(profileHome), ct).ConfigureAwait(false));

    /// <summary>The agent's id: the one in its home when there is one, else a new one written there (<paramref name="created"/>). An
    /// existing file is never overwritten, even one Mercury can't read (null then: the person or another tool owns it). After a write
    /// the file is read back, so a second Mercury that wrote first wins and both use its id.</summary>
    public static async Task<(string? Id, bool Created)> EnsureAsync(IMachineFiles files, string profileHome, Func<string>? newId = null, CancellationToken ct = default)
    {
        var path = Path(profileHome);
        var text = await files.ReadTextAsync(path, ct).ConfigureAwait(false);
        if (text is not null) return (Parse(text), false);
        var id = (newId ?? NewId)();
        await files.MkdirAsync(StorePaths.Join(profileHome, "mercury"), ct).ConfigureAwait(false);
        if (await files.StatAsync(path, ct).ConfigureAwait(false) is not null) return (await ReadAsync(files, profileHome, ct).ConfigureAwait(false), false);
        await files.WriteTextAsync(path, Text(id), ct).ConfigureAwait(false);
        var landed = await ReadAsync(files, profileHome, ct).ConfigureAwait(false);
        return (landed, landed == id);
    }
}

/// <summary>What the member check found for one member: nothing to do, its id to write, a rename to follow, or its agent gone.</summary>
public enum MemberLinkKind
{
    /// <summary>The member's profile is there and carries its id: nothing to do.</summary>
    Ok,

    /// <summary>The machine is offline or didn't list its agents: nothing is concluded (absence of data is not a missing agent).</summary>
    Unknown,

    /// <summary>The member had no id: its agent now has one (<see cref="MemberLink.AgentId"/>) and the group file gets it.</summary>
    SetId,

    /// <summary>The member's profile is gone (or holds another agent) and its id was found under <see cref="MemberLink.Profile"/>: renamed.</summary>
    Relink,

    /// <summary>No agent on the member's machine carries its id (or, without an id, its profile): shown as \"agent not found\".</summary>
    NotFound,
}

/// <summary>One member's outcome; <see cref="Profile"/> is the profile it lives under now (the new name for a rename).</summary>
public sealed record MemberLink(GroupMember Member, MemberLinkKind Kind, string? AgentId = null, string? Profile = null, bool Created = false);

/// <summary>
/// Follows each member to its agent by the permanent id: a member whose profile still holds its id is fine; one without an id gets
/// its agent's (made if absent); one whose profile is missing or holds another id is looked for among the machine's agents by id
/// and re-linked to the profile that has it (a Hermes profile rename). Machines that are offline or list no agents are never
/// concluded about. Reads only; the caller writes the group file.
/// </summary>
public static class MemberLinks
{
    public static async Task<IReadOnlyList<MemberLink>> CheckAsync(GroupFile group, IReadOnlyList<StoreMachine> machines, Func<string>? newId = null, CancellationToken ct = default)
    {
        var results = new List<MemberLink>();
        // One agent list and one set of id reads per machine per pass.
        var agentsOf = new Dictionary<string, IReadOnlyList<MachineAgent>?>();
        var idsOf = new Dictionary<(string Machine, string Profile), string?>();
        foreach (var member in group.Members)
        {
            if (machines.FirstOrDefault(m => m.Is(member.Machine)) is not { Online: true } machine) { results.Add(new(member, MemberLinkKind.Unknown)); continue; }
            try { results.Add(await CheckOneAsync(member, machine).ConfigureAwait(false)); }
            catch (MachineFilesException) { results.Add(new(member, MemberLinkKind.Unknown)); }
        }
        return results;

        async Task<MemberLink> CheckOneAsync(GroupMember member, StoreMachine machine)
        {
            if (!agentsOf.TryGetValue(machine.Id, out var agents)) agentsOf[machine.Id] = agents = await machine.Files.AgentsAsync(ct).ConfigureAwait(false);
            if (agents is not { Count: > 0 }) return new(member, MemberLinkKind.Unknown);
            var own = agents.FirstOrDefault(a => a.Profile.Equals(member.Profile, StringComparison.OrdinalIgnoreCase));
            if (member.AgentId is not { Length: > 0 } wanted)
            {
                if (own is null) return new(member, MemberLinkKind.NotFound);
                var (id, created) = await AgentIdFile.EnsureAsync(machine.Files, own.Home, newId, ct).ConfigureAwait(false);
                return id is null ? new(member, MemberLinkKind.Ok, Profile: own.Profile) : new(member, MemberLinkKind.SetId, id, own.Profile, created);
            }
            if (own is not null && await IdOf(machine, own).ConfigureAwait(false) == wanted) return new(member, MemberLinkKind.Ok, wanted, own.Profile);
            foreach (var other in agents.Where(a => !ReferenceEquals(a, own)))
                if (await IdOf(machine, other).ConfigureAwait(false) == wanted) return new(member, MemberLinkKind.Relink, wanted, other.Profile);
            // The profile is there with no id file at all and nobody else has the id: the file was lost, so it is written back.
            if (own is not null && await IdOf(machine, own).ConfigureAwait(false) is null)
            {
                var (id, created) = await AgentIdFile.EnsureAsync(machine.Files, own.Home, () => wanted, ct).ConfigureAwait(false);
                if (id == wanted) return new(member, MemberLinkKind.Ok, wanted, own.Profile, created);
            }
            return new(member, MemberLinkKind.NotFound, wanted);
        }

        async Task<string?> IdOf(StoreMachine machine, MachineAgent agent)
        {
            var key = (machine.Id, agent.Profile.ToLowerInvariant());
            if (!idsOf.TryGetValue(key, out var id)) idsOf[key] = id = await AgentIdFile.ReadAsync(machine.Files, agent.Home, ct).ConfigureAwait(false);
            return id;
        }
    }
}
