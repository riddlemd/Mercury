using System.Text.Json.Nodes;
using Riftway;

namespace Mercury.App;

/// <summary>
/// <c>--capture</c>: waits until the active tab's transcript has painted (or the empty state settles), optionally
/// runs a script in the page (<c>--capture-js</c>: scroll, open a tool card), then writes the window as a PNG.
/// </summary>
internal static class Capture
{
    public static async Task<int> RunAsync(BrowserWindow window, string path, string? script)
    {
        var page = window.WebContents;
        var state = "";
        for (var i = 0; i < 150; i++)
        {
            var result = await page.ExecuteJavaScriptAsync("""
                (() => {
                  const pane = document.querySelector('.tabpane.active');
                  if (!pane) return document.querySelector('#no-tabs') ? 'empty' : '';
                  if (pane.querySelector('.message') || pane.querySelector('.new-chat-hero')) return 'ready';
                  if (pane.querySelector('.empty-state p')?.textContent?.startsWith("Couldn't")) return 'failed';
                  return '';
                })()
                """).ConfigureAwait(false);
            state = result is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
            if (state.Length > 0) break;
            await Task.Delay(100).ConfigureAwait(false);
        }
        if (!string.IsNullOrWhiteSpace(script))
        {
            // A script's result is printed, so a headless run can read the page without a picture.
            var answer = await page.ExecuteJavaScriptAsync(script).ConfigureAwait(false);
            if (answer is JsonValue av && av.TryGetValue<string>(out var said)) Console.WriteLine($"CAPTURE-JS {said}");
            else if (answer is not null) Console.WriteLine($"CAPTURE-JS {answer.ToJsonString()}");
        }
        // Let the panel's rows, fonts and the last render settle into a frame.
        await Task.Delay(800).ConfigureAwait(false);
        var image = await window.CapturePageAsync().ConfigureAwait(false);
        var png = image.ToPng(2.0);
        if (png.Length == 0) png = image.ToPng();
        await File.WriteAllBytesAsync(path, png).ConfigureAwait(false);
        Console.WriteLine($"CAPTURE {state} {png.Length} bytes -> {path}");
        return png.Length > 0 && state is "ready" or "empty" ? 0 : 1;
    }
}
