using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mercury.Core.Gateway;

/// <summary>A remote gateway Mercury connects to: its id, its name for the panel, and how to reach it.</summary>
public sealed record RemoteEndpoint(string Id, string Label, GatewayTarget.Remote? Target, string? Problem);

/// <summary>
/// The remote gateways in the Hermes home's shared connection registry (<c>gateway-connections.json</c>, version 2),
/// the file Hermes desktop's Settings → Gateways writes. Read-only here. Token-mode entries with a readable token are
/// usable; any other entry is still listed, with the reason it can't connect, so the panel can say so.
/// </summary>
public static class HermesConnections
{
    /// <summary>The registry is one per Hermes install: in the Hermes home, or above it when <c>HERMES_HOME</c> is a
    /// profile's folder (<c>…/profiles/&lt;name&gt;</c>), as it is for anything a profile's gateway starts.</summary>
    public static string DefaultPath => Resolve(Environment.GetEnvironmentVariable("HERMES_HOME"),
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), File.Exists);

    internal static string Resolve(string? hermesHome, string userHome, Func<string, bool> exists)
    {
        const string file = "gateway-connections.json";
        if (hermesHome is not { Length: > 0 }) return Path.Combine(userHome, ".hermes", file);
        var full = Path.GetFullPath(hermesHome).TrimEnd(Path.DirectorySeparatorChar);
        if (exists(Path.Combine(full, file))) return Path.Combine(full, file);
        return Path.GetFileName(Path.GetDirectoryName(full)) == "profiles"
            ? Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(full))!, file)
            : Path.Combine(full, file);
    }

    /// <summary>A pasted address made a base URL: http:// added when no scheme is given, query and fragment dropped, trailing
    /// slashes trimmed, any path prefix kept. Null when it is not an http(s) URL.</summary>
    public static string? NormalizeUrl(string raw)
    {
        var text = raw.Trim();
        if (text.Length == 0) return null;
        if (!text.Contains("://", StringComparison.Ordinal)) text = "http://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0 || uri.Host.Length == 0)
            return null;
        return $"{uri.Scheme}://{uri.Authority}{uri.AbsolutePath.TrimEnd('/')}";
    }

    public static IReadOnlyList<RemoteEndpoint> Load(string path)
    {
        try { return File.Exists(path) ? Parse(JsonNode.Parse(File.ReadAllText(path))) : []; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return []; }
    }

    internal static IReadOnlyList<RemoteEndpoint> Parse(JsonNode? root)
    {
        var list = new List<RemoteEndpoint>();
        foreach (var node in root?["connections"] as JsonArray ?? [])
        {
            if (node is not JsonObject c || Str(c, "kind") != "remote") continue;
            if (Str(c, "id") is not { Length: > 0 } id || id == GatewayPool.LocalId) continue;
            var label = Str(c, "label") is { Length: > 0 } l ? l : id;
            if (HermesConnections.NormalizeUrl(Str(c, "url") ?? "") is not { } url)
            {
                list.Add(new RemoteEndpoint(id, label, null, "Its address is not an http(s) URL."));
                continue;
            }
            if (Str(c, "authMode") is { } mode && mode != "token")
            {
                list.Add(new RemoteEndpoint(id, label, null, "It signs in through the browser, which Mercury doesn't support yet."));
                continue;
            }
            if (Secret(c["token"]) is not { Length: > 0 } token)
            {
                list.Add(new RemoteEndpoint(id, label, null, "Its session token is missing or stored encrypted by Hermes desktop."));
                continue;
            }
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, value) in c["headers"] as JsonObject ?? [])
                if (Secret(value) is { Length: > 0 } v) headers[name] = v;
            list.Add(new RemoteEndpoint(id, label, new GatewayTarget.Remote(new Uri(url), token, headers.Count > 0 ? headers : null), null));
        }
        return list;
    }

    // A secret is {encoding, value}; only "plain" is readable outside Hermes desktop (its "safeStorage" is its own keychain key).
    private static string? Secret(JsonNode? node) => node switch
    {
        JsonObject o when Str(o, "encoding") is null or "plain" => Str(o, "value"),
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>(),
        _ => null,
    };

    private static string? Str(JsonObject? o, string key) =>
        o?[key] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>().Trim() : null;
}
