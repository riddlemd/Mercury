using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mercury.Core.Agents.Folders;

/// <summary>One chat folder of an agent: its permanent id (a guid made once; every reference uses it), a display-only name, and the
/// session ids it holds, in order.</summary>
public sealed record ChatFolder(string Id, string Name, IReadOnlyList<string> Chats);

/// <summary>
/// A machine's chat folders file (<c>&lt;home&gt;/mercury/chat-folders.json</c>) as an immutable document:
/// <c>{"version":1,"agents":{"&lt;agent id or profile&gt;":{"folders":[{"id","name","chats":[…]}]}}}</c>. An agent's entry is found by its
/// permanent id first, else by its profile name, the same resolution as agent folders; the first change by an agent that has an id moves
/// a name-keyed entry to the id in place. Every operation returns a new document (or this one when nothing changed) and keeps what it
/// doesn't know (other top-level keys, other keys on an agent entry or a folder). Folders are found by id, never by name.
/// </summary>
public sealed class ChatFolderDoc : IFolderFile<ChatFolderDoc>
{
    public const int Version = 1;
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    private readonly JsonObject _root;

    private ChatFolderDoc(JsonObject root) => _root = root;

    public static ChatFolderDoc Empty => new(new JsonObject { ["version"] = Version, ["agents"] = new JsonObject() });

