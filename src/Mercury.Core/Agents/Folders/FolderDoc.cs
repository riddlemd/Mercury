using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mercury.Core.Agents.Folders;

/// <summary>One folder: its permanent id (a guid made once; every reference uses it), a display-only name, and its members
/// in order. A member is an agent's permanent id (<c>agent-id.json</c>) or, where it has none, its profile name.</summary>
public sealed record AgentFolder(string Id, string Name, IReadOnlyList<string> Members);

/// <summary>How a folder member names an agent: by permanent id when it has one, else by profile name. A change matches a member
/// written either way, so an agent that got an id later is still found.</summary>
public sealed record AgentRef(string? Id, string Profile)
{
    /// <summary>What a folder stores for this agent.</summary>
    public string Key => string.IsNullOrEmpty(Id) ? Profile : Id;

    public bool Is(string member) =>
        (!string.IsNullOrEmpty(Id) && string.Equals(member, Id, StringComparison.OrdinalIgnoreCase)) || string.Equals(member, Profile, StringComparison.Ordinal);
}

/// <summary>
/// A machine's folders file (<c>&lt;home&gt;/mercury/agent-folders.json</c>) as an immutable document: <c>{"version":1,"folders":[{"id","name",
/// "members":[…]}]}</c>. Every operation returns a new document and keeps what it doesn't know (other top-level keys and other
/// keys on a folder), so a newer Mercury's additions survive an older one's write. Folders are found by id, never by name.
/// </summary>
public sealed class FolderDoc : IFolderFile<FolderDoc>
{
    public const int Version = 1;
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    private readonly JsonObject _root;

    private FolderDoc(JsonObject root) => _root = root;

    public static FolderDoc Empty => new(new JsonObject { ["version"] = Version, ["folders"] = new JsonArray() });

    /// <summary>The document in <paramref name="text"/>; an absent file (null) is an empty one. Null when the text isn't a folders
    /// file this Mercury may rewrite (not JSON, not an object, or a newer version): such a file is never overwritten.</summary>
    public static FolderDoc? Parse(string? text)
    {
        if (text is null) return Empty;
        try
        {
            if (JsonNode.Parse(text) is not JsonObject root) return null;
            if (root["version"] is JsonValue v && v.TryGetValue<int>(out var version) && version > Version) return null;
            if (root["folders"] is not null and not JsonArray) return null;
            return new FolderDoc(root);
        }
        catch (JsonException) { return null; }
    }

    public string ToText()
    {
        // The file's own key order is kept; a missing version is added in front.
        var copy = (JsonObject)_root.DeepClone();
        if (copy["version"] is null) copy.Insert(0, "version", Version);
        return copy.ToJsonString(Indented) + "\n";
    }

    /// <summary>The folders with a usable id, in file order. A malformed entry stays in the file but isn't listed.</summary>
    public IReadOnlyList<AgentFolder> Folders =>
    [
        .. Array().OfType<JsonObject>().Select(Read).OfType<AgentFolder>()
    ];

    private static AgentFolder? Read(JsonObject o)
    {
        if (o["id"] is not JsonValue id || !id.TryGetValue<string>(out var folderId) || string.IsNullOrWhiteSpace(folderId)) return null;
        var name = o["name"] is JsonValue n && n.TryGetValue<string>(out var s) ? s : "";
        return new AgentFolder(folderId, name, [.. MembersOf(o)]);
    }

