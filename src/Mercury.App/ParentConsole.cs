using System.Runtime.InteropServices;

namespace Mercury.App;

/// <summary>
/// A Windows build is a GUI executable so no console window opens beside Mercury, which also leaves it deaf to the terminal it
/// was started from. Attaching keeps a self-check or capture run printing there (the terminal no longer waits for it, though);
/// output already redirected to a file or pipe is left as it is.
/// </summary>
internal static class ParentConsole
{
    private const int AttachParentProcess = -1;
    private const int StdOutputHandle = -11;

    // Must run before anything touches Console: .NET caches the standard handles on first use.
    internal static void TryAttach()
    {
        if (!OperatingSystem.IsWindows() || GetStdHandle(StdOutputHandle) != 0) return;
        // Fails harmlessly when there is no parent console (a double-click, a shortcut).
        AttachConsole(AttachParentProcess);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(int processId);

    [DllImport("kernel32.dll")]
    private static extern nint GetStdHandle(int handle);
}
