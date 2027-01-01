using Mercury.Core;
using Mercury.Core.Shell;
using Microsoft.Extensions.DependencyInjection;
using Riftway;
using Riftway.Blazor;

namespace Mercury.App;

/// <summary>Opens the main window; every window shares the app's services.</summary>
public sealed class MainWindow(IServiceProvider services)
{
    public BrowserWindow Open(bool headless = false)
    {
        // A headless run keeps the fixed size and never reads the saved one: captures must not depend on where the user left the window.
        var place = headless
            ? new WindowPlacement(null, null, WindowDefaults.Width, WindowDefaults.Height, false)
            : WindowPlacer.Resolve(services.GetRequiredService<WindowStateStore>().Load(), WorkAreas());
        var window = new BrowserWindow(new BrowserWindowOptions
        {
            // A filled window (maximized or full screen) opens over its display's work area, so it never shows short first.
            Width = place.Fill?.Width ?? place.Width, Height = place.Fill?.Height ?? place.Height, X = place.Fill?.X ?? place.X, Y = place.Fill?.Y ?? place.Y,
            MinWidth = WindowDefaults.MinWidth, MinHeight = WindowDefaults.MinHeight, Title = AppInfo.Name,
            Icon = AppIcon.Png,
            TitleBarStyle = TitleBarStyle.HiddenInset,
            // Windows and Linux: no menu bar strip across the top (it can't drag the window); Alt shows it.
            AutoHideMenuBar = true,
            TitleBarOverlay = WindowCaption.Overlay(headless),
            // The page's own background, so a resize never flashes white.
            BackgroundColor = "#0d1117",
            // Shown below once maximized, so a restored window never appears at the default size and jumps.
            Show = false,
            // Headless paints offscreen at retina scale, so captures are as crisp as the real window.
            WebPreferences = headless ? new WebPreferences { Offscreen = new OffscreenOptions { DeviceScaleFactor = 2 } } : new WebPreferences(),
        });
        WindowCaption.FollowTheme(window, headless);
        if (!headless)
        {
            // macOS "maximize" is zoom, which toggles: on a window already sized to its work area it can shrink it instead.
            if (place.Maximized && !OperatingSystem.IsMacOS()) window.Maximize();
            window.Show();
            if (place.FullScreen) window.SetFullScreen(true);
        }
        window.LoadBlazor<App>(services);
        // A headless run must not pop a real menu onto the screen; the self-check builds the menu itself.
        if (!headless) EditContextMenu.Install(window);
        return window;
    }

    /// <summary>Every display's work area in DIPs, primary first (the order <see cref="WindowPlacer"/> expects).</summary>
    private static List<WindowRect> WorkAreas()
    {
        var primary = Screen.GetPrimaryDisplay();
        return [.. new[] { primary }.Concat(Screen.GetAllDisplays().Where(d => d.Id != primary.Id))
            .Select(d => new WindowRect(d.WorkArea.X, d.WorkArea.Y, d.WorkArea.Width, d.WorkArea.Height))];
    }
}
