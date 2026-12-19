using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Riftway;

namespace Mercury.App;

/// <summary>
/// <c>--capture</c>: waits until the active tab's transcript has painted (or the empty state settles), optionally
/// runs a script in the page (<c>--capture-js</c>: scroll, open a tool card), then writes the window as a PNG.
/// </summary>
internal static class Capture
{
    public static async Task<int> RunAsync(BrowserWindow window, string path, string? script, IServiceProvider? services = null)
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
        // A script may hold steps split by a line "@@drop-gateway@@": between them the run closes its own gateway socket
        // (nothing of the gateway process is touched) and waits for the app to reconnect, printing what it saw.
        var steps = (script ?? "").Split("@@drop-gateway@@");
        using var watching = new CancellationTokenSource();
        if (services is not null && Environment.GetEnvironmentVariable("MERCURY_CAPTURE_SUBAGENTS") == "1")
            _ = WatchSubagentsAsync(services.GetRequiredService<Mercury.Core.Chat.ChatHub>(), services.GetRequiredService<Mercury.Core.Tabs.TabStore>(), watching.Token);
        for (var n = 0; n < steps.Length; n++)
        {
            var step = steps[n];
            if (n > 0 && services is not null) await DropGatewayAsync(services).ConfigureAwait(false);
            // A step's first line "@@size W H@@" resizes the window first (a narrow-width picture).
            if (step.TrimStart().StartsWith("@@size ", StringComparison.Ordinal))
            {
                var line = step.TrimStart();
                var end = line.IndexOf("@@", 2, StringComparison.Ordinal);
                var dims = line[7..end].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                window.SetSize(int.Parse(dims[0]), int.Parse(dims[1]));
                step = line[(end + 2)..];
                await Task.Delay(500).ConfigureAwait(false);
            }
            if (string.IsNullOrWhiteSpace(step)) continue;
            // A script's result is printed, so a headless run can read the page without a picture.
            var answer = await page.ExecuteJavaScriptAsync(step).ConfigureAwait(false);
            if (answer is JsonValue av && av.TryGetValue<string>(out var said)) Console.WriteLine($"CAPTURE-JS {said}");
            else if (answer is not null) Console.WriteLine($"CAPTURE-JS {answer.ToJsonString()}");
        }
        watching.Cancel();
        // Let the panel's rows, fonts and the last render settle into a frame.
        await Task.Delay(800).ConfigureAwait(false);
        var image = await window.CapturePageAsync().ConfigureAwait(false);
        var png = image.ToPng(2.0);
        if (png.Length == 0) png = image.ToPng();
        await File.WriteAllBytesAsync(path, png).ConfigureAwait(false);
        Console.WriteLine($"CAPTURE {state} {png.Length} bytes -> {path}");
        return png.Length > 0 && state is "ready" or "empty" ? 0 : 1;
    }

    // MERCURY_CAPTURE_SUBAGENTS=1: prints the active chat's subagent rows (as the tracker holds them) each time they change.
    internal static async Task WatchSubagentsAsync(Mercury.Core.Chat.ChatHub hub, Mercury.Core.Tabs.TabStore tabs, CancellationToken stop)
    {
        var last = "";
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (!stop.IsCancellationRequested)
        {
            if (tabs.ActiveId is { } id && hub.Get(id) is { } session)
            {
                var rows = session.Subagents.Select(s => new JsonObject
                {
                    ["id"] = s.Id, ["status"] = s.Status.ToString().ToLowerInvariant(), ["delegation"] = s.DelegationId, ["lines"] = s.Lines.Count, ["last"] = s.LastLine,
                });
                var json = new JsonObject { ["rows"] = new JsonArray([.. rows]) }.ToJsonString();
                if (json != last)
                {
                    last = json;
                    Console.WriteLine($"SNAP {clock.Elapsed.TotalSeconds:F1}s {json}");
                }
            }
            try { await Task.Delay(150, stop).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
        }
    }

    private static async Task DropGatewayAsync(IServiceProvider services)
    {
        var gateway = services.GetRequiredService<Mercury.Core.Gateway.GatewayService>();
        var hub = services.GetRequiredService<Mercury.Core.Chat.ChatHub>();
        var tabs = services.GetRequiredService<Mercury.Core.Tabs.TabStore>();
        var session = tabs.ActiveId is { } id ? hub.Get(id) : null;
        var before = gateway.Channel;
        var subscription = session?.SubscriptionId;
        var states = new List<string> { gateway.State.ToString() };
        void Note() { lock (states) if (states[^1] != gateway.State.ToString()) states.Add(gateway.State.ToString()); }
        gateway.Changed += Note;
        Console.WriteLine($"DROP before: state={gateway.State} messages={session?.Messages.Count} subscription={subscription}");
        if (before is not null) await before.DisposeAsync().ConfigureAwait(false);
        for (var i = 0; i < 300 && !(gateway.State == Mercury.Core.Gateway.GatewayState.Connected && !ReferenceEquals(gateway.Channel, before)); i++)
            await Task.Delay(100).ConfigureAwait(false);
        for (var i = 0; i < 300 && session is not null && (session.SubscriptionId == subscription || session.State != Mercury.Core.Chat.ChatLoadState.Ready); i++)
            await Task.Delay(100).ConfigureAwait(false);
        gateway.Changed -= Note;
        string[] seen;
        lock (states) seen = [.. states];
        Console.WriteLine($"DROP states={string.Join(">", seen)} newChannel={!ReferenceEquals(gateway.Channel, before)}");
        if (session is null) return;
        await session.RefreshBusyModeAsync().ConfigureAwait(false);
        Console.WriteLine($"DROP after: state={gateway.State} chat={session.State} messages={session.Messages.Count} subscription={session.SubscriptionId} resumed={session.SubscriptionId != subscription} note={session.ConnectionNote ?? "none"} busyMode={session.BusyMode}");
    }
}
