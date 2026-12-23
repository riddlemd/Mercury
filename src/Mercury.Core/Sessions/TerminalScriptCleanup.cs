namespace Mercury.Core.Sessions;

/// <summary>Removes the "Open in terminal" launcher scripts that earlier launches left behind.</summary>
public static class TerminalScriptCleanup
{
    public const string Pattern = "hermes-*.command";

    /// <summary>Deletes launcher scripts last written before <paramref name="now"/> minus <paramref name="maxAge"/>; returns how many went.</summary>
    public static int PruneOld(string dir, DateTime now, TimeSpan maxAge)
    {
        if (!Directory.Exists(dir)) return 0;
        var removed = 0;
        foreach (var path in Directory.EnumerateFileSystemEntries(dir, Pattern))
        {
            // One stuck entry must not keep the rest of the old scripts around.
            try
            {
                if (File.GetLastWriteTimeUtc(path) >= now - maxAge) continue;
                File.Delete(path);
                removed++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return removed;
    }
}
