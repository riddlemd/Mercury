namespace Mercury.Core;

/// <summary>
/// Resolves the data folder for Mercury: tabs.json, layout.json, gateway-endpoints.json.
/// Resolution order: --data-dir argument, MERCURY_DATA_DIR environment variable, then
/// ~/Library/Application Support/Mercury (the default).
/// </summary>
public static class AppPaths
{
    /// <summary>The default data folder: ~/Library/Application Support/Mercury on macOS.</summary>
    public static string DefaultDataFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppInfo.Name);

    /// <summary>Resolves the data folder from the given argument, environment, or default.</summary>
    /// <param name="dataArgument">The --data-dir argument value, or null if not provided.</param>
    /// <returns>The absolute path to the data folder.</returns>
    public static string ResolveDataFolder(string? dataArgument)
    {
        if (!string.IsNullOrEmpty(dataArgument))
            return Path.GetFullPath(dataArgument);

        var envVar = Environment.GetEnvironmentVariable("MERCURY_DATA_DIR");
        if (!string.IsNullOrEmpty(envVar))
            return Path.GetFullPath(envVar);

        return DefaultDataFolder;
    }

    /// <summary>Resolves the absolute path to tabs.json in the data folder.</summary>
    public static string TabsPath(string? dataArgument) =>
        Path.Combine(ResolveDataFolder(dataArgument), "tabs.json");

    /// <summary>Resolves the absolute path to layout.json in the data folder.</summary>
    public static string LayoutPath(string? dataArgument) =>
        Path.Combine(ResolveDataFolder(dataArgument), "layout.json");

    /// <summary>Resolves the absolute path to gateway-endpoints.json in the data folder.</summary>
    public static string EndpointCachePath(string? dataArgument) =>
        Path.Combine(ResolveDataFolder(dataArgument), "gateway-endpoints.json");

    /// <summary>Resolves the absolute path to agent-folders-cache.json (each machine's last folders read, for the first paint).</summary>
    public static string AgentFoldersCachePath(string? dataArgument) =>
        Path.Combine(ResolveDataFolder(dataArgument), "agent-folders-cache.json");

    /// <summary>Resolves the absolute path to chat-folders-cache.json (each machine's last chat folders read, for the first paint).</summary>
    public static string ChatFoldersCachePath(string? dataArgument) =>
        Path.Combine(ResolveDataFolder(dataArgument), "chat-folders-cache.json");

    /// <summary>
    /// Gives a throwaway data folder the one thing a headless run would otherwise rebuild slowly: the cached gateway
    /// endpoint (it holds no credential). Without it every run pays <c>gateway ensure</c> (seconds), so chats bind late
    /// and checks that assume a connected session race it. A copy only: the source is read, never written, and an
    /// existing file in <paramref name="targetFolder"/> is kept. Returns whether a file was copied.
    /// </summary>
    public static bool SeedEndpointCache(string targetFolder, string? sourceFolder = null)
    {
        var from = Path.Combine(sourceFolder ?? DefaultDataFolder, "gateway-endpoints.json");
        var to = Path.Combine(targetFolder, "gateway-endpoints.json");
        try
        {
            if (!File.Exists(from)) return false;
            Directory.CreateDirectory(targetFolder);
            File.Copy(from, to); // No overwrite: an existing target throws IOException and stays as it is.
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; } // Only costs speed.
    }
}
