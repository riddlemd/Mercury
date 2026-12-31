namespace Mercury.App;

/// <summary>The folder a menu is open for: its machine and its id (the name is only shown). A chat folder also names its agent; an agent
/// folder has none.</summary>
public sealed record FolderTarget(string HostId, string HostLabel, string FolderId, string Name, string? Profile = null)
{
    public bool IsChatFolder => Profile is not null;
}
