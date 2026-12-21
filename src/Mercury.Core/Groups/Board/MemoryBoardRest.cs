using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Mercury.Core.Gateway;
using Mercury.Core.Groups.Store;

namespace Mercury.Core.Groups.Board;

/// <summary>
/// An in-memory Hermes machine answering the routes a board watch uses, with Hermes's own refusals where Mercury relies on
/// them: <c>write-text</c> needs the parent folder, a cron job's script must exist under that agent's <c>scripts/</c> before
/// the job is made, the cron routes refuse a call without <c>?profile=</c>, the config route deep-merges maps and replaces
/// lists, and a DELETE of a missing env key is a 404. For unit tests and the self-check: nothing here reaches a real machine.
/// </summary>
public sealed partial class MemoryBoardRest : IRestClient
{
    private readonly string _root;
    private readonly string[] _profiles;
    private readonly Dictionary<string, Dictionary<string, string>> _env = [];
    private readonly Dictionary<string, JsonObject> _config = [];
    private readonly Dictionary<string, List<string>> _passthrough = [];
    private readonly Dictionary<string, List<JsonObject>> _jobs = [];
    private int _nextJob;

    public MemoryBoardRest(string rootHome, params string[] profiles)
    {
        _root = rootHome.TrimEnd('/', '\\');
        _profiles = profiles;
        Dirs.Add(_root);
        foreach (var p in profiles) Dirs.Add(ProfileHome(p));
    }

    public Dictionary<string, string> Files { get; } = [];

    public HashSet<string> Dirs { get; } = [];

    /// <summary>Every call, in order: method, path (with query), body, and the ticket home it was sent with.</summary>
    public List<(string Method, string Path, JsonNode? Body, string? Home)> Calls { get; } = [];

    /// <summary>When set, every write fails with this reason.</summary>
    public string? FailWrites { get; set; }

    /// <summary>When set (<c>METHOD /route</c>), calls to that route fail.</summary>
    public string? FailRoute { get; set; }

    /// <summary>When set, every call fails as if the machine were unreachable.</summary>
    public bool Down { get; set; }

    public string ProfileHome(string profile) => profile == "default" ? _root : StorePaths.Join(_root, "profiles", profile);

    public List<string> Passthrough(string profile) => _passthrough.TryGetValue(profile, out var p) ? p : _passthrough[profile] = [];

    public Dictionary<string, string> Env(string profile) => _env.TryGetValue(profile, out var e) ? e : _env[profile] = [];

    public List<JsonObject> Jobs(string profile) => _jobs.TryGetValue(profile, out var j) ? j : _jobs[profile] = [];

    // The agent's config as GET answers it: the stored keys with terminal.env_passthrough from its list.
    private JsonObject ConfigView(string profile)
    {
        var view = (JsonObject)Config(profile).DeepClone();
        var terminal = view["terminal"] as JsonObject ?? (JsonObject)(view["terminal"] = new JsonObject());
        terminal["env_passthrough"] = new JsonArray([.. Passthrough(profile).Select(n => (JsonNode)JsonValue.Create(n)!)]);
        return view;
    }

    private void PutConfig(string profile, JsonObject patch)
    {
        Merge(Config(profile), patch);
        if (patch["terminal"]?["env_passthrough"] is JsonArray list)
        {
            var names = Passthrough(profile);
            names.Clear();
            names.AddRange(list.Select(i => i?.ToString() ?? ""));
        }
    }

    private JsonObject Config(string profile) => _config.TryGetValue(profile, out var c) ? c : _config[profile] = new JsonObject
    {
        ["model"] = new JsonObject { ["default"] = "some-model" },
        ["terminal"] = new JsonObject { ["backend"] = "local" },
    };

    public Task<RestResponse> GetAsync(string path, string? profileHome, string? etag = null, CancellationToken ct = default)
    {
        Calls.Add(("GET", path, null, profileHome));
        return Task.FromResult(new RestResponse(Handle("GET", path, null), null, false));
    }

