namespace Mercury.App;

/// <summary>Where the app's icon files sit next to the executable (copied there by the project).</summary>
public static class AppIcon
{
    /// <summary>The 512 px icon: the Dock icon on macOS, the window and taskbar icon on Windows and Linux.</summary>
    public static string Png => Path.Combine(AppContext.BaseDirectory, "Assets", "icon-512.png");
}