    /// <summary>The document in <paramref name="text"/>; an absent file (null) is an empty one. Null when the text isn't a chat folders
    /// file this Mercury may rewrite (not JSON, not an object, a newer version, or agents that aren't an object).</summary>
    public static ChatFolderDoc? Parse(string? text)
    {
        if (text is null) return Empty;
        try
        {
            if (JsonNode.Parse(text) is not JsonObject root) return null;
            if (root["version"] is JsonValue v && v.TryGetValue<int>(out var version) && version > Version) return null;
            if (root["agents"] is not null and not JsonObject) return null;
            return new ChatFolderDoc(root);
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

    /// <summary>The keys of the agent entries, in file order.</summary>
    public IReadOnlyList<string> AgentKeys => [.. Agents(_root).Select(a => a.Key)];

    /// <summary>The agent's folders with a usable id, in file order. A malformed entry stays in the file but isn't listed.</summary>
    public IReadOnlyList<ChatFolder> FoldersOf(AgentRef agent) =>
        KeyOf(Agents(_root), agent) is { } key && Agents(_root)[key] is JsonObject entry ? [.. FolderArray(entry).OfType<JsonObject>().Select(Read).OfType<ChatFolder>()] : [];

    private static JsonObject Agents(JsonObject root) => root["agents"] as JsonObject ?? [];

    private static JsonArray FolderArray(JsonObject entry) => entry["folders"] as JsonArray ?? [];

    // By permanent id first (ids are guids, so any case), else by profile name.
    private static string? KeyOf(JsonObject agents, AgentRef agent)
    {
        if (!string.IsNullOrEmpty(agent.Id) && agents.Select(a => a.Key).FirstOrDefault(k => string.Equals(k, agent.Id, StringComparison.OrdinalIgnoreCase)) is { } byId) return byId;
        return agents.ContainsKey(agent.Profile) ? agent.Profile : null;
    }

    private static ChatFolder? Read(JsonObject o)
    {
        if (IdOf(o) is not { } id || string.IsNullOrWhiteSpace(id)) return null;
        var name = o["name"] is JsonValue n && n.TryGetValue<string>(out var s) ? s : "";
        return new ChatFolder(id, name, [.. ChatsOf(o)]);
    }

    private static IEnumerable<string> ChatsOf(JsonObject o) =>
        (o["chats"] as JsonArray ?? []).OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null).OfType<string>().Where(s => s.Length > 0);

    private static string? IdOf(JsonObject o) => o["id"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static JsonObject? Find(JsonArray folders, string id) => folders.OfType<JsonObject>().FirstOrDefault(o => IdOf(o) == id);

    private static void SetChats(JsonObject folder, IEnumerable<string> chats)
    {
        var array = new JsonArray();
        foreach (var c in chats) array.Add(c);
        folder["chats"] = array;
    }

    /// <summary>
    /// Applies <paramref name="change"/> to the agent's folders. Nothing changed: this document, as it was (no entry made, no key moved).
    /// <paramref name="create"/> makes an entry for an agent that has none (under its id when it has one).
    /// </summary>
    private ChatFolderDoc Edit(AgentRef agent, Action<JsonArray> change, bool create = false)
    {
        var root = (JsonObject)_root.DeepClone();
        if (root["agents"] is not JsonObject agents) root["agents"] = agents = [];
        var key = KeyOf(agents, agent);
        if (key is null && !create) return this;
        var entry = key is null ? new JsonObject { ["folders"] = new JsonArray() } : agents[key] as JsonObject;
        if (entry is null) return this; // A malformed entry is left alone.
        if (entry["folders"] is not JsonArray folders) entry["folders"] = folders = [];
        var before = folders.ToJsonString();
        change(folders);
        if (folders.ToJsonString() == before) return this;
        if (key is null) agents[agent.Key] = entry;
        else if (!string.IsNullOrEmpty(agent.Id) && !string.Equals(key, agent.Id, StringComparison.OrdinalIgnoreCase)) Rekey(agents, key, agent.Id);
        if (root["version"] is null) root["version"] = Version;
        return new ChatFolderDoc(root);
    }

    // Renames an agent's key where it stands, so the file's order (and a diff of it) stays calm.
    private static void Rekey(JsonObject agents, string from, string to)
    {
        if (agents.ContainsKey(to)) return;
        var all = agents.ToList();
        agents.Clear();
        foreach (var (k, v) in all) agents[k == from ? to : k] = v;
    }

    /// <summary>A new folder at the end of the agent's folders; an id already there changes nothing.</summary>
    public ChatFolderDoc Create(AgentRef agent, string id, string name) => Edit(agent, folders =>
    {
        if (Find(folders, id) is not null) return;
        var folder = new JsonObject { ["id"] = id, ["name"] = name };
        SetChats(folder, []);
        folders.Add(folder);
    }, create: true);

    /// <summary>Changes the display name only; a blank name keeps the old one.</summary>
    public ChatFolderDoc Rename(AgentRef agent, string id, string name) => string.IsNullOrWhiteSpace(name) ? this : Edit(agent, folders =>
    {
        if (Find(folders, id) is { } folder) folder["name"] = name.Trim();
    });

    /// <summary>Removes the folder; its chats are simply in none, so they are loose again. Chats themselves are never touched.</summary>
    public ChatFolderDoc Delete(AgentRef agent, string id) => Edit(agent, folders =>
    {
        if (Find(folders, id) is { } folder) folders.Remove(folder);
    });

    /// <summary>Takes the chat out of every folder of the agent, then (for a folder id that exists) puts it into that one at
    /// <paramref name="index"/> (the end by default). A folder that is gone leaves the chat loose.</summary>
    public ChatFolderDoc Move(AgentRef agent, string sessionId, string? folderId, int? index = null) => Edit(agent, folders =>
    {
        foreach (var o in folders.OfType<JsonObject>())
            if (ChatsOf(o).Contains(sessionId)) SetChats(o, ChatsOf(o).Where(c => c != sessionId));
        if (folderId is null || Find(folders, folderId) is not { } target) return;
        var chats = ChatsOf(target).ToList();
        chats.Insert(Math.Clamp(index ?? chats.Count, 0, chats.Count), sessionId);
        SetChats(target, chats);
    });

    /// <summary>Puts the agent's folders in the given id order; ones not named keep their order after them.</summary>
    public ChatFolderDoc ReorderFolders(AgentRef agent, IReadOnlyList<string> ids) => Edit(agent, folders =>
    {
        var all = folders.OfType<JsonObject>().ToList();
        var first = ids.Distinct().Select(id => all.FirstOrDefault(o => IdOf(o) == id)).OfType<JsonObject>().ToList();
        var ordered = first.Concat(all.Where(o => !first.Contains(o))).ToList();
        folders.Clear();
        foreach (var o in ordered) folders.Add(o);
    });

    /// <summary>Drops chats the agent no longer has (deleted or archived) from its folders. Called on a write only, with a complete
    /// list, so a list that is briefly short never empties a folder.</summary>
    public ChatFolderDoc Prune(AgentRef agent, IReadOnlySet<string> existing) => Edit(agent, folders =>
    {
        foreach (var o in folders.OfType<JsonObject>())
            if (ChatsOf(o).Any(c => !existing.Contains(c))) SetChats(o, ChatsOf(o).Where(existing.Contains));
    });

    /// <summary>An agent renamed by profile name: its name-keyed entry reads as the new name (an id-keyed one needs nothing).</summary>
    public ChatFolderDoc RenameAgent(string from, string to)
    {
        if (!Agents(_root).ContainsKey(from) || Agents(_root).ContainsKey(to)) return this;
        var root = (JsonObject)_root.DeepClone();
        Rekey((JsonObject)root["agents"]!, from, to);
        return new ChatFolderDoc(root);
    }

    /// <summary>An agent deleted: its entries (by id and by name) go.</summary>
    public ChatFolderDoc Forget(AgentRef agent)
    {
        var keys = Agents(_root).Select(a => a.Key).Where(agent.Is).ToList();
        if (keys.Count == 0) return this;
        var root = (JsonObject)_root.DeepClone();
        var agents = (JsonObject)root["agents"]!;
        foreach (var k in keys) agents.Remove(k);
        return new ChatFolderDoc(root);
    }
}