    private static IEnumerable<string> MembersOf(JsonObject o) =>
        (o["members"] as JsonArray ?? []).OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null).OfType<string>().Where(s => s.Length > 0);

    private JsonArray Array() => _root["folders"] as JsonArray ?? [];

    private static string? IdOf(JsonObject o) => o["id"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private FolderDoc Edit(Action<JsonArray> change)
    {
        var root = (JsonObject)_root.DeepClone();
        if (root["folders"] is not JsonArray folders) root["folders"] = folders = [];
        if (root["version"] is null) root["version"] = Version;
        change(folders);
        return new FolderDoc(root);
    }

    private static JsonObject? Find(JsonArray folders, string id) => folders.OfType<JsonObject>().FirstOrDefault(o => IdOf(o) == id);

    private static void SetMembers(JsonObject folder, IEnumerable<string> members)
    {
        var array = new JsonArray();
        foreach (var m in members) array.Add(m);
        folder["members"] = array;
    }

    /// <summary>A new folder at the end.</summary>
    public FolderDoc Create(string id, string name) => Edit(folders =>
    {
        if (Find(folders, id) is not null) return;
        var folder = new JsonObject { ["id"] = id, ["name"] = name };
        SetMembers(folder, []);
        folders.Add(folder);
    });

    /// <summary>Changes the display name only; a blank name keeps the old one.</summary>
    public FolderDoc Rename(string id, string name) => string.IsNullOrWhiteSpace(name) ? this : Edit(folders =>
    {
        if (Find(folders, id) is { } folder) folder["name"] = name.Trim();
    });

    /// <summary>Removes the folder; its agents are simply in none, so they are loose again.</summary>
    public FolderDoc Delete(string id) => Edit(folders =>
    {
        if (Find(folders, id) is { } folder) folders.Remove(folder);
    });

    /// <summary>Takes the agent out of every folder, then (for a folder id that exists) puts it into that one at
    /// <paramref name="index"/> (the end by default). A folder that is gone leaves the agent loose.</summary>
    public FolderDoc Move(AgentRef agent, string? folderId, int? index = null) => Edit(folders =>
    {
        foreach (var o in folders.OfType<JsonObject>()) SetMembers(o, MembersOf(o).Where(m => !agent.Is(m)));
        if (folderId is null || Find(folders, folderId) is not { } target) return;
        var members = MembersOf(target).ToList();
        members.Insert(Math.Clamp(index ?? members.Count, 0, members.Count), agent.Key);
        SetMembers(target, members);
    });

    /// <summary>Puts the folders in the given id order; ones not named keep their order after them.</summary>
    public FolderDoc ReorderFolders(IReadOnlyList<string> ids) => Edit(folders =>
    {
        var all = folders.OfType<JsonObject>().ToList();
        var first = ids.Distinct().Select(id => all.FirstOrDefault(o => IdOf(o) == id)).OfType<JsonObject>().ToList();
        var ordered = first.Concat(all.Where(o => !first.Contains(o))).ToList();
        folders.Clear();
        foreach (var o in ordered) folders.Add(o);
    });

    /// <summary>Orders a folder's members: the named agents first in the given order, the rest (agents not shown here) after.</summary>
    public FolderDoc ReorderMembers(string folderId, IReadOnlyList<AgentRef> agents) => Edit(folders =>
    {
        if (Find(folders, folderId) is not { } folder) return;
        var members = MembersOf(folder).ToList();
        var first = agents.Select(a => members.FirstOrDefault(a.Is)).OfType<string>().Distinct().ToList();
        SetMembers(folder, first.Concat(members.Where(m => !first.Contains(m))));
    });

    /// <summary>An agent renamed by profile name: a member written as its old name now reads as the new one (a member written as
    /// its id needs nothing).</summary>
    public FolderDoc RenameMember(string from, string to) => Edit(folders =>
    {
        foreach (var o in folders.OfType<JsonObject>())
        {
            var members = MembersOf(o).ToList();
            if (!members.Contains(from, StringComparer.Ordinal)) continue;
            SetMembers(o, members.Select(m => m == from ? to : m).Distinct(StringComparer.Ordinal));
        }
    });

    /// <summary>An agent deleted: it leaves every folder.</summary>
    public FolderDoc Forget(AgentRef agent) => Edit(folders =>
    {
        foreach (var o in folders.OfType<JsonObject>()) SetMembers(o, MembersOf(o).Where(m => !agent.Is(m)));
    });
}
