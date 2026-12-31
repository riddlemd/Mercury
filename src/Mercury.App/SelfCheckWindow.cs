using Mercury.Core.Shell;
using Riftway;

namespace Mercury.App;

/// <summary>
/// The self-check's window-state step: a headless run keeps its fixed size and leaves every saved window position alone.
/// It plants a marker file in the run's own data folder, moves, resizes and maximizes the window past the 500 ms save
/// delay, then checks that file and the user's real saved position (if any) are byte-for-byte as before.
/// </summary>
internal static class SelfCheckWindow
{
    public static async Task<bool> RunAsync(BrowserWindow window, string? dataDir)
    {
        var ok = true;
        void Check(bool pass, string name) { ok &= pass; Console.WriteLine($"{(pass ? "PASS" : "FAIL")} {name}"); }

        var startedAt = window.GetNormalBounds();
        Check(startedAt.Width == WindowDefaults.Width && startedAt.Height == WindowDefaults.Height,
            $"a headless window opens at the fixed {WindowDefaults.Width}x{WindowDefaults.Height} ({startedAt.Width}x{startedAt.Height})");

        var real = WindowStateStore.FileIn(Path.GetDirectoryName(Mercury.Core.Shell.ShellLayoutStore.DefaultPath)!);
        var realBefore = File.Exists(real) ? await File.ReadAllBytesAsync(real).ConfigureAwait(false) : null;
        var marker = dataDir is null ? null : WindowStateStore.FileIn(dataDir);
        const string Planted = "{\"x\":7,\"y\":8,\"width\":901,\"height\":601,\"maximized\":false}";
        if (marker is not null)
        {
            Directory.CreateDirectory(dataDir!);
            await File.WriteAllTextAsync(marker, Planted).ConfigureAwait(false);
        }

        window.SetBounds(new Rectangle(50, 60, 900, 600));
        await Task.Delay(1200).ConfigureAwait(false);
        window.Maximize();
        await Task.Delay(1200).ConfigureAwait(false);
        window.Unmaximize();
        window.SetBounds(startedAt);
        await Task.Delay(1200).ConfigureAwait(false);

        var realAfter = File.Exists(real) ? await File.ReadAllBytesAsync(real).ConfigureAwait(false) : null;
        Check(realBefore is null ? realAfter is null : realAfter is not null && realBefore.SequenceEqual(realAfter),
            "moving, resizing and maximizing a headless window leaves the saved window position untouched");
        if (marker is not null)
            Check(await File.ReadAllTextAsync(marker).ConfigureAwait(false) == Planted, "a headless run never writes window-state.json in its own data folder either");
        return ok;
    }
}
