using Mercury.Core.Gateway;
using Mercury.Core.Tabs;

namespace Mercury.App;

/// <summary>
/// Command-line options. A remote token comes from the environment only: argv is visible to every local user.
/// <c>--headless</c> renders offscreen (no window, no focus taken); with <c>--open profile:session</c> and
/// <c>--capture file.png</c> it opens that chat, writes a picture of the window once the transcript painted, and quits.
/// A remote's chat opens as <c>--open gateway/profile:session</c>; <c>--remotes</c> connects the registered remotes in such a run.
/// </summary>
internal sealed record LaunchOptions(
    GatewayTarget Target, bool SelfCheck, bool ExpectGateway, bool Headless,
    IReadOnlyList<SessionRef> Open, string? Capture, string? CaptureScript, bool LiveTurn = false, bool LiveApproval = false,
    bool Remotes = false)
{
    /// <summary>Runs that must not read or change the user's saved tabs and layout.</summary>
    public bool Ephemeral => SelfCheck || Headless;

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
        return new LaunchOptions(target, args.Contains("--self-check"), args.Contains("--expect-gateway"), args.Contains("--headless"),
            open, Value("--capture"), Value("--capture-js"), args.Contains("--live-turn"), args.Contains("--live-approval"),
            args.Contains("--remotes"));
    }
}
