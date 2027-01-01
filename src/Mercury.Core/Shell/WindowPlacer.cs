namespace Mercury.Core.Shell;

/// <summary>
/// Turns the saved window state and the displays now attached into the bounds to open with. Follows Hermes
/// desktop's <c>computeWindowOptions</c>: a saved position is trusted when at least <see cref="WindowDefaults.MinVisible"/>
/// of the window overlaps a work area on both axes (the largest overlap wins), then pulled fully inside that work
/// area; otherwise the window is centred on the primary display. Everything is in DIPs.
/// </summary>
public static class WindowPlacer
{
    /// <param name="workAreas">Every display's work area, primary first.</param>
    public static WindowPlacement Resolve(WindowState? saved, IReadOnlyList<WindowRect> workAreas)
    {
        var placed = Normal(saved, workAreas);
        // A window's "maximized" normal bounds can be near-maximized (Riftway on macOS), so a filled window opens over
        // its display's whole work area rather than at that saved size.
        if (saved is null || !(saved.Maximized || saved.FullScreen) || workAreas.Count == 0) return placed with { FullScreen = saved?.FullScreen ?? false };
        var fill = placed.X is { } px && placed.Y is { } py ? BestOverlap(new WindowRect(px, py, placed.Width, placed.Height), workAreas) ?? workAreas[0] : workAreas[0];
        return placed with { FullScreen = saved.FullScreen, Fill = fill };
    }

    private static WindowPlacement Normal(WindowState? saved, IReadOnlyList<WindowRect> workAreas)
    {
        var maximized = saved?.Maximized ?? false;
        var width = Math.Max(WindowDefaults.MinWidth, saved?.Width ?? WindowDefaults.Width);
        var height = Math.Max(WindowDefaults.MinHeight, saved?.Height ?? WindowDefaults.Height);
        if (workAreas.Count == 0) return new WindowPlacement(null, null, width, height, maximized);

        if (saved is { X: { } x, Y: { } y } && BestOverlap(new WindowRect(x, y, width, height), workAreas) is { } area)
        {
            var w = Fit(width, area.Width, WindowDefaults.MinWidth);
            var h = Fit(height, area.Height, WindowDefaults.MinHeight);
            return new WindowPlacement(Within(x, area.X, area.Width, w), Within(y, area.Y, area.Height, h), w, h, maximized);
        }

        var primary = workAreas[0];
        var cw = Fit(width, primary.Width, WindowDefaults.MinWidth);
        var ch = Fit(height, primary.Height, WindowDefaults.MinHeight);
        return new WindowPlacement(Math.Max(primary.X, primary.X + (primary.Width - cw) / 2), Math.Max(primary.Y, primary.Y + (primary.Height - ch) / 2), cw, ch, maximized);
    }

    // Never below the minimum even when the work area is smaller: a window too small to use is worse than one that overhangs.
    private static int Fit(int size, int available, int min) => Math.Max(min, Math.Min(size, available));

    private static int Within(int pos, int start, int span, int size) => Math.Clamp(pos, start, Math.Max(start, start + span - size));

    private static WindowRect? BestOverlap(WindowRect r, IReadOnlyList<WindowRect> areas)
    {
        WindowRect? best = null;
        long bestArea = 0;
        foreach (var a in areas)
        {
            var ox = Math.Min((long)r.X + r.Width, (long)a.X + a.Width) - Math.Max(r.X, a.X);
            var oy = Math.Min((long)r.Y + r.Height, (long)a.Y + a.Height) - Math.Max(r.Y, a.Y);
            if (ox < WindowDefaults.MinVisible || oy < WindowDefaults.MinVisible) continue;
            if (ox * oy > bestArea) { best = a; bestArea = ox * oy; }
        }
        return best;
    }
}
