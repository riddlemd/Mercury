namespace Mercury.Core.Shell;

/// <summary>A rectangle in screen DIPs (device-independent pixels: points on macOS, the same unit Riftway reports for window bounds and display work areas).</summary>
public readonly record struct WindowRect(int X, int Y, int Width, int Height);

/// <summary>
/// What the main window remembers between launches: its normal (restored) bounds, and whether it was maximized or
/// full screen. The person asked for full screen to come back as they left it, unlike Hermes desktop.
/// </summary>
public sealed record WindowState(int? X, int? Y, int Width, int Height, bool Maximized, bool FullScreen = false);

/// <summary>Where and how big to open the window, in DIPs. A null position means "centre it" (no display known to centre on).
/// <paramref name="Fill"/> is the work area a maximized or full-screen window opens over.</summary>
public sealed record WindowPlacement(int? X, int? Y, int Width, int Height, bool Maximized, bool FullScreen = false, WindowRect? Fill = null);

public static class WindowDefaults
{
    public const int Width = 1400;
    public const int Height = 900;
    public const int MinWidth = 720;
    public const int MinHeight = 480;

    /// <summary>How much of the window must sit over a work area on each axis before a saved position is trusted, so the title bar stays grabbable (Hermes desktop's <c>MIN_VISIBLE</c>).</summary>
    public const int MinVisible = 48;
}

public static class WindowCapture
{
    /// <summary>
    /// The state to save from a live window's normal bounds. A minimized window saves nothing (its bounds are a
    /// parking spot, and it should reopen as it was last seen), and neither does one with no size yet.
    /// </summary>
    public static WindowState? From(WindowRect normalBounds, bool maximized, bool minimized, bool fullScreen = false) =>
        minimized || normalBounds.Width <= 0 || normalBounds.Height <= 0
            ? null
            : new WindowState(normalBounds.X, normalBounds.Y, normalBounds.Width, normalBounds.Height, maximized, fullScreen);
}
