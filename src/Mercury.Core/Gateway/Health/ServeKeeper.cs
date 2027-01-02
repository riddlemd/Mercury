using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mercury.Core.Groups.Store;

namespace Mercury.Core.Gateway.Health;

/// <summary>What the switch offers for one machine: the settings Mercury would write, or why the machine can't have them.</summary>
public sealed record ServeOffer(ServeSettings? Settings, string? WhyNot);

/// <summary>
/// <c>mercury/serve.json</c> in a machine's root Hermes home, read by the Mercury plugin's serve keeper (<c>plugins/mercury/serve_keeper.py</c>):
/// keep <c>hermes serve</c> running on <see cref="Host"/>:<see cref="Port"/>, waiting for the address first when it isn't loopback.
/// <see cref="TokenFile"/> names the file serve reads its session token from; the token itself never goes in this file.
/// Design: docs/serve-keeper.md.
/// </summary>
public sealed record ServeSettings(bool Enabled, string Host, int Port, bool WaitForAddress, string? TokenFile)
{
    public const int Version = 1;

    /// <summary>Where Mercury keeps the token serve reads, relative to the root home.</summary>
    public const string TokenFileRelative = "mercury/serve.token";

    /// <summary>The settings for a bind: on, waiting for any address that isn't loopback or the wildcard.</summary>
    public static ServeSettings ForBind(string host, int port) =>
        new(true, host, port, !IsLoopback(host) && host is not ("0.0.0.0" or "::"), TokenFileRelative);

    /// <summary>The settings that make serve answer where Mercury dials the machine. Only a plain http address with no path and no
    /// access-proxy headers is serve itself; https, a path prefix or proxy headers mean something sits in front of serve, and which
    /// address serve listens on behind it can't be told from the URL.</summary>
    public static ServeOffer ForConnection(Uri baseUrl, bool hasProxyHeaders)
    {
        if (baseUrl.Scheme != Uri.UriSchemeHttp)
            return new(null, "Mercury reaches it over https, through something in front of serve, so it can't tell which address serve listens on.");
        if (baseUrl.AbsolutePath.Trim('/').Length > 0)
            return new(null, "Its address has a path, so a proxy sits in front of serve and Mercury can't tell which address serve listens on.");
        if (hasProxyHeaders)
            return new(null, "Mercury reaches it through an access proxy, so it can't tell which address serve listens on.");
        return new(ForBind(baseUrl.DnsSafeHost, baseUrl.Port), null);
    }

    public static bool IsLoopback(string host)
    {
        var bare = host.Trim();
        return bare.Equals("localhost", StringComparison.OrdinalIgnoreCase) || IPAddress.TryParse(bare, out var ip) && IPAddress.IsLoopback(ip);
    }

