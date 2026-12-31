using Riftway;

namespace Mercury.App;

/// <summary>
/// <c>--window-probe &lt;action&gt; --data-dir &lt;folder&gt;</c>: a real, visible window on a throwaway data folder (it runs beside
/// the user's Mercury and never touches their saved window). It prints the bounds it opened with, does one action
/// (<c>open</c>, <c>maximize</c>, or <c>set:X,Y,W,H</c>), prints again and quits with no pause, so the quit-right-after-a-drag
/// save is what the next launch shows. Run it twice on the same folder to see a restore.
/// </summary>
internal static class WindowProbe
{
    public static async Task RunAsync(BrowserWindow window, RiftwayApp app, string action)
    {
        try
        {
            await Task.Delay(1500).ConfigureAwait(false);
            Print("opened", window);
            if (action == "maximize") window.Maximize();
            else if (action.StartsWith("set:", StringComparison.Ordinal) && action[4..].Split(',').Select(int.Parse).ToArray() is [var x, var y, var w, var h])
                window.SetBounds(new Rectangle(x, y, w, h));
            // The state change lands on the UI thread; a short settle lets the print show it, the quit follows straight after.
            await Task.Delay(action == "maximize" ? 1500 : 150).ConfigureAwait(false);
            Print("before-quit", window);
        }
        finally
        {
            app.Quit();
        }
    }

    private static void Print(string label, BrowserWindow w)
    {
        var b = w.GetBounds();
        var n = w.GetNormalBounds();
        Console.WriteLine($"PROBE {label} bounds={b.X},{b.Y},{b.Width},{b.Height} normal={n.X},{n.Y},{n.Width},{n.Height} maximized={w.IsMaximized} fullscreen={w.IsFullScreen} visible={w.IsVisible}");
    }
}
