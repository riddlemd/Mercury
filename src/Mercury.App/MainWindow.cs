using Mercury.Core;
using Riftway;
using Riftway.Blazor;

namespace Mercury.App;

/// <summary>Opens the main window; every window shares the app's services.</summary>
public sealed class MainWindow(IServiceProvider services)
{
    public BrowserWindow Open(bool headless = false)
    {
        var window = new BrowserWindow(new BrowserWindowOptions
        {
            Width = 1400, Height = 900, MinWidth = 720, MinHeight = 480, Title = AppInfo.Name,
            Icon = AppIcon.Png,
            TitleBarStyle = TitleBarStyle.HiddenInset,
            // Windows and Linux: no menu bar strip across the top (it can't drag the window); Alt shows it.
            AutoHideMenuBar = true,
            TitleBarOverlay = WindowCaption.Overlay(headless),
            // The page's own background, so a resize never flashes white.
            BackgroundColor = "#0d1117",
            Show = !headless,
            // Headless paints offscreen at retina scale, so captures are as crisp as the real window.
            WebPreferences = headless ? new WebPreferences { Offscreen = new OffscreenOptions { DeviceScaleFactor = 2 } } : new WebPreferences(),
        });
        WindowCaption.FollowTheme(window, headless);
        window.LoadBlazor<App>(services);
        // A headless run must not pop a real menu onto the screen; the self-check builds the menu itself.
        if (!headless) EditContextMenu.Install(window);
        return window;
    }
}
