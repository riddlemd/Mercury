using Riftway;

namespace Mercury.App;

/// <summary>
/// Windows and Linux: Mercury hides the title bar (the Mac look), which takes the minimize, maximize and close buttons with it, so
/// Riftway draws them over the page's top-right corner, as tall as the tab bar. They sit on the page's own background and their
/// symbols follow the light or dark theme. The page leaves that corner free (<c>caption-buttons</c> in app.css). macOS keeps its
/// own traffic lights.
/// </summary>
internal static class WindowCaption
{
    /// <summary>The tab bar's height (<c>.tabbar</c>), so the buttons line up with it.</summary>
    private const int Height = 44;

    /// <summary>Whether this window draws its own buttons (the page reserves their corner).</summary>
    public static bool Drawn => !OperatingSystem.IsMacOS();

    /// <summary>The overlay for a new window; none on macOS or for a headless window, which has no frame.</summary>
    public static TitleBarOverlayOptions? Overlay(bool headless) =>
        Drawn && !headless ? new TitleBarOverlayOptions { Color = "#00000000", SymbolColor = Symbol(), Height = Height } : null;

    /// <summary>Keeps the symbols readable when the system switches between light and dark.</summary>
    public static void FollowTheme(BrowserWindow window, bool headless)
    {
        if (!Drawn || headless) return;
        EventHandler changed = (_, _) => window.SetTitleBarOverlay(new TitleBarOverlayOptions { SymbolColor = Symbol() });
        NativeTheme.Updated += changed;
        window.Closed += (_, _) => NativeTheme.Updated -= changed;
    }

    // theme.css's --foreground for each scheme.
    private static string Symbol() => NativeTheme.ShouldUseDarkColors ? "#e6edf3" : "#1f2328";
}
