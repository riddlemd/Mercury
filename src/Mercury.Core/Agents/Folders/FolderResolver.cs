namespace Mercury.Core.Agents.Folders;

/// <summary>A folder with the shown agents that are in it, in member order.</summary>
public sealed record FolderRow(AgentFolder Folder, IReadOnlyList<string> Profiles);

/// <summary>What the chats panel draws for a machine: its folders (with their agents) and the agents in none.</summary>
public sealed record FolderLayout(IReadOnlyList<FolderRow> Folders, IReadOnlyList<string> Loose)
{
    public static FolderLayout None(IReadOnlyList<string> agents) => new([], agents);
}

public static class FolderResolver
{
    /// <summary>Matches each folder's members to the agents on the machine: by permanent id first, else by profile name, so a renamed
    /// agent stays put. A member with no agent is hidden (it stays in the file, and shows again if the agent does); an agent in two
    /// folders shows in the first. Agents in none are <see cref="FolderLayout.Loose"/>, in the order given.</summary>
    public static FolderLayout Resolve(IReadOnlyList<AgentFolder> folders, IReadOnlyList<(string Profile, string? Id)> agents)
    {
        var taken = new HashSet<string>(StringComparer.Ordinal);
        var rows = new List<FolderRow>();
        foreach (var folder in folders)
        {
            var profiles = new List<string>();
            foreach (var member in folder.Members)
            {
                var hit = agents.Where(a => !taken.Contains(a.Profile)).Cast<(string Profile, string? Id)?>()
                    .FirstOrDefault(a => a!.Value.Id is { Length: > 0 } id && string.Equals(id, member, StringComparison.OrdinalIgnoreCase))
                    ?? agents.Where(a => !taken.Contains(a.Profile)).Cast<(string Profile, string? Id)?>().FirstOrDefault(a => a!.Value.Profile == member);
                if (hit is not { } found) continue;
                taken.Add(found.Profile);
                profiles.Add(found.Profile);
            }
            rows.Add(new FolderRow(folder, profiles));
        }
        return new FolderLayout(rows, [.. agents.Select(a => a.Profile).Where(p => !taken.Contains(p))]);
    }
}
