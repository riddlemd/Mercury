using System.Text.RegularExpressions;
using Mercury.Core.Groups;

namespace Mercury.Core.Peers;

/// <summary>
/// Names and settings of a Hermes peer link (<c>docs/peer-links-protocol.md</c>): the peer's name as <c>hermes peer</c> and
/// <c>message_agent</c> read it, the <c>.env</c> variable holding its key, and the api_server's own listener settings.
/// </summary>
public static partial class PeerNames
{
    public const string ServerKey = "API_SERVER_KEY";
    public const string ServerHost = "API_SERVER_HOST";
    public const string ServerPort = "API_SERVER_PORT";

    /// <summary>The api_server's port when nothing sets another (<c>gateway/platforms/api_server.py</c> DEFAULT_PORT).</summary>
    public const int DefaultPort = 8642;

    /// <summary>The profile whose config and <c>.env</c> hold every bot's peer links on a machine.</summary>
    public const string RootProfile = "default";

    /// <summary>What Mercury writes as a peer's <c>note</c>.</summary>
    public const string Note = "Linked by Mercury";

    [GeneratedRegex("^[a-z0-9][a-z0-9_-]{0,63}$")]
    private static partial Regex ValidName();

    public static bool IsValid(string? name) => name is not null && ValidName().IsMatch(name);

    /// <summary>The peer part of a <c>reach</c> target (<c>laptop/scribe</c> → <c>laptop</c>), lower-cased; null when it isn't a valid name.</summary>
    public static string? FromReach(string? reach)
    {
        if (string.IsNullOrWhiteSpace(reach)) return null;
        var peer = reach.Trim().Split('/')[0].Trim().ToLowerInvariant();
        return IsValid(peer) ? peer : null;
    }

    /// <summary>The peer name of the machine these members run on: the first usable <c>reach</c>, else the machine label lower-cased.</summary>
    public static string? For(IEnumerable<GroupMember> members)
    {
        var list = members.ToList();
        if (list.Select(m => FromReach(m.Reach)).FirstOrDefault(n => n is not null) is { } fromReach) return fromReach;
        return list.Select(m => m.Machine.Trim().ToLowerInvariant()).FirstOrDefault(IsValid);
    }

    /// <summary>Is this host an IPv4 address in Tailscale's range, 100.64.0.0/10?</summary>
    public static bool IsTailnet(string? host) =>
        System.Net.IPAddress.TryParse(host?.Trim(), out var ip) && ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
        && ip.GetAddressBytes() is var b && b[0] == 100 && (b[1] & 0xC0) == 64;

    /// <summary>The host of a URL (or a bare host) when it is a tailnet address, else null.</summary>
    public static string? TailnetHost(string? urlOrHost)
    {
        if (string.IsNullOrWhiteSpace(urlOrHost)) return null;
        var t = urlOrHost.Trim();
        var host = Uri.TryCreate(t, UriKind.Absolute, out var uri) && uri.Host.Length > 0 ? uri.Host : t;
        return IsTailnet(host) ? host : null;
    }

    /// <summary><c>HERMES_PEER_&lt;NAME&gt;_KEY</c> (<c>hermes_cli/subcommands/peer.py</c> <c>_peer_key_env</c>).</summary>
    public static string KeyVar(string peer) => $"HERMES_PEER_{peer.ToUpperInvariant().Replace('-', '_')}_KEY";

    /// <summary>The default profile, also addressed by its handle <c>hermes</c>; served by the root key at the base URL.</summary>
    public static bool IsRootProfile(string profile) =>
        profile.Equals(RootProfile, StringComparison.OrdinalIgnoreCase) || profile.Equals("hermes", StringComparison.OrdinalIgnoreCase);

    /// <summary>A URL as compared: trimmed, no trailing slash, scheme and host lower-case.</summary>
    public static string Normalize(string url)
    {
        var t = url.Trim().TrimEnd('/');
        if (!Uri.TryCreate(t, UriKind.Absolute, out var uri)) return t;
        var path = uri.AbsolutePath.TrimEnd('/');
        // Uri already lower-cases the scheme and host.
        return $"{uri.Scheme}://{uri.Authority}{path}";
    }

    /// <summary>How an <c>API_SERVER_HOST</c> value binds the listener.</summary>
    public static ApiBind ClassifyBind(string? host)
    {
        var h = host?.Trim() ?? "";
        if (h.Length == 0) return ApiBind.Unset;
        if (h is "0.0.0.0" or "::" or "[::]") return ApiBind.Any;
        if (h is "127.0.0.1" or "localhost" or "::1" or "[::1]") return ApiBind.Loopback;
        return ApiBind.Specific;
    }

    /// <summary><c>http://host:port</c>, an IPv6 host in brackets.</summary>
    public static string ApiUrl(string host, int port)
    {
        var h = host.Trim();
        if (h.Contains(':') && !h.StartsWith('[')) h = $"[{h}]";
        return $"http://{h}:{port}";
    }
}

/// <summary>How linking opens a machine's API server: on its Tailscale address only (the default), or on every network.</summary>
public enum PeerBindMode { Tailscale, AllNetworks }

/// <summary>The person's peer-link settings: how a machine is opened, and whether a gateway restart needs no extra tick in the confirm.</summary>
public sealed record PeerSettings(PeerBindMode Bind = PeerBindMode.Tailscale, bool RestartAuto = false);

/// <summary>How a machine's api_server listens (<c>API_SERVER_HOST</c>).</summary>
public enum ApiBind
{
    /// <summary>Not set: Hermes binds loopback.</summary>
    Unset,
    Loopback,

    /// <summary>Every interface (<c>0.0.0.0</c>, <c>::</c>).</summary>
    Any,

    /// <summary>One named address: peers use that address.</summary>
    Specific,
}

/// <summary>A machine in a group: its Mercury host id, label, peer name and the member agents it runs.</summary>
public sealed record PeerMachine(string HostId, string Label, string PeerName, IReadOnlyList<string> Profiles, bool IsLocal = false);

/// <summary>One <c>bot_peers</c> entry.</summary>
public sealed record PeerEntry(string Url, string? Note = null);

/// <summary>
/// What Mercury read from a machine about peer links. No secret is held: keys are known by presence only.
/// <paramref name="Address"/> is the URL other machines should use for its api_server (null: unknown);
/// <paramref name="Reachable"/> is whether <c>GET &lt;Address&gt;/health</c> answered from this Mac (null: not asked).
/// </summary>
public sealed record MachinePeerState(string HostId, bool Online, IReadOnlyDictionary<string, PeerEntry> Peers, IReadOnlySet<string> KeysSet,
    IReadOnlyDictionary<string, bool> ProfileKeys, string? Address, ApiBind Bind, bool? Reachable, string? Problem = null)
{
    public static MachinePeerState Offline(string hostId, string? problem = null) =>
        new(hostId, false, new Dictionary<string, PeerEntry>(), new HashSet<string>(), new Dictionary<string, bool>(), null, ApiBind.Unset, null, problem);

    public bool Has(string key) => KeysSet.Contains(key);
}
