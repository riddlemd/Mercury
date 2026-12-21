namespace Mercury.Core.Groups;

/// <summary>
/// Reads the group files a person picked for Settings › Collab Groups › Import group file…: one <c>(Key, Text)</c> per file,
/// the key being the file's name without its extension (a slug; made unique when two picks share a name). A file that
/// can't be read comes back with empty text, so the import plan lists it as "can't be read" instead of dropping it.
/// Read only: the picked files are never changed.
/// </summary>
public static class GroupFileImport
{
    public static async Task<IReadOnlyList<(string Key, string Text)>> ReadAsync(IEnumerable<string> paths, CancellationToken ct = default)
    {
        var items = new List<(string, string)>();
        var taken = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in paths)
        {
            var key = GroupMembership.Slug(Path.GetFileNameWithoutExtension(path));
            if (key.Length == 0) key = "group";
            var unique = key;
            for (var n = 2; !taken.Add(unique); n++) unique = $"{key}-{n}";
            string text;
            try { text = await File.ReadAllTextAsync(path, ct).ConfigureAwait(false); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { text = ""; }
            items.Add((unique, text));
        }
        return items;
    }
}
