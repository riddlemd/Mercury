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
            TitleBarStyle = TitleBarStyle.HiddenInset,
            // The page's own background, so a resize never flashes white.
            BackgroundColor = "#0d1117",
            Show = !headless,
            // Headless paints offscreen at retina scale, so captures are as crisp as the real window.
            WebPreferences = headless ? new WebPreferences { Offscreen = new OffscreenOptions { DeviceScaleFactor = 2 } } : new WebPreferences(),
        });
        window.LoadBlazor<App>(services);
        return window;
    }
}
