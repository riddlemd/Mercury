using System.Text.Json.Nodes;

namespace Mercury.Core.Agents;

/// <summary>One folder the Project folder picker offers: a Hermes project's primary folder (<see cref="IsProject"/>, labelled with the
/// project's name) or a git repository Hermes found on the machine (labelled with its folder name).</summary>
public sealed record FolderChoice(string Path, string Label, bool IsProject);

/// <summary>What the picker offers, and whether the machine may be asked to look for more repositories (its repo scan is on).</summary>
public sealed record FolderOffer(IReadOnlyList<FolderChoice> Choices, bool CanScan);

/// <summary>
/// The folders the agent's machine knows about, for the Project folder picker: <c>GET /api/chat/workspaces?profile=</c> (Hermes
/// <c>hermes_cli/web_routers/chat_workspaces.py</c>), the same projects (<c>projects.db</c>, shared by the machine's profiles) and
/// discovered repositories (from the agent's chats and the machine's repo scan; each is its repository's main checkout) that Hermes
/// Desktop's sidebar shows. Only a shortcut for typing: the pick still goes through <see cref="ProjectFolders"/>, so Mercury's rule (the
/// checkout on main) decides what is kept. A Hermes project is where an agent works, not which checkout specs come from, so it is only
/// offered, never followed.
/// </summary>
public static class FolderChoices
{
    /// <summary>The whole answer: <see cref="Parse"/>'s folders and <c>scan_enabled</c>.</summary>
    public static FolderOffer Offer(JsonNode? answer, string? profile = null) =>
        new(Parse(answer, profile), answer is JsonObject o && Bool(o["scan_enabled"]));

    /// <summary>Projects first (the agent's own, then the rest, as Hermes lists them), then repositories most recently used first; a
    /// folder offered as a project isn't offered again as a repository. Archived projects and entries without a path are left out.</summary>
    public static IReadOnlyList<FolderChoice> Parse(JsonNode? answer, string? profile = null)
    {
        if (answer is not JsonObject o) return [];
        var projects = new List<(FolderChoice Choice, bool Own)>();
        foreach (var p in (o["projects"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (Bool(p["archived"]) || PrimaryPath(p) is not { } path) continue;
            var own = profile is not null && (p["agents"] as JsonArray ?? []).Any(a => Text(a) is { } name && name.Equals(profile, StringComparison.OrdinalIgnoreCase));
            projects.Add((new FolderChoice(path, Text(p["name"]) ?? Leaf(path), true), own));
        }
        var choices = new List<FolderChoice>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (choice, _) in projects.Where(p => p.Own).Concat(projects.Where(p => !p.Own)))
            if (seen.Add(Key(choice.Path))) choices.Add(choice);
        foreach (var r in (o["repos"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (Text(r["root"]) is not { } root || !seen.Add(Key(root))) continue;
            choices.Add(new FolderChoice(root, Text(r["label"]) ?? Leaf(root), false));
        }
        return choices;
    }

    // A project's folder to offer: its primary_path, else the folder marked primary, else its first folder.
    private static string? PrimaryPath(JsonObject project)
    {
        if (Text(project["primary_path"]) is { } primary) return primary;
        var folders = (project["folders"] as JsonArray ?? []).OfType<JsonObject>().ToList();
        return Text((folders.FirstOrDefault(f => Bool(f["is_primary"])) ?? folders.FirstOrDefault())?["path"]);
    }

    private static string Key(string path) => path.Trim().TrimEnd('/', '\\');

    private static string Leaf(string path) => Key(path) is var t && t.LastIndexOfAny(['/', '\\']) is var i and >= 0 && i < t.Length - 1 ? t[(i + 1)..] : path;

    private static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) && s.Trim() is { Length: > 0 } t ? t : null;

    private static bool Bool(JsonNode? node) => node is JsonValue v && v.TryGetValue<bool>(out var b) && b;
}
