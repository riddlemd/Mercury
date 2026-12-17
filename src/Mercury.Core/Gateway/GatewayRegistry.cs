using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Mercury.Core.Gateway;

/// <summary>Encrypts the secrets the registry keeps (tokens, header values); the app backs it with the OS keychain.</summary>
public interface ISecretBox
{
    byte[] Encrypt(string plain);
    string Decrypt(byte[] sealedBytes);
}

/// <summary>A remote Hermes gateway the person registered: its name, base URL and the extra header names it sends.</summary>
public sealed record RemoteGateway(string Id, string Label, string Url, IReadOnlyList<string> HeaderNames, bool HasToken);

/// <summary>What the Settings form submits. A null token, or a blank header value, keeps the one already saved.</summary>
public sealed record GatewayInput(string Label, string Url, string? Token, IReadOnlyList<KeyValuePair<string, string?>> Headers);

/// <summary>A form value the registry refuses, with the reason in words for the form.</summary>
public sealed class GatewayValidationException(string message) : Exception(message);

/// <summary>
/// The remote gateways Mercury connects to besides this device, saved in Mercury's own file. The rules follow the
/// reference client's registry: a required, unique name (64 characters at most) that also makes the id; an http(s) base
/// URL, normalized, unique; a session token; optional extra headers that never override the ones Hermes manages.
/// Secrets are stored sealed by <see cref="ISecretBox"/>, never as plain text.
/// </summary>
public sealed partial class GatewayRegistry
{
    /// <summary>The id the panel and tabs use for this device's own gateway; no remote may take it.</summary>
    public const string LocalId = "local";
    public const int MaxLabel = 64;