    public Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, string? profileHome, CancellationToken ct = default)
    {
        Calls.Add((method.Method, path, body?.DeepClone(), profileHome));
        if (FailWrites is { } why) throw new GatewayRpcException($"{method.Method} {path.Split('?')[0]}", 500, why);
        return Task.FromResult(Handle(method.Method, path, body));
    }

    public void Dispose() { }

    private static GatewayRpcException Refuse(string method, string route, int code, string reason) => new($"{method} {route}", code, reason);

    private static string? Arg(string path, string name)
    {
        var q = path.IndexOf('?');
        if (q < 0) return null;
        foreach (var pair in path[(q + 1)..].Split('&'))
        {
            var eq = pair.IndexOf('=');
            if (eq > 0 && pair[..eq] == name) return Uri.UnescapeDataString(pair[(eq + 1)..]);
        }
        return null;
    }

    private string Parent(string path) => path[..Math.Max(0, path.LastIndexOfAny(['/', '\\']))];

    private void Mkdir(string path)
    {
        for (var p = path.TrimEnd('/', '\\'); p.Length > 0 && Dirs.Add(p); p = Parent(p)) { }
    }

    private JsonNode? Handle(string method, string path, JsonNode? body)
    {
        var route = path.Split('?')[0];
        if (Down) throw new GatewayDisconnectedException("the machine is unreachable");
        if (FailRoute == $"{method} {route}" || (FailRoute is { } f && route.StartsWith(f.Split(' ')[1] + "/", StringComparison.Ordinal) && f.StartsWith(method + " ", StringComparison.Ordinal)))
            throw Refuse(method, route, 500, "refused by the test");
        var profile = Arg(path, "profile") ?? body?["profile"]?.ToString();
        switch (method, route)
        {
            case ("GET", "/api/profiles"):
                return new JsonObject { ["profiles"] = new JsonArray([.. _profiles.Select(p => (JsonNode)new JsonObject { ["name"] = p, ["path"] = ProfileHome(p) })]) };
            case ("GET", "/api/fs/list"):
            {
                var dir = Arg(path, "path")!.TrimEnd('/', '\\');
                if (!Dirs.Contains(dir)) return new JsonObject { ["entries"] = new JsonArray(), ["error"] = "ENOENT" };
                return new JsonObject { ["entries"] = new JsonArray([.. Files.Keys.Where(k => Parent(k) == dir).Select(k => (JsonNode)new JsonObject { ["name"] = k[(dir.Length + 1)..], ["path"] = k, ["isDirectory"] = false })]) };
            }
            case ("GET", "/api/fs/read-text"):
                return Files.TryGetValue(Arg(path, "path")!, out var text) ? new JsonObject { ["text"] = text, ["truncated"] = false } : throw Refuse(method, route, 404, "File not found");
            case ("POST", "/api/files/mkdir"):
                Mkdir(body!["path"]!.ToString());
                return new JsonObject { ["ok"] = true };
            case ("POST", "/api/fs/write-text"):
            {
                var target = body!["path"]!.ToString();
                if (!Dirs.Contains(Parent(target))) throw Refuse(method, route, 400, "Parent directory does not exist");
                Files[target] = body["content"]!.ToString();
                return new JsonObject { ["ok"] = true, ["path"] = target };
            }
            case ("DELETE", "/api/files"):
                return Files.Remove(body!["path"]!.ToString()) ? new JsonObject { ["ok"] = true } : throw Refuse(method, route, 404, "Not found");
            case ("GET", "/api/env"):
                return new JsonObject([.. Env(Need(profile, method, route)).Select(kv => new KeyValuePair<string, JsonNode?>(kv.Key, new JsonObject { ["is_set"] = kv.Value.Length > 0, ["redacted_value"] = "••••" }))]);
            case ("PUT", "/api/env"):
                Env(Need(profile, method, route))[body!["key"]!.ToString()] = body["value"]!.ToString();
                return new JsonObject { ["ok"] = true };
            case ("DELETE", "/api/env"):
                return Env(Need(profile, method, route)).Remove(body!["key"]!.ToString()) ? new JsonObject { ["found"] = true } : throw Refuse(method, route, 404, "not found in .env");
            case ("GET", "/api/config"):
                return ConfigView(Need(profile, method, route));
            case ("PUT", "/api/config"):
                PutConfig(Need(profile, method, route), (JsonObject)body!["config"]!);
                return new JsonObject { ["ok"] = true };
            case ("GET", "/api/cron/jobs"):
                return new JsonArray([.. Jobs(NeedCron(path, method, route)).Select(j => j.DeepClone())]);
            case ("POST", "/api/cron/jobs"):
                return CreateJob(NeedCron(path, method, route), (JsonObject)body!);
        }
        if (route.StartsWith("/api/cron/jobs/", StringComparison.Ordinal))
        {
            var owner = NeedCron(path, method, route);
            var id = Uri.UnescapeDataString(route["/api/cron/jobs/".Length..]);
            var job = Jobs(owner).FirstOrDefault(j => j["id"]?.ToString() == id) ?? throw Refuse(method, route, 404, "Job not found");
            if (method == "DELETE") { Jobs(owner).Remove(job); return new JsonObject { ["ok"] = true }; }
            if (method == "PUT")
            {
                foreach (var (key, value) in (JsonObject)body!["updates"]!)
                    job[key] = key == "schedule" ? Schedule(value!.ToString(), method, route) : value?.DeepClone();
                return job.DeepClone();
            }
        }
        throw Refuse(method, route, 404, "Not Found");
    }

    private static string Need(string? profile, string method, string route) => profile ?? throw Refuse(method, route, 400, "profile required");

    // Ticket callers must name the profile on every cron route (dashboard_auth/native_http.py).
    private static string NeedCron(string path, string method, string route) => Arg(path, "profile") ?? throw Refuse(method, route, 403, "profile_scope_mismatch");

    private JsonObject CreateJob(string profile, JsonObject body)
    {
        var script = body["script"]?.ToString();
        if (body["no_agent"] is JsonValue na && na.GetValueKind() == System.Text.Json.JsonValueKind.True && string.IsNullOrEmpty(script))
            throw Refuse("POST", "/api/cron/jobs", 400, "no_agent=True requires a script");
        if (script is { Length: > 0 } && !Files.ContainsKey(StorePaths.Join(ProfileHome(profile), "scripts", script)))
            throw Refuse("POST", "/api/cron/jobs", 400, $"script does not exist: {script}");
        var job = new JsonObject
        {
            ["id"] = $"job{++_nextJob:000}", ["name"] = body["name"]?.ToString() ?? "", ["prompt"] = body["prompt"]?.ToString() ?? "",
            ["script"] = script, ["no_agent"] = body["no_agent"]?.DeepClone() ?? false, ["deliver"] = body["deliver"]?.ToString() ?? "local",
            ["schedule"] = Schedule(body["schedule"]!.ToString(), "POST", "/api/cron/jobs"), ["enabled"] = true, ["state"] = "scheduled",
            ["last_run_at"] = null, ["last_status"] = null, ["last_error"] = null, ["failure_streak"] = 0,
        };
        if (body["wrap_response"] is { } wrap) job["wrap_response"] = wrap.DeepClone();
        Jobs(profile).Add(job);
        return (JsonObject)job.DeepClone();
    }

    // "every 2m" → the interval record Hermes stores (cron/jobs.py _interval_schedule).
    private static JsonObject Schedule(string text, string method, string route)
    {
        var m = EveryMinutes().Match(text.Trim());
        if (!m.Success) throw Refuse(method, route, 400, $"Invalid schedule '{text}'");
        var minutes = int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        return new JsonObject { ["kind"] = "interval", ["minutes"] = minutes, ["display"] = $"every {minutes}m" };
    }

    // Maps merge key by key; anything else (a list included) replaces (hermes_cli/config.py _deep_merge).
    private static void Merge(JsonObject target, JsonObject patch)
    {
        foreach (var (key, value) in patch)
        {
            if (value is JsonObject child && target[key] is JsonObject existing) Merge(existing, child);
            else target[key] = value?.DeepClone();
        }
    }

    [GeneratedRegex(@"^every\s+(\d+)\s*m$")]
    private static partial Regex EveryMinutes();
}
