using System.Text;
using System.Text.Json.Nodes;

namespace Mercury.Core.Peers;

/// <summary>
/// A machine held in memory, for unit tests and the self-check (never a real machine): root and per-profile <c>.env</c>,
/// <c>bot_peers</c>, a raw config view, and an api_server that, like Hermes's, takes its root key and bind only when
/// (re)started while profile keys are read per request. Records every call by name, never a value.
/// </summary>
public sealed class MemoryPeerMachine(string name) : IPeerMachineApi
{
    public string Name { get; } = name;

    public Dictionary<string, string> Env { get; } = [];

    public Dictionary<string, Dictionary<string, string>> ProfileEnv { get; } = [];

    public Dictionary<string, PeerEntry> Peers { get; } = [];

    /// <summary><c>platforms.api_server.extra.port</c> in config.yaml.</summary>
    public int? ConfigPort { get; set; }

    /// <summary>Profiles its api_server serves at <c>/p/&lt;profile&gt;/</c> (a profile given a key is added).</summary>
    public HashSet<string> Served { get; } = [];

    public List<string> Calls { get; } = [];

    public List<string> Revealed { get; } = [];

    /// <summary>A call whose name matches fails like a dropped request.</summary>
    public Func<string, bool>? FailOn { get; set; }

    /// <summary>The next this-many reveals are rate-limited.</summary>
    public int RateLimitReveals { get; set; }

    public int Restarts { get; private set; }

    /// <summary>After a (re)start, health answers only from this probe on (the gateway taking a while to come back).</summary>
    public int HealthyAfterProbes { get; set; }

    /// <summary>A raw config.yaml to hand out instead of the generated one.</summary>
    public string? RawOverride { get; set; }

    /// <summary>Forces every lookup's answer (an odd status).</summary>
    public int? LookupStatus { get; set; }

    private string? _listenKey;
    private ApiBind _listenBind;
    private int _probes;

    /// <summary>(Re)starts its api_server with the root key and bind set now.</summary>
    public void Start()
    {
        _listenKey = Env.GetValueOrDefault(PeerNames.ServerKey);
        _listenBind = PeerNames.ClassifyBind(Env.GetValueOrDefault(PeerNames.ServerHost));
        _probes = 0;
    }

    private bool Listening => _listenKey is { Length: >= 16 } && _listenBind is ApiBind.Any or ApiBind.Specific;

    internal bool Healthy() => _probes++ >= HealthyAfterProbes && Listening;

    internal PeerLookup Lookup(string? profile, string key)
    {
        if (LookupStatus is { } forced) return new PeerLookup(forced, null);
        if (!Listening) return new PeerLookup(0, null);
        if (profile is not null && !Served.Contains(profile)) return new PeerLookup(404, "profile_unknown");
        var expected = profile is null ? _listenKey : ProfileEnv.GetValueOrDefault(profile)?.GetValueOrDefault(PeerNames.ServerKey);
        return new PeerLookup(expected is { Length: >= 16 } && expected == key ? 200 : 401, null);
    }

    private void Call(string call)
    {
        Calls.Add(call);
        if (FailOn?.Invoke(call) == true) throw new HttpRequestException($"{call} failed");
    }

    private Dictionary<string, string> EnvOf(string? profile)
    {
        if (string.IsNullOrEmpty(profile) || PeerNames.IsRootProfile(profile)) return Env;
        if (!ProfileEnv.TryGetValue(profile, out var env)) ProfileEnv[profile] = env = [];
        return env;
    }

    public Task<JsonObject?> ConfigAsync(CancellationToken ct = default)
    {
        Call("config");
        var peers = new JsonObject();
        foreach (var (peer, entry) in Peers)
        {
            var e = new JsonObject { ["url"] = entry.Url };
            if (entry.Note is not null) e["note"] = entry.Note;
            peers[peer] = e;
        }
        var config = new JsonObject { ["bot_peers"] = peers };
        if (ConfigPort is { } port) config["platforms"] = new JsonObject { ["api_server"] = new JsonObject { ["extra"] = new JsonObject { ["port"] = port } } };
        return Task.FromResult<JsonObject?>(config);
    }

    public Task<IReadOnlyDictionary<string, bool>> KeysSetAsync(string? profile, CancellationToken ct = default)
    {
        Call(string.IsNullOrEmpty(profile) || PeerNames.IsRootProfile(profile) ? "env" : $"env:{profile}");
        var env = string.IsNullOrEmpty(profile) || PeerNames.IsRootProfile(profile) ? Env : ProfileEnv.GetValueOrDefault(profile) ?? [];
        return Task.FromResult<IReadOnlyDictionary<string, bool>>(env.ToDictionary(k => k.Key, k => k.Value.Length > 0));
    }