    private static readonly HashSet<string> ManagedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "authorization", "connection", "content-length", "content-type", "cookie", "host", "origin", "referer", "te",
        "trailer", "transfer-encoding", "upgrade", "x-hermes-session-token",
    };

    [GeneratedRegex(@"^[!#$%&'*+.^_`|~0-9A-Za-z-]+$")]
    private static partial Regex HeaderName();

    private readonly string? _path;
    private readonly ISecretBox _secrets;
    private readonly Lock _lock = new();
    private List<Entry> _entries;

    public GatewayRegistry(string? path, ISecretBox secrets)
    {
        _path = path;
        _secrets = secrets;
        _entries = Load(path);
    }

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppInfo.Name, "gateways.json");

    public event Action? Changed;

    public IReadOnlyList<RemoteGateway> Gateways
    {
        get { lock (_lock) return [.. _entries.Select(e => e.Public())]; }
    }

    public RemoteGateway? Find(string id) { lock (_lock) return _entries.FirstOrDefault(e => e.Id == id)?.Public(); }

    /// <summary>What a connection needs: the base URL, the session token and the extra headers, decrypted.</summary>
    public GatewayTarget.Remote? TargetFor(string id)
    {
        Entry? entry;
        lock (_lock) entry = _entries.FirstOrDefault(e => e.Id == id);
        if (entry is null || entry.Token is null) return null;
        var headers = entry.Headers.ToDictionary(h => h.Key, h => _secrets.Decrypt(h.Value), StringComparer.OrdinalIgnoreCase);
        return new GatewayTarget.Remote(new Uri(entry.Url), _secrets.Decrypt(entry.Token), headers);
    }

    public RemoteGateway Add(GatewayInput input)
    {
        RemoteGateway added;
        lock (_lock)
        {
            var entry = Build(null, input);
            _entries = [.. _entries, entry];
            Save();
            added = entry.Public();
        }
        Changed?.Invoke();
        return added;
    }

    public RemoteGateway Update(string id, GatewayInput input)
    {
        RemoteGateway updated;
        lock (_lock)
        {
            var old = _entries.FirstOrDefault(e => e.Id == id) ?? throw new GatewayValidationException("That gateway is no longer registered.");
            var entry = Build(old, input);
            _entries = [.. _entries.Select(e => e.Id == id ? entry : e)];
            Save();
            updated = entry.Public();
        }
        Changed?.Invoke();
        return updated;
    }

    /// <summary>Removes the registration only; the gateway itself is not touched.</summary>
    public void Remove(string id)
    {
        lock (_lock)
        {
            if (_entries.All(e => e.Id != id)) return;
            _entries = [.. _entries.Where(e => e.Id != id)];
            Save();
        }
        Changed?.Invoke();
    }

    /// <summary>A pasted address made a base URL, as the reference client does: http:// added when no scheme is given,
    /// query and fragment dropped, trailing slashes trimmed, any path prefix kept. Null when it is not an http(s) URL.</summary>
    public static string? NormalizeUrl(string raw)
    {
        var text = raw.Trim();
        if (text.Length == 0) return null;
        if (!text.Contains("://", StringComparison.Ordinal)) text = "http://" + text;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0 || uri.Host.Length == 0)
            return null;
        return $"{uri.Scheme}://{uri.Authority}{uri.AbsolutePath.TrimEnd('/')}";
    }

    /// <summary>A name made an id: lower-case words joined by dashes, never "local", unique among <paramref name="taken"/>.</summary>
    public static string IdFor(string label, IEnumerable<string> taken)
    {
        var slug = string.Join('-', SlugWords().Matches(label.ToLowerInvariant()).Select(m => m.Value));
        if (slug.Length == 0) slug = "gateway";
        var used = taken.ToHashSet(StringComparer.Ordinal);
        used.Add(LocalId);
        var id = slug;
        for (var n = 2; used.Contains(id); n++) id = $"{slug}-{n}";
        return id;
    }

    [GeneratedRegex("[a-z0-9]+")]
    private static partial Regex SlugWords();

    private Entry Build(Entry? old, GatewayInput input)
    {
        var label = input.Label.Trim();
        if (label.Length == 0) throw new GatewayValidationException("Give the gateway a name.");
        if (label.Length > MaxLabel) throw new GatewayValidationException($"The name can be {MaxLabel} characters at most.");
        if (string.Equals(label, "This device", StringComparison.OrdinalIgnoreCase))
            throw new GatewayValidationException("“This device” is the name of this Mac's own gateway.");
        if (_entries.Any(e => e.Id != old?.Id && string.Equals(e.Label, label, StringComparison.OrdinalIgnoreCase)))
            throw new GatewayValidationException($"A gateway named “{label}” already exists.");
        var url = NormalizeUrl(input.Url) ?? throw new GatewayValidationException("The address must be an http:// or https:// URL, for example http://host:9119.");
        if (_entries.FirstOrDefault(e => e.Id != old?.Id && string.Equals(e.Url, url, StringComparison.OrdinalIgnoreCase)) is { } same)
            throw new GatewayValidationException($"A gateway at this address already exists (“{same.Label}”).");

        var token = input.Token?.Trim() is { Length: > 0 } t ? _secrets.Encrypt(t) : old?.Token;
        if (token is null) throw new GatewayValidationException("Paste the gateway's session token.");

        var headers = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var (rawName, rawValue) in input.Headers)
        {
            var name = rawName.Trim();
            if (name.Length == 0) continue;
            if (!HeaderName().IsMatch(name)) throw new GatewayValidationException($"“{name}” is not a valid header name.");
            if (ManagedHeaders.Contains(name)) throw new GatewayValidationException($"Hermes manages the {name} header itself; it can't be set here.");
            var value = (rawValue ?? "").Replace("\r", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal).Trim();
            if (value.Length > 0) headers[name] = _secrets.Encrypt(value);
            else if (old?.Headers.TryGetValue(name, out var kept) == true) headers[name] = kept;
        }

        return new Entry
        {
            Id = old?.Id ?? IdFor(label, _entries.Select(e => e.Id)),
            Label = label, Url = url, Token = token, Headers = headers,
        };
    }

    private static List<Entry> Load(string? path)
    {
        try
        {
            if (path is not null && File.Exists(path) && JsonSerializer.Deserialize<FileShape>(File.ReadAllText(path)) is { } saved)
                return [.. saved.Gateways.Where(e => e.Id is { Length: > 0 } && e.Id != LocalId && NormalizeUrl(e.Url) is not null)];
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { }
        return [];
    }

    private void Save()
    {
        if (_path is null) return;
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = _path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(new FileShape { Gateways = _entries }));
        // Owner-only, even though the secrets in it are sealed.
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(temp, _path, overwrite: true);
    }

    private sealed class FileShape
    {
        public int Version { get; init; } = 1;
        public List<Entry> Gateways { get; init; } = [];
    }

    private sealed class Entry
    {
        public string Id { get; init; } = "";
        public string Label { get; init; } = "";
        public string Url { get; init; } = "";
        public byte[]? Token { get; init; }
        public Dictionary<string, byte[]> Headers { get; init; } = new(StringComparer.OrdinalIgnoreCase);

        public RemoteGateway Public() => new(Id, Label, Url, [.. Headers.Keys.Order(StringComparer.OrdinalIgnoreCase)], Token is not null);
    }
}