    public string ToJson()
    {
        var json = new JsonObject
        {
            ["version"] = Version,
            ["enabled"] = Enabled,
            ["host"] = Host,
            ["port"] = Port,
            ["wait_for_address"] = WaitForAddress,
        };
        if (TokenFile is not null) json["token_file"] = TokenFile;
        return json.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>The file as the plugin would accept it; null for anything else (missing, broken, another version).</summary>
    public static ServeSettings? Parse(string? text)
    {
        if (Json.Object(text) is not { } o) return null;
        if (Json.Int(o["version"]) != Version || Json.Bool(o["enabled"]) is not { } enabled || Json.Str(o["host"]) is not { Length: > 0 } host
            || Json.Int(o["port"]) is not { } port) return null;
        return new ServeSettings(enabled, host, port, Json.Bool(o["wait_for_address"]) ?? false, Json.Str(o["token_file"]));
    }
}

/// <summary><c>mercury/serve-status.json</c> as the plugin's keeper writes it. <see cref="State"/>: managed, restarting, waiting, external,
/// gave-up, off, and (plugin 0.7.4) moved-to-webapp or moving-to-webapp, which <see cref="Note"/> explains.</summary>
public sealed record ServeStatus(string State, int? KeeperPid, int? ServePid, string? LastError, int? LastExit, int? NextTryIn, DateTimeOffset? UpdatedAt,
    string? Note = null)
{
    /// <summary>The keeper found Hermes's record of a finished move of its address to the gateway's Webapp listener and starts no serve.</summary>
    public const string MovedToWebapp = "moved-to-webapp";

    /// <summary>A move of the keeper's address to the Webapp listener is running; the keeper waits for it to end.</summary>
    public const string MovingToWebapp = "moving-to-webapp";

    public static ServeStatus? Parse(string? text)
    {
        if (Json.Object(text) is not { } o || Json.Int(o["version"]) != 1 || Json.Str(o["state"]) is not { Length: > 0 } state) return null;
        var updated = Json.Str(o["updated_at"]) is { } u && DateTimeOffset.TryParse(u, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at : (DateTimeOffset?)null;
        return new ServeStatus(state, Json.Int(o["keeper_pid"]), Json.Int(o["serve_pid"]), Json.Str(o["last_error"]), Json.Int(o["last_exit"]),
            Json.Int(o["next_try_in"]), updated, Json.Str(o["note"]));
    }
}

/// <summary>A machine's keeper as Mercury shows it: the settings it asked for and what the plugin last reported.</summary>
public sealed record ServeKeeperFacts(ServeSettings? Settings, ServeStatus? Status)
{
    public bool On => Settings?.Enabled == true;

    public bool GaveUp => On && Status?.State == "gave-up";

    /// <summary>A serve the keeper didn't start is running; the keeper leaves it alone.</summary>
    public bool External => On && Status?.State == "external";

    /// <summary>The keeper itself found its address moved to the gateway's Webapp listener (plugin 0.7.4).</summary>
    public bool Moved => On && Status?.State == ServeStatus.MovedToWebapp;

    public string Line => !On ? "Off" : Status?.State switch
    {
        null => "On · waiting for the machine to pick it up",
        "managed" => "On · running",
        "restarting" => $"On · restarting in {Status.NextTryIn ?? 0} s{(Status.LastError is { } e ? $" ({e})" : "")}",
        "waiting" => $"On · waiting for {Settings!.Host} to come up",
        "external" => "On · managed by something else",
        "gave-up" => $"On · gave up: {Status.LastError ?? "no reason given"}",
        ServeStatus.MovedToWebapp => "On · not needed: the gateway serves this address itself",
        ServeStatus.MovingToWebapp => "On · waiting for the move to the gateway's Webapp to finish",
        _ => "On",
    };
}

/// <summary>
/// The last backend move on a machine (<c>hermes gateway migrate --backends</c>, which hands the old <c>hermes serve</c>/dashboard address to the
/// gateway's Webapp listener), as <c>GET /api/gateway/migrate/backends/status</c> reports it (<c>hermes_cli/web_routers/backend_migration.py</c>):
/// <see cref="State"/> none, running, done, failed, rolled_back or restored; the address the move took over (<see cref="OldAddress"/>,
/// Hermes's <c>host:port</c>); and which server answered the request (<see cref="ServedBy"/>: serve, dashboard, gateway or webapp).
/// Design: docs/serve-keeper.md § After a move to the gateway's Webapp.
/// </summary>
public sealed record BackendMove(string State, string? OldAddress, string? NewAddress, string? ServedBy)
{
    /// <summary>The cheap status route: Hermes's move record and its log tail. The plan route is a process-table scan and isn't needed
    /// to tell a finished move.</summary>
    public const string StatusRoute = "/api/gateway/migrate/backends/status";

    public bool Done => State == "done";

    public static BackendMove? Parse(JsonNode? status)
    {
        if (status is not JsonObject o || Json.Str(o["state"]) is not { Length: > 0 } state) return null;
        return new BackendMove(state, NonEmpty(Json.Str(o["old_address"])), NonEmpty(Json.Str(o["new_address"])), NonEmpty(Json.Str(o["served_by"])));
    }

    private static string? NonEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    /// <summary>The port of <c>host:port</c> or <c>[v6]:port</c>; null when it isn't one.</summary>
    public static int? PortOf(string? address)
    {
        if (address is null) return null;
        var colon = address.LastIndexOf(':');
        return colon > 0 && int.TryParse(address[(colon + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var port)
            && port is > 0 and < 65536 ? port : null;
    }

    /// <summary>Why the keeper isn't needed on a machine, or null when it may be. The gateway itself holds the keeper's address when a
    /// finished move took that port (only the port counts: Hermes runs one backend per machine, so serve on the same port anywhere would
    /// attach to it or be refused), when Mercury dials the keeper's very address and the gateway's own listener answered, or when the keeper
    /// said so itself. <paramref name="dialsKeeperAddress"/>: Mercury reaches the machine at the address the keeper would bind (a remote whose
    /// plain http address is the offer), so <see cref="ServedBy"/> speaks for that address.</summary>
    public static string? KeeperNotNeeded(BackendMove? move, ServeKeeperFacts? keeper, ServeSettings? address, bool dialsKeeperAddress, string label)
    {
        var where = move?.OldAddress ?? (address is null ? "this address" : $"{address.Host}:{address.Port}");
        var moved = $"{label}'s gateway now serves {where} itself (hermes gateway migrate --backends moved it from hermes serve to the gateway's Webapp listener), so Mercury doesn't need to keep serve running there.";
        if (move is { Done: true } && (address is null || PortOf(move.OldAddress) is not { } port || port == address.Port)) return moved;
        if (dialsKeeperAddress && move?.ServedBy is "webapp" or "gateway")
            return $"{label}'s gateway answers Mercury at this address itself, so Mercury doesn't need to keep serve running there.";
        if (keeper is { Moved: true })
            return $"{label}'s gateway now serves {(address is null ? "this address" : $"{address.Host}:{address.Port}")} itself, so Mercury doesn't need to keep serve running there.";
        return null;
    }
}

/// <summary>Reads and writes the keeper's files through a machine's file API.</summary>
public static class ServeKeeperFiles
{
    public static string SettingsPath(string home) => StorePaths.Join(home, "mercury", "serve.json");

    public static string StatusPath(string home) => StorePaths.Join(home, "mercury", "serve-status.json");

    public static string TokenPath(string home) => StorePaths.Join(home, "mercury", "serve.token");

    public static async Task<ServeKeeperFacts> ReadAsync(IMachineFiles files, CancellationToken ct = default)
    {
        var home = await files.HomeAsync(ct).ConfigureAwait(false);
        var settings = ServeSettings.Parse(await files.ReadTextAsync(SettingsPath(home), ct).ConfigureAwait(false));
        var status = ServeStatus.Parse(await files.ReadTextAsync(StatusPath(home), ct).ConfigureAwait(false));
        return new ServeKeeperFacts(settings, status);
    }

    /// <summary>Writes the token serve should accept (the one Mercury dials with) to its own file, then the settings naming it. With no
    /// token, no file is named and serve keeps whatever sign-in the machine has. The token file goes first, so the keeper never reads
    /// settings that point at a file not yet there.</summary>
    public static async Task TurnOnAsync(IMachineFiles files, ServeSettings settings, string? token, CancellationToken ct = default)
    {
        var home = await files.HomeAsync(ct).ConfigureAwait(false);
        await files.MkdirAsync(StorePaths.Root(home), ct).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(token)) await files.WriteTextAsync(TokenPath(home), token, ct).ConfigureAwait(false);
        var named = settings with { Enabled = true, TokenFile = string.IsNullOrEmpty(token) ? null : ServeSettings.TokenFileRelative };
        await files.WriteTextAsync(SettingsPath(home), named.ToJson(), ct).ConfigureAwait(false);
    }

    /// <summary>Only <c>enabled</c> changes: the keeper stops restarting serve and leaves the running one alone.</summary>
    public static async Task TurnOffAsync(IMachineFiles files, CancellationToken ct = default)
    {
        var home = await files.HomeAsync(ct).ConfigureAwait(false);
        if (ServeSettings.Parse(await files.ReadTextAsync(SettingsPath(home), ct).ConfigureAwait(false)) is not { } settings) return;
        await files.WriteTextAsync(SettingsPath(home), (settings with { Enabled = false }).ToJson(), ct).ConfigureAwait(false);
    }
}

/// <summary>
/// Hermes's record of the machine's one serve (<c>host-serve.json</c> in its per-user lock folder, <c>gateway/host_rendezvous.py</c>):
/// where it listens and a fingerprint of its live token. How Mercury tells that other computers reach This device: its serve
/// listens on an address other than loopback.
/// </summary>
public sealed record HostServeRecord(string Host, int Port, string? TokenFingerprint)
{
    public const string FileName = "host-serve.json";

    /// <summary>The live token Hermes writes owner-only beside the record, for clients of the same user.</summary>
    public const string TokenFileName = "host-serve.token";

    public bool IsNetworkBind => Host.Length > 0 && !ServeSettings.IsLoopback(Host);

    public ServeSettings Settings => ServeSettings.ForBind(Host, Port);

    public static HostServeRecord? Parse(string? text)
    {
        if (Json.Object(text) is not { } o || Json.Str(o["role"]) != "serve" || Json.Int(o["port"]) is not { } port) return null;
        return new HostServeRecord(Json.Str(o["host"]) ?? "", port, Json.Str(o["tokenFingerprint"]));
    }

    /// <summary><c>gateway.status._get_lock_dir</c>: <c>HERMES_GATEWAY_LOCK_DIR</c>, else an absolute <c>XDG_STATE_HOME</c>, else
    /// <c>~/.local/state</c>, then <c>hermes/gateway-locks</c>.</summary>
    public static string LockDir(Func<string, string?> env, string userHome)
    {
        if (env("HERMES_GATEWAY_LOCK_DIR") is { Length: > 0 } dir) return dir;
        var state = env("XDG_STATE_HOME") is { Length: > 0 } s && Path.IsPathRooted(s) ? s : Path.Combine(userHome, ".local", "state");
        return Path.Combine(state, "hermes", "gateway-locks");
    }

    /// <summary>Hermes's fingerprint: the first 16 hex characters of the token's SHA-256.</summary>
    public static bool TokenMatches(string token, string? fingerprint)
    {
        if (string.IsNullOrEmpty(token) || string.IsNullOrEmpty(fingerprint)) return false;
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        return hash[..16] == fingerprint;
    }
}

file static class Json
{
    public static JsonObject? Object(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try { return JsonNode.Parse(text) as JsonObject; }
        catch (JsonException) { return null; }
    }

    public static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    public static bool? Bool(JsonNode? node) => node is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    public static int? Int(JsonNode? node) => node is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;
}
