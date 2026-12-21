namespace Mercury.Core.Groups;

/// <summary>One group of the group store as the rest of the app reads it: its group, or why it can't be read. <see cref="Name"/> is the
/// group's name, else its key. <see cref="Path"/> is empty: a store group has no file on this Mac.</summary>
public sealed record GroupEntry(string Key, string Path, string Name, GroupFile? Group, string? Error);