    public Task<string?> RevealAsync(string key, string? profile, CancellationToken ct = default)
    {
        Call($"reveal:{key}");
        if (RateLimitReveals > 0)
        {
            RateLimitReveals--;
            throw new PeerRateLimitedException("Too many reveal requests. Try again shortly.");
        }
        Revealed.Add(key);
        var env = string.IsNullOrEmpty(profile) || PeerNames.IsRootProfile(profile) ? Env : ProfileEnv.GetValueOrDefault(profile) ?? [];
        return Task.FromResult(env.GetValueOrDefault(key));
    }

    public Task SetEnvAsync(string key, string value, string? profile, CancellationToken ct = default)
    {
        Call($"set:{key}");
        EnvOf(profile)[key] = value;
        if (!string.IsNullOrEmpty(profile) && !PeerNames.IsRootProfile(profile)) Served.Add(profile);
        return Task.CompletedTask;
    }

    public Task<bool> DeleteEnvAsync(string key, string? profile, CancellationToken ct = default)
    {
        Call($"delete:{key}");
        return Task.FromResult(EnvOf(profile).Remove(key));
    }

    public Task MergeConfigAsync(JsonObject config, CancellationToken ct = default)
    {
        Call("merge-config");
        if (config["bot_peers"] is JsonObject peers)
            foreach (var (peer, entry) in peers)
            {
                var old = Peers.GetValueOrDefault(peer);
                Peers[peer] = new PeerEntry(entry?["url"]?.GetValue<string>() ?? old?.Url ?? "", entry?["note"]?.GetValue<string>() ?? old?.Note);
            }
        return Task.CompletedTask;
    }

    public Task<string> RawConfigAsync(CancellationToken ct = default)
    {
        Call("raw");
        if (RawOverride is { } raw) return Task.FromResult(raw);
        var text = new StringBuilder("model:\n  default: some-model\n");
        if (Peers.Count == 0) text.Append("bot_peers: {}\n");
        else
        {
            text.Append("bot_peers:\n");
            foreach (var (peer, entry) in Peers)
            {
                text.Append($"  {peer}:\n    url: {entry.Url}\n");
                if (entry.Note is not null) text.Append($"    note: {entry.Note}\n");
            }
        }
        text.Append("display:\n  language: en\n");
        return Task.FromResult(text.ToString());
    }

    /// <summary>Reads the peers back from a config in the block form <see cref="RawConfigAsync"/> writes.</summary>
    public Task SetRawConfigAsync(string yaml, CancellationToken ct = default)
    {
        Call("set-raw");
        RawOverride = null;
        Peers.Clear();
        string? current = null;
        var inSection = false;
        foreach (var line in yaml.Split('\n'))
        {
            if (!line.StartsWith(' ')) { inSection = line.TrimEnd() == "bot_peers:"; current = null; continue; }
            if (!inSection) continue;
            var t = line.Trim();
            if (line.StartsWith("    ", StringComparison.Ordinal) && current is not null)
            {
                if (t.StartsWith("url:", StringComparison.Ordinal)) Peers[current] = Peers[current] with { Url = t[4..].Trim() };
                else if (t.StartsWith("note:", StringComparison.Ordinal)) Peers[current] = Peers[current] with { Note = t[5..].Trim() };
            }
            else if (t.EndsWith(':'))
            {
                current = t[..^1];
                Peers[current] = new PeerEntry("");
            }
        }
        return Task.CompletedTask;
    }

    public int Starts { get; private set; }

    public Task StartGatewayAsync(CancellationToken ct = default)
    {
        Call("start");
        Starts++;
        return Task.CompletedTask;
    }

    public Task RestartGatewayAsync(CancellationToken ct = default)
    {
        Call("restart");
        Restarts++;
        Start();
        return Task.CompletedTask;
    }
}

/// <summary>Memory machines by api_server URL, answering health and lookups as their api_servers would.</summary>
public sealed class MemoryPeerNetwork() : Dictionary<string, MemoryPeerMachine>(StringComparer.OrdinalIgnoreCase), IPeerProbe
{
    public List<string> Probed { get; } = [];

    public List<(string Url, string? Profile)> Lookups { get; } = [];

    /// <summary>Messages sent (nothing in the peer-link flow sends: kept so a check can prove it stays empty).</summary>
    public List<string> Sends { get; } = [];

    private MemoryPeerMachine? At(string url) => TryGetValue(PeerNames.Normalize(url), out var m) ? m : null;

    public Task<bool> HealthAsync(string url, CancellationToken ct)
    {
        Probed.Add(url);
        return Task.FromResult(At(url)?.Healthy() ?? false);
    }

    public Task<PeerLookup> LookupAsync(string url, string? profile, string key, CancellationToken ct)
    {
        Lookups.Add((url, profile));
        return Task.FromResult(At(url)?.Lookup(profile, key) ?? new PeerLookup(0, null));
    }
}
