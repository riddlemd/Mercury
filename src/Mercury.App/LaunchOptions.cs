using Mercury.Core.Gateway;
using Mercury.Core.Tabs;

namespace Mercury.App;

/// <summary>
/// Command-line options. A remote token comes from the environment only: argv is visible to every local user.
/// <c>--headless</c> renders offscreen (no window, no focus taken); with <c>--open profile:session</c> and
/// <c>--capture file.png</c> it opens that chat, writes a picture of the window once the transcript painted, and quits.
/// A remote's chat opens as <c>--open gateway/profile:session</c>; <c>--remotes</c> connects the registered remotes in such a run.
/// <c>--window-probe &lt;open|maximize|set:X,Y,W,H&gt;</c> opens a real (visible) window on a throwaway data folder, does that, prints its bounds and quits; see <c>WindowProbe</c>.
/// <c>--data-dir path</c> overrides where tabs.json, layout.json, and gateway-endpoints.json are stored
/// (default: ~/Library/Application Support/Mercury); for headless runs, defaults to a fresh temp folder instead.
/// </summary>
internal sealed record LaunchOptions(
    GatewayTarget Target, bool SelfCheck, bool ExpectGateway, bool Headless,
    IReadOnlyList<SessionRef> Open, string? Capture, string? CaptureScript, string? DataDir = null, 
    bool LiveTurn = false, bool LiveApproval = false, bool Remotes = false, bool UseRealData = false, bool AutoDataDir = false, string? WindowProbe = null)
{
    /// <summary>Runs that must not read or change the user's saved tabs and layout.</summary>
    public bool Ephemeral => SelfCheck || Headless || WindowProbe is not null;

    /// <summary>Whether this run reads and writes the saved window position: a headless or self-check run would clobber the user's real one.</summary>
    public bool SavesWindowState => !SelfCheck && !Headless;

    public static LaunchOptions Parse(string[] args)
    {
        string? Value(string name) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        IEnumerable<string> Values(string name) => args.Select((a, i) => (a, i)).Where(p => p.a == name && p.i + 1 < args.Length).Select(p => args[p.i + 1]);

        GatewayTarget target = Value("--gateway-url") is { } url
            ? new GatewayTarget.Remote(new Uri(url), Environment.GetEnvironmentVariable("MERCURY_GATEWAY_TOKEN")
                ?? throw new ArgumentException("--gateway-url needs MERCURY_GATEWAY_TOKEN set to the server's session token"))
            : new GatewayTarget.Local(Value("--profile"));
        var open = Values("--open")
            .Select(v => v.Split(':', 2))
            .Where(p => p.Length == 2 && p[0].Length > 0 && p[1].Length > 0)
            .Select(p => p[0].Split('/', 2) is [var gw, var profile] ? new SessionRef(profile, p[1], gw) : new SessionRef(p[0], p[1]))
            .ToList();
        var selfCheck = args.Contains("--self-check");
        var headless = args.Contains("--headless");
        var useRealData = args.Contains("--use-real-data");
        string? dataDir = Value("--data-dir");
        var autoDir = false;
        // Headless runs without --data-dir default to a temp folder for isolation, unless --use-real-data is passed
        var windowProbe = Value("--window-probe");
        if ((selfCheck || headless || windowProbe is not null) && dataDir is null && !useRealData)
        {
            dataDir = Path.Combine(Path.GetTempPath(), $"mercury-ephemeral-{Environment.ProcessId}");
            autoDir = true;
        }
        return new LaunchOptions(target, selfCheck, args.Contains("--expect-gateway"), headless,
            open, Value("--capture"), Value("--capture-js"), dataDir, 
            args.Contains("--live-turn"), args.Contains("--live-approval"),
            args.Contains("--remotes"), useRealData, autoDir, windowProbe);
    }
}
