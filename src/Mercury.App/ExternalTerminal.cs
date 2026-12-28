using System.Diagnostics;
using Mercury.Core.Gateway;
using Mercury.Core.Sessions;

namespace Mercury.App;

/// <summary>Opens a chat in Hermes's terminal UI in the user's terminal app (macOS opens a .command file in it).</summary>
public static class ExternalTerminal
{
    public static async Task OpenAsync(string profile, string sessionId)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException("Open in terminal is macOS-only for now");
        var hermes = HermesCli.Locate() ?? throw new InvalidOperationException("Hermes is not installed: no 'hermes' launcher found");
        var script = TerminalScript.Build(hermes, profile, sessionId) ?? throw new ArgumentException("This chat's id can't be passed to a terminal");
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Mercury", "open-in-terminal");
        Directory.CreateDirectory(dir);
        // The terminal reads a script within seconds of its launch; older ones are leftovers.
        TerminalScriptCleanup.PruneOld(dir, DateTime.UtcNow, TimeSpan.FromHours(1));
        // One script per launch, owner-only: the terminal runs it, so no other user may write it.
        var path = Path.Combine(dir, $"hermes-{Guid.NewGuid():N}.command");
        await File.WriteAllTextAsync(path, script).ConfigureAwait(false);
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using var open = Process.Start(new ProcessStartInfo("/usr/bin/open", [path]) { UseShellExecute = false })
            ?? throw new InvalidOperationException("Couldn't start the terminal");
        await open.WaitForExitAsync().ConfigureAwait(false);
        if (open.ExitCode != 0) throw new InvalidOperationException($"The terminal didn't open (exit {open.ExitCode})");
    }
}
