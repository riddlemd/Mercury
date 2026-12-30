namespace Mercury.App;

/// <summary>The folder a menu is open for: its machine and its id (the name is only shown).</summary>
public sealed record FolderTarget(string HostId, string HostLabel, string FolderId, string Name);
