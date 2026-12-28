namespace Mercury.Core.Gateway;

/// <summary>Where Hermes keeps its home when <c>HERMES_HOME</c> doesn't say, matching Hermes's own default.</summary>
public static class HermesHome
{
    public static string Default => For(OperatingSystem.IsWindows(), Environment.GetEnvironmentVariable,
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

    /// <summary>
    /// Windows: <c>%LOCALAPPDATA%\hermes</c> (falling back to <c>~\AppData\Local</c>), else <c>~/.hermes</c>; both take
    /// <c>HERMES_DATA_DIR_SUFFIX</c>. Mirrors <c>hermes_constants._platform_default_hermes_home</c>.
    /// </summary>
    internal static string For(bool windows, Func<string, string?> env, string userHome)
    {
        var suffix = env("HERMES_DATA_DIR_SUFFIX") ?? "";
        if (!windows) return Path.Combine(userHome, ".hermes" + suffix);
        var local = env("LOCALAPPDATA")?.Trim();
        var root = local is { Length: > 0 } ? local : Path.Combine(userHome, "AppData", "Local");
        return Path.Combine(root, "hermes" + suffix);
    }
}
