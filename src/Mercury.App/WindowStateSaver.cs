using Mercury.Core.Shell;
using Riftway;

namespace Mercury.App;

/// <summary>
/// Saves the main window's position and size as it changes. Moves and resizes arrive in bursts mid-drag, so they save
/// once, a moment after the last one; closing or quitting saves at once, so a quit right after a drag still keeps it.
/// </summary>
internal static class WindowStateSaver
{
    private static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(500);

    public static void Attach(BrowserWindow window, RiftwayApp app, WindowStateStore store)
    {
        var save = new TrailingDebounce(Delay, () => Save(window, store), (delay, fire) => TrailingDebounce.ThreadTimer(delay, fire));
        void Poke(object? _, EventArgs __) => save.Poke();
        window.Moved += Poke;
        window.Resized += Poke;
        window.Maximized += Poke;
        window.Unmaximized += Poke;
        window.EnteredFullScreen += Poke;
        window.LeftFullScreen += Poke;
        // Quitting from the menu closes the windows afterwards; closing the window itself may not quit. Either path flushes.
        app.BeforeQuit += (_, _) => save.Flush();
        window.Closing += (_, _) => save.Flush();
        window.Closed += (_, _) => save.Dispose();
    }

    private static void Save(BrowserWindow window, WindowStateStore store)
    {
        if (window.IsDestroyed) return;
        var b = window.GetNormalBounds();
        // Full screen is not restored on launch, but its restore-down bounds are still the ones worth keeping.
        if (WindowCapture.From(new WindowRect(b.X, b.Y, b.Width, b.Height), window.IsMaximized, window.IsMinimized) is { } state) store.Save(state);
    }
}
