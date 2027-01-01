// Regenerates the README screenshots from an invented demo world. See scripts/screenshots/README.md.
//
//   dotnet run scripts/screenshots/screenshots.cs                 build the world, capture every shot, stop
//   dotnet run scripts/screenshots/screenshots.cs -- --keep       leave the demo gateways running afterwards
//   dotnet run scripts/screenshots/screenshots.cs -- --only hero  capture one shot (names below)
//
// Everything lives in a throwaway world folder ($TMPDIR/mercury-demo-world unless --world says otherwise): two Hermes homes
// ("Laptop" and "Studio") with sample agents, chats, a collab group and folders, each served by its own `hermes serve` on a
// free loopback port, and a Mercury data folder. Nothing reads or writes your own Hermes home or Mercury data: every process
// runs with HOME, HERMES_HOME and the lock/state folders pointed into the world, and the script refuses to run otherwise.
// No model is ever called: chats are written into each home's state.db with Hermes's own store API.
#:property PublishAot=false
#:property Nullable=enable

using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

var opts = Options.Parse(args);
var repo = Paths.Repo();
var world = Path.GetFullPath(opts.World ?? Path.Combine(Path.GetTempPath(), "mercury-demo-world"));
Guard.World(world);
Directory.CreateDirectory(world);
File.WriteAllText(Path.Combine(world, Guard.Marker), "Mercury screenshot demo world. Safe to delete.\n");
var outDir = Path.GetFullPath(opts.Out ?? Path.Combine(repo, "docs", "assets", "screenshots"));
var hermes = HermesInstall.Find(opts.Hermes);
Console.WriteLine($"world   {world}\nhermes  {hermes.Launcher}\nout     {outDir}");

var now = DateTimeOffset.UtcNow;
var laptop = new Machine("Laptop", "local", Path.Combine(world, "laptop"), Net.FreePort(), Token());
var studio = new Machine("Studio", "studio", Path.Combine(world, "studio"), Net.FreePort(), Token());
Machine[] machines = [laptop, studio];
// Each run starts from fresh homes (chat times are relative to now); only Hermes's dependency environment is kept, since
// building it downloads packages. A demo gateway left running by an earlier --keep run is stopped first.
Serve.Reap(world);
foreach (var m in machines) Seed.Reset(m);
foreach (var dir in new[] { "mercury-data", "mercury-home" }) if (Directory.Exists(Path.Combine(world, dir))) Directory.Delete(Path.Combine(world, dir), true);
var dylib = Hostname.Build(world);
var started = new List<Process>();
try
{
    foreach (var m in machines) Seed.Home(hermes, m, dylib);
    Demo.Write(hermes, laptop, studio, now, dylib);
    // A full gateway per machine (no messaging platforms are configured, so it binds loopback only), so serve doesn't fall
    // back to its sessions-only stand-in and Mercury shows the machines as healthy.
    foreach (var m in machines) started.Add(await Serve.GatewayAsync(hermes, m, dylib));
    foreach (var m in machines) started.Add(await Serve.StartAsync(hermes, m, dylib));
    foreach (var m in machines) await Demo.SchedulesAsync(m);
    var mercury = MercuryApp.Prepare(repo, world, laptop, studio, dylib, opts.NoBuild);
    await mercury.SetupAsync();
    Directory.CreateDirectory(outDir);
    foreach (var shot in Shots.All(laptop, studio).Where(s => opts.Only is null || opts.Only.Contains(s.Name)))
    {
        var file = Path.Combine(outDir, shot.Name + ".png");
        await mercury.CaptureAsync(shot, file);
        Png.Optimise(file);
    }
    Console.WriteLine("done");
}
finally
{
    if (opts.Keep)
    {
        // For poking at a kept world by hand: the demo gateways' addresses and their throwaway tokens.
        File.WriteAllText(Path.Combine(world, "gateways.json"), new JsonObject
        {
            [laptop.Label] = new JsonObject { ["url"] = laptop.Url, ["token"] = laptop.Token },
            [studio.Label] = new JsonObject { ["url"] = studio.Url, ["token"] = studio.Token },
        }.ToJsonString());
        Console.WriteLine($"kept running: {string.Join(", ", started.Select(p => p.Id))} (stop with: kill {string.Join(" ", started.Select(p => p.Id))})");
    }
    else
    {
        foreach (var p in started) Serve.Stop(p);
        // Hermes serve starts a sessions-only gateway detached from itself (it outlives the serve until idle): find every
        // process whose environment names this world's Hermes homes and stop it too.
        Serve.Reap(world);
    }
}

static string Token() => Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24));

record Options(string? World, string? Out, string? Hermes, bool Keep, bool NoBuild, HashSet<string>? Only)
{
    public static Options Parse(string[] a)
    {
        string? V(string n) => Array.IndexOf(a, n) is var i and >= 0 && i + 1 < a.Length ? a[i + 1] : null;
        var only = V("--only")?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet();
        return new(V("--world"), V("--out"), V("--hermes"), a.Contains("--keep"), a.Contains("--no-build"), only);
    }
}

/// <summary>One demo machine: its Hermes home, its serve port and token.</summary>
record Machine(string Label, string Id, string Root, int Port, string Token)
{
    public string Home => Path.Combine(Root, "home");                 // HOME for its processes
    public string HermesHome => Path.Combine(Home, ".hermes");          // HERMES_HOME
    public string ProfileHome(string profile) => profile == "default" ? HermesHome : Path.Combine(HermesHome, "profiles", profile);
    public string Url => $"http://127.0.0.1:{Port}";
}

static class Paths
{
    public static string Repo([CallerFilePath] string here = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", ".."));
}

/// <summary>The script's only safety net, so it fails before touching anything real.</summary>
static class Guard
{
    public const string Marker = ".mercury-demo-world";

    static string Full(string p) => Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar);
    static bool Within(string inner, string outer) => inner == outer || inner.StartsWith(outer + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    public static void World(string world)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var realHermes = Full(Environment.GetEnvironmentVariable("HERMES_HOME") is { Length: > 0 } h ? h : Path.Combine(home, ".hermes"));
        var defaultHermes = Full(Path.Combine(home, ".hermes"));
        var realMercury = Full(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Mercury"));
        var w = Full(world);
        foreach (var real in new[] { realHermes, defaultHermes, realMercury })
        {
            if (Within(real, w)) Fail($"{w} contains {real}");
            // A scratch or temp folder inside a Hermes home is fine; the home itself or its data folders are not.
            if (Within(w, real) && !w.Contains($"{Path.DirectorySeparatorChar}cache{Path.DirectorySeparatorChar}scratch{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                Fail($"{w} is inside {real}");
        }
        if (Directory.Exists(w) && Directory.EnumerateFileSystemEntries(w).Any() && !File.Exists(Path.Combine(w, Marker)))
            Fail($"{w} exists, isn't empty and isn't a demo world (no {Marker})");
        if (Environment.GetEnvironmentVariable("MERCURY_LIVE_GATEWAY") is { Length: > 0 }) Fail("unset MERCURY_LIVE_GATEWAY first");
    }

    /// <summary>Checked before every child process starts: its environment must point only into the world.</summary>
    public static void Env(IDictionary<string, string?> env, string world)
    {
        foreach (var key in new[] { "HOME", "HERMES_HOME", "HERMES_GATEWAY_LOCK_DIR", "XDG_STATE_HOME", "XDG_CONFIG_HOME", "XDG_CACHE_HOME", "XDG_DATA_HOME" })
            if (env.TryGetValue(key, out var v) && v is not null && !Within(Full(v), Full(world))) Fail($"{key}={v} points outside the world");
    }

    public static void Fail(string why)
    {
        Console.Error.WriteLine($"refusing: {why}");
        Environment.Exit(2);
    }
}

/// <summary>The Hermes install the demo runs (read-only use: its launcher, interpreter and code; never its home).</summary>
record HermesInstall(string Launcher, string Python, string AgentRoot, string Code)
{
    /// <summary>The launcher's own program run straight on its interpreter. The launcher is a /bin/sh script, and macOS strips
    /// DYLD_* variables when it runs a system binary, so going through it would drop the host-name interposer.</summary>
    public string[] Args(params string[] args) => ["-I", "-c", Code, .. args];

    public static HermesInstall Find(string? given)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var launcher = given ?? Environment.GetEnvironmentVariable("MERCURY_HERMES") ?? Path.Combine(home, ".hermes", "hermes-agent", ".hermes", "bin", "hermes");
        if (!File.Exists(launcher)) Guard.Fail($"no Hermes launcher at {launcher} (pass --hermes <path to hermes-agent/.hermes/bin/hermes>)");
        var text = File.ReadAllText(launcher);
        var py = Regex.Match(text, @"exec (\S+python3[\S]*) -I").Groups[1].Value;
        var root = Regex.Match(text, @"sys\.path\.insert\(0, '""'""'([^']+)'""'""'\)").Groups[1].Value;
        var code = Regex.Match(text, @"-I -c '(.*)' ""\$@""\s*$", RegexOptions.Singleline).Groups[1].Value.Replace("'\"'\"'", "'");
        if (py.Length == 0 || root.Length == 0 || code.Length == 0) Guard.Fail($"{launcher} isn't a Hermes source-install launcher");
        return new(launcher, py, root, code);
    }
}

static class Net
{
    public static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }
}

/// <summary>A tiny interposer so each process reports the demo machine's host name ("Laptop", "Studio") instead of yours.</summary>
static class Hostname
{
    const string Source = """
        #include <string.h>
        #include <stdlib.h>
        #include <unistd.h>
        #include <sys/utsname.h>
        static const char *demo(void) { const char *n = getenv("DEMO_HOSTNAME"); return n && *n ? n : "demo"; }
        static int demo_gethostname(char *name, size_t len) {
            if (len == 0) return -1;
            strncpy(name, demo(), len - 1); name[len - 1] = 0; return 0;
        }
        static int demo_uname(struct utsname *u) {
            int r = uname(u);
            if (r == 0) { strncpy(u->nodename, demo(), sizeof u->nodename - 1); u->nodename[sizeof u->nodename - 1] = 0; }
            return r;
        }
        __attribute__((used, section("__DATA,__interpose"))) static struct { const void *a, *b; } interposers[] = {
            { (const void *)demo_gethostname, (const void *)gethostname },
            { (const void *)demo_uname, (const void *)uname },
        };
        """;

    public static string Build(string world)
    {
        var dir = Path.Combine(world, "bin");
        Directory.CreateDirectory(dir);
        var c = Path.Combine(dir, "hostname.c");
        var lib = Path.Combine(dir, "hostname.dylib");
        File.WriteAllText(c, Source);
        Run.Checked("clang", ["-dynamiclib", "-O2", "-o", lib, c], null, null);
        return lib;
    }
}

static class Run
{
    public static Dictionary<string, string?> Env(Machine m, string world, string? dylib) => new()
    {
        ["HOME"] = m.Home,
        ["HERMES_HOME"] = m.HermesHome,
        ["HERMES_DISABLE_LAZY_INSTALLS"] = "1",
        ["HERMES_GATEWAY_LOCK_DIR"] = Path.Combine(m.Root, "locks"),
        ["XDG_STATE_HOME"] = Path.Combine(m.Root, "state"),
        ["XDG_CONFIG_HOME"] = Path.Combine(m.Root, "config"),
        ["XDG_CACHE_HOME"] = Path.Combine(m.Root, "cache"),
        ["XDG_DATA_HOME"] = Path.Combine(m.Root, "data"),
        ["PATH"] = "/usr/bin:/bin:/usr/sbin:/sbin",
        ["LANG"] = "en_US.UTF-8",
        ["TERM"] = "dumb",
        ["DYLD_INSERT_LIBRARIES"] = dylib,
        ["DEMO_HOSTNAME"] = m.Label,
    };

    /// <summary>Starts a process with ONLY the given environment (nothing inherited: no keys, no HERMES_*).</summary>
    public static Process Start(string file, IEnumerable<string> argv, IDictionary<string, string?>? env, string? world, string? log = null, string? cwd = null)
    {
        var psi = new ProcessStartInfo(file) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = cwd ?? "/" };
        foreach (var a in argv) psi.ArgumentList.Add(a);
        if (env is not null)
        {
            if (world is not null) Guard.Env(env, world);
            psi.Environment.Clear();
            foreach (var (k, v) in env) if (v is not null) psi.Environment[k] = v;
        }
        var p = Process.Start(psi)!;
        if (log is not null)
        {
            var w = new StreamWriter(log, append: true) { AutoFlush = true };
            p.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (w) w.WriteLine(e.Data); };
            p.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (w) w.WriteLine(e.Data); };
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
        }
        return p;
    }

    public static string Checked(string file, IEnumerable<string> argv, IDictionary<string, string?>? env, string? world)
    {
        using var p = Start(file, argv, env, world);
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) Guard.Fail($"{Path.GetFileName(file)} {string.Join(' ', argv)} failed ({p.ExitCode}): {stderr.Trim()}");
        return stdout.Result;
    }
}

/// <summary>Makes a machine's Hermes home: config, dependency environment, agents and their appearance.</summary>
static class Seed
{
    static readonly string[] Kept = ["installs", "cache"];

    public static void Reset(Machine m)
    {
        if (!Directory.Exists(m.Root)) return;
        foreach (var entry in Directory.EnumerateFileSystemEntries(m.Root))
            if (Path.GetFileName(entry) != "home") Delete(entry);
        if (Directory.Exists(m.Home))
            foreach (var entry in Directory.EnumerateFileSystemEntries(m.Home))
                if (Path.GetFileName(entry) != ".hermes") Delete(entry);
        if (Directory.Exists(m.HermesHome))
            foreach (var entry in Directory.EnumerateFileSystemEntries(m.HermesHome))
                if (!Kept.Contains(Path.GetFileName(entry))) Delete(entry);

        static void Delete(string path)
        {
            if (Directory.Exists(path) && !File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) Directory.Delete(path, true);
            else File.Delete(path);
        }
    }

    public static void Home(HermesInstall hermes, Machine m, string dylib)
    {
        var world = Path.GetDirectoryName(m.Root)!;
        Directory.CreateDirectory(m.HermesHome);
        // No credentials anywhere: the model is a local endpoint nobody listens on, so nothing can ever reach a provider.
        File.WriteAllText(Path.Combine(m.HermesHome, "config.yaml"), """
            model:
              provider: custom
              default: claude-sonnet-4.5
              base_url: http://127.0.0.1:9/v1
              api_key: demo-not-a-key
            security:
              allow_lazy_installs: false
            """);
        var env = Run.Env(m, world, null);
        if (!Directory.Exists(Path.Combine(m.HermesHome, "installs")))
        {
            Console.WriteLine($"{m.Label}: preparing Hermes's dependency environment (first run only)");
            Run.Checked(hermes.Python, hermes.Args("pm", "repair"), env, world);
        }
        foreach (var a in Demo.Agents.Where(a => a.Machine == m.Label))
        {
            if (a.Profile != "default" && !Directory.Exists(m.ProfileHome(a.Profile)))
                Run.Checked(hermes.Python, hermes.Args("profile", "create", a.Profile, "--no-alias"), env, world);
            var home = m.ProfileHome(a.Profile);
            File.WriteAllText(Path.Combine(home, "profile.yaml"),
                $"description: {a.Description}\nui_meta:\n  hermes-bots:\n    color: '{a.Color}'\n    custom: true\n" + (a.Title is { } t ? $"    title: {t}\n" : ""));
            Directory.CreateDirectory(Path.Combine(home, "mercury"));
            File.WriteAllText(Path.Combine(home, "mercury", "agent-id.json"), $"{{\"id\": \"{a.Id}\"}}\n");
            if (Demo.Souls.TryGetValue(a.Profile, out var soul)) File.WriteAllText(Path.Combine(home, "SOUL.md"), soul + "\n");
        }
    }
}

static class Serve
{
    public static async Task<Process> StartAsync(HermesInstall hermes, Machine m, string dylib)
    {
        var world = Path.GetDirectoryName(m.Root)!;
        var env = Run.Env(m, world, dylib);
        env["HERMES_DASHBOARD_SESSION_TOKEN"] = m.Token;
        var log = Path.Combine(m.Root, "serve.log");
        var p = Run.Start(hermes.Python, hermes.Args("serve", "--host", "127.0.0.1", "--port", m.Port.ToString()), env, world, log);
        Console.WriteLine($"{m.Label}: hermes serve pid {p.Id} on {m.Url}");
        using var http = Client(m);
        for (var i = 0; i < 240; i++)
        {
            if (p.HasExited) Guard.Fail($"{m.Label}: hermes serve exited ({p.ExitCode}); see {log}");
            try
            {
                var status = await http.GetFromJsonAsync<JsonObject>("/api/profiles");
                if (status?["profiles"] is JsonArray { Count: > 0 }) return p;
            }
            catch (HttpRequestException) { }
            await Task.Delay(500);
        }
        Guard.Fail($"{m.Label}: hermes serve didn't answer in 2 minutes; see {log}");
        return p;
    }

    public static async Task<Process> GatewayAsync(HermesInstall hermes, Machine m, string dylib)
    {
        var world = Path.GetDirectoryName(m.Root)!;
        var log = Path.Combine(m.Root, "gateway.log");
        var p = Run.Start(hermes.Python, hermes.Args("gateway", "run"), Run.Env(m, world, dylib), world, log);
        Console.WriteLine($"{m.Label}: hermes gateway pid {p.Id}");
        for (var i = 0; i < 120; i++)
        {
            if (p.HasExited) Guard.Fail($"{m.Label}: hermes gateway exited ({p.ExitCode}); see {log}");
            if (File.Exists(log) && File.ReadAllText(log).Contains("No messaging platforms enabled", StringComparison.Ordinal)) { await Task.Delay(2000); return p; }
            await Task.Delay(500);
        }
        Guard.Fail($"{m.Label}: hermes gateway didn't start in a minute; see {log}");
        return p;
    }

    public static HttpClient Client(Machine m)
    {
        var http = new HttpClient { BaseAddress = new Uri(m.Url), Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.Add("X-Hermes-Session-Token", m.Token);
        return http;
    }

    public static void Reap(string world)
    {
        var self = Environment.ProcessId;
        foreach (var line in Run.Checked("/bin/ps", ["-axwwE", "-o", "pid=,command="], null, null).Split('\n'))
        {
            var t = line.TrimStart();
            var sp = t.IndexOf(' ');
            if (sp <= 0 || !int.TryParse(t[..sp], out var pid) || pid == self) continue;
            if (!t.Contains($"HERMES_HOME={world}{Path.DirectorySeparatorChar}", StringComparison.Ordinal)) continue;
            try
            {
                using var proc = Process.GetProcessById(pid);
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(10_000);
                Console.WriteLine($"stopped demo process pid {pid}");
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
    }

    public static void Stop(Process p)
    {
        try
        {
            if (!p.HasExited) { p.Kill(entireProcessTree: true); p.WaitForExit(10_000); }
            Console.WriteLine($"stopped pid {p.Id}");
        }
        catch (InvalidOperationException) { }
    }
}

record Agent(string Machine, string Profile, string? Title, string Color, string Description, string Id);

/// <summary>A chat to seed: its messages are (seconds after start, role, text, tool calls / tool result).</summary>
sealed class Chat(string profile, string title, double minutesAgo)
{
    public string Profile { get; } = profile;
    public string Title { get; } = title;
    public bool Hidden { get; init; }
    public string Id { get; init; } = "";
    public DateTimeOffset Start { get; set; }
    public double MinutesAgo { get; } = minutesAgo;
    public List<JsonObject> Messages { get; } = [];
    int _call;
    double _last;

    double T(double? at) => _last = at ?? _last + 20;

    public Chat User(string text, double? at = null) { Messages.Add(Msg("user", text, at)); return this; }

    public Chat Say(string text, double? at = null)
    {
        var m = Msg("assistant", text, at);
        m["finish_reason"] = "stop";
        Messages.Add(m);
        return this;
    }

    /// <summary>An assistant turn that calls tools; each call's result follows as a tool row.</summary>
    public Chat Tools(string text, double? at, params (string Name, object Args, object? Result)[] calls)
    {
        var m = Msg("assistant", text, at);
        var list = new JsonArray();
        var results = new List<JsonObject>();
        foreach (var (name, a, result) in calls)
        {
            var id = $"call_{Title.GetHashCode() & 0xffff:x4}_{++_call}";
            list.Add(new JsonObject { ["id"] = id, ["type"] = "function", ["function"] = new JsonObject { ["name"] = name, ["arguments"] = JsonSerializer.Serialize(a) } });
            var r = Msg("tool", result is string s ? s : JsonSerializer.Serialize(result ?? (name == "message_agent" ? new { status = "queued", delivery_id = $"dlv_{id}" } : (object)new { success = true })), _last + 2);
            r["tool_call_id"] = id;
            r["tool_name"] = name;
            results.Add(r);
        }
        m["tool_calls"] = list;
        Messages.Add(m);
        Messages.AddRange(results);
        return this;
    }

    JsonObject Msg(string role, string text, double? at) => new() { ["role"] = role, ["content"] = text, ["at"] = T(at) };

    public JsonObject ToJson(DateTimeOffset now)
    {
        Start = now.AddMinutes(-MinutesAgo);
        var start = Start.ToUnixTimeMilliseconds() / 1000.0;
        var msgs = new JsonArray();
        foreach (var m in Messages)
        {
            var c = (JsonObject)m.DeepClone();
            c["ts"] = start + c["at"]!.GetValue<double>();
            c.Remove("at");
            msgs.Add(c);
        }
        return new JsonObject { ["id"] = Id, ["title"] = Title, ["hidden"] = Hidden, ["model"] = "claude-sonnet-4.5", ["cwd"] = "~/projects/tally", ["messages"] = msgs };
    }
}

/// <summary>The invented sample data: who the agents are, what they talked about, the group and the folders.</summary>
static class Demo
{
    public const string GroupId = "tally-4c1a7e";
    public const string GroupName = "Tally";
    public const string WritingFolder = "0f6c2a9e-3d4b-4a51-9a7e-5b1c8d2e4f60";
    public const string ReleaseFolder = "7a1e4c3b-9d2f-4e8a-b6c1-2f3d4e5a6b70";

    public static readonly Agent[] Agents =
    [
        new("Laptop", "default", null, "#8b5cf6", "General help on this laptop", "a1d0c0de-0000-4000-8000-000000000001"),
        new("Laptop", "coder", "Coder", "#22c55e", "Builds and tests the Tally web app", "a1d0c0de-0000-4000-8000-000000000002"),
        new("Laptop", "scribe", "Scribe", "#f59e0b", "Writes the guides and release notes", "a1d0c0de-0000-4000-8000-000000000003"),
        new("Laptop", "researcher", "Researcher", "#06b6d4", "Finds and summarises sources", "a1d0c0de-0000-4000-8000-000000000004"),
        new("Studio", "default", null, "#8b5cf6", "General help on the studio machine", "a1d0c0de-0000-4000-8000-000000000005"),
        new("Studio", "designer", "Designer", "#ec4899", "Looks after Tally's design system", "a1d0c0de-0000-4000-8000-000000000006"),
        new("Studio", "ops", "Ops", "#3b82f6", "Keeps the servers and backups healthy", "a1d0c0de-0000-4000-8000-000000000007"),
    ];

    public static readonly Dictionary<string, string> Souls = new()
    {
        ["coder"] = """
            You are Coder, the engineer on Tally, a small task-list web app (TypeScript, Node, SQLite).

            - Read the code and its tests before changing anything, and keep changes small.
            - Run the tests after every change and say what passed.
            - Ask Designer about colours and spacing, and tell Scribe when a feature needs docs.
            - Finish with what changed, what you checked, and what's left.
            """,
        ["scribe"] = """
            You are Scribe. You write Tally's user guide and release notes in plain, friendly English.
            Short sentences, one idea each, and a screenshot wherever a setting is hard to find.
            """,
        ["researcher"] = """
            You are Researcher. Find good sources, read them, and summarise what matters for Tally with links.
            Say how sure you are, and what you couldn't check.
            """,
        ["designer"] = """
            You are Designer. You look after Tally's design system: colours, type, spacing and icons.
            Every colour pair must pass WCAG AA; say the contrast ratio when you suggest one.
            """,
        ["ops"] = """
            You are Ops. You keep Tally's servers, backups and certificates healthy, and report problems before users notice.
            """,
    };

    public static readonly (string Path, string Text)[] ProjectFiles =
    [
        ("src/lib/paginate.ts", "export interface Page<T> {\n  items: T[];\n  next: string | null;\n}\n"),
        ("src/routes/tasks.ts", "export async function listTasks({ cursor, limit = 50 }: PageQuery) {\n  // ...\n}\n"),
        ("tests/tasks.test.ts", "describe('GET /tasks', () => {\n  // ...\n});\n"),
        ("docs/pagination-benchmark.md", "# Task list pagination\n\n| Tasks | Before | After |\n| --- | --- | --- |\n| 5,000 | 2.4 s | 182 ms |\n"),
    ];

    public static string Id(string profile, string machine) => Agents.First(a => a.Profile == profile && a.Machine == machine).Id;

    static int _n;
    static Chat New(string profile, string title, double minutesAgo, bool hidden = false) =>
        new(profile, title, minutesAgo) { Hidden = hidden, Id = $"demo_{++_n:d3}_{profile}" };

    // The hero chat (Laptop › Coder).
    public static readonly Chat Hero = New("coder", "Paginate the tasks API", 34)
        .User("The task list gets slow once someone has a few thousand tasks. Can you add pagination to GET /tasks and update the tests?", 0)
        .Tools("I'll read the route and its tests first.", 25,
            ("read_file", new { path = "~/projects/tally/src/routes/tasks.ts" }, new { content = "export async function listTasks() { ... }" }),
            ("read_file", new { path = "~/projects/tally/tests/tasks.test.ts" }, new { content = "describe('GET /tasks', () => { ... })" }),
            ("search_files", new { pattern = "listTasks", path = "~/projects/tally/src" }, new { matches = 3 }))
        .Tools("", 70,
            ("write_file", new { path = "~/projects/tally/src/lib/paginate.ts", content = "export interface Page<T> {\n  items: T[];\n  next: string | null;\n}\n\nexport function paginate<T extends { id: string }>(rows: T[], limit: number): Page<T> {\n  const items = rows.slice(0, limit);\n  return { items, next: rows.length > limit ? items[items.length - 1].id : null };\n}\n" }, new { success = true, path = "~/projects/tally/src/lib/paginate.ts" }),
            ("patch", new { path = "~/projects/tally/src/routes/tasks.ts", old_string = "export async function listTasks() {\n  return db.tasks.findMany();\n}", new_string = "export async function listTasks({ cursor, limit = 50 }: PageQuery) {\n  const rows = await db.tasks.findMany({\n    where: cursor ? { id: { gt: cursor } } : undefined,\n    orderBy: { id: 'asc' },\n    take: Math.min(limit, 200) + 1,\n  });\n  return paginate(rows, Math.min(limit, 200));\n}" }, new { success = true }),
            ("patch", new { path = "~/projects/tally/tests/tasks.test.ts", old_string = "it('lists tasks', async () => {", new_string = "it('returns the first page and a cursor', async () => {\n  await seedTasks(120);\n  const res = await api.get('/tasks?limit=50');\n  expect(res.body.items).toHaveLength(50);\n  expect(res.body.next).toBeTruthy();\n});\n\nit('lists tasks', async () => {" }, new { success = true }))
        .Tools("", 110,
            ("terminal", new { command = "npm test -- tasks" }, new { output = "PASS  tests/tasks.test.ts\n  GET /tasks\n    ✓ returns the first page and a cursor (41 ms)\n    ✓ lists tasks (12 ms)\n\nTests: 14 passed, 14 total", exit_code = 0 }))
        .Say("""
            `GET /tasks` now returns one page at a time, with a cursor for the next page:

            ```ts
            const page = await listTasks({ cursor: req.query.cursor, limit: 50 });
            res.json({ items: page.items, next: page.next });
            ```

            | Query | Default | Notes |
            | --- | --- | --- |
            | `limit` | 50 | capped at 200 |
            | `cursor` | none | the `next` value from the previous page |

            - **Stable order:** pages are ordered by id, so new tasks never shift a page you're reading.
            - **Tests:** a new case covers the first page and its cursor; all 14 pass.

            I saved the timings to ~/projects/tally/docs/pagination-benchmark.md. The pattern follows [Prisma's cursor pagination guide](https://www.prisma.io/docs/orm/prisma-client/queries/pagination).

            The web client still asks for everything. Want me to switch the task list to infinite scroll next, using the [Intersection Observer API](https://developer.mozilla.org/en-US/docs/Web/API/Intersection_Observer_API)?
            """, 150);

    static readonly string Palette = "Dark palette: background #14161c, surfaces #1d2029, text #e6e8ee, accent #7c9cff. Every pair passes WCAG AA (the lowest is 7.2:1). Keep focus rings 2 px in the accent colour so they stay visible on both themes.";
    static readonly string ToScribe = "Dark mode lands in 1.2: Settings › Appearance › Theme, with Light, Dark and System. Please add it to the user guide.";
    static readonly string ToDesigner = "I'm adding a dark mode toggle to Tally's Settings page. Which background, surface, text and accent colours should the dark theme use?";

    // Coder's Bot Chat: the group conversation's first thread lives here and in Designer's and Scribe's Bot Chats.
    public static readonly Chat CoderBot = New("coder", "Bot Chat", 75, hidden: true)
        .User("[Via Tally group]\nPlease add a dark mode toggle to Settings. Check the colours with Designer first.", 0)
        .Tools("Asked Designer for the dark palette; I'll build the toggle with it as soon as it arrives.", 30,
            ("message_agent", new { target = "studio/designer", message = ToDesigner, expects_reply = true }, null))
        .User("Message from 🤖 Designer (@designer): " + Palette, 85)
        .Tools("", 100,
            ("patch", new { path = "~/projects/tally/src/styles/theme.css", old_string = ":root {", new_string = ":root[data-theme='dark'] {\n  --bg: #14161c;\n  --surface: #1d2029;\n  --text: #e6e8ee;\n  --accent: #7c9cff;\n}\n\n:root {" }, new { success = true }))
        .Tools("", 130,
            ("message_agent", new { target = "laptop/scribe", message = ToScribe, expects_reply = false }, null))
        .Say("Dark mode is in: a **Theme** switch under Settings › Appearance with Light, Dark and System, using Designer's palette. Scribe is adding it to the guide.", 140)
        .User("[Via Tally group]\nNice. Can you also check the task list scrolls smoothly with 5,000 tasks?", 3000)
        .Tools("", 3040,
            ("terminal", new { command = "npm run bench -- --tasks 5000" }, new { output = "first paint 182 ms, scroll 60 fps", exit_code = 0 }))
        .Say("With 5,000 tasks the list paints in 182 ms and scrolls at 60 fps now that pages load 50 at a time.", 3200);

    public static readonly Chat DesignerBot = New("designer", "Bot Chat", 75, hidden: true)
        .User("Message from 🤖 Coder (@coder): " + ToDesigner, 35)
        .Tools("", 80, ("message_agent", new { target = "laptop/coder", message = Palette, expects_reply = false }, null))
        .Say("Sent Coder the dark palette.", 85);

    public static readonly Chat ScribeBot = New("scribe", "Bot Chat", 75, hidden: true)
        .User("Message from 🤖 Coder (@coder): " + ToScribe, 135)
        .Tools("", 150,
            ("patch", new { path = "~/projects/tally/docs/guide.md", old_string = "## Settings", new_string = "## Settings\n\n### Dark mode\n\nOpen **Settings › Appearance › Theme** and pick Light, Dark or System." }, new { success = true }))
        .Say("Added a Dark mode section to the guide.", 165);

    public static readonly Chat[] Laptop =
    [
        Hero, CoderBot, ScribeBot,
        New("coder", "Fix the flaky login test", 60 * 5).User("The login test fails about one run in ten on CI. Can you find out why?", 0).Say("It races the session cookie: the test checks the redirect before the cookie is set. I made it wait for the `Set-Cookie` header; 50 runs in a row pass now.", 300),
        New("coder", "Bump dependencies for 1.2", 60 * 26).User("Update our dependencies before the 1.2 release.", 0).Say("Updated 14 packages. Two had breaking changes (the router and the date library); both are fixed and the tests pass.", 600),
        New("coder", "Add a dark mode toggle", 60 * 3).User("Add a theme switch to the settings page.", 0).Say("Added **Settings › Appearance › Theme** with Light, Dark and System. The choice is saved per user.", 400),
        New("coder", "Set up CI on GitHub Actions", 60 * 49).User("Set up CI that runs lint and tests on every pull request.", 0).Say("Added `.github/workflows/ci.yml`: lint, type check and tests on Node 20 and 22. A run takes about 2 minutes.", 500),
        New("scribe", "Draft the getting-started guide", 60 * 2).User("Write a getting-started guide for new Tally users.", 0).Say("Drafted `docs/guide.md`: install, your first list, sharing a list and keyboard shortcuts. About a five-minute read.", 600),
        New("scribe", "Write the 1.2 release notes", 60 * 20).User("Draft release notes for 1.2.", 0).Say("Here's a draft: dark mode, faster task lists that load 50 tasks at a time, and a new getting-started guide.", 300),
        New("researcher", "Compare SQLite and Postgres for Tally", 60 * 8).User("Should Tally move from SQLite to Postgres?", 0).Say("Not yet. SQLite handles Tally's load comfortably up to about 100 writes per second; Postgres pays off once several servers share one database.", 900),
        New("researcher", "Summarise the WCAG contrast rules", 60 * 30).User("Summarise the colour contrast rules we need to meet.", 0).Say("WCAG 2.2 AA asks for 4.5:1 for body text and 3:1 for large text and UI controls such as focus rings.", 400),
        New("default", "Plan a weekend in Lisbon", 60 * 72).User("Plan a relaxed weekend in Lisbon.", 0).Say("Day one: Alfama and the castle in the morning, a long lunch, sunset at a miradouro. Day two: Belém and the riverside.", 300),
    ];

    public static readonly Chat[] Studio =
    [
        DesignerBot,
        New("designer", "Dark theme palette", 60 * 4).User("Propose a dark palette for Tally that keeps our accent colour.", 0).Say("Background #14161c, surfaces #1d2029, text #e6e8ee and accent #7c9cff. Every pair passes WCAG AA.", 500),
        New("designer", "Icons for the sidebar", 60 * 28).User("We need icons for Inbox, Today, Upcoming and Projects.", 0).Say("Four 20 px line icons with a 1.5 px stroke, exported as one SVG sprite.", 400),
        New("ops", "Nightly backup check", 60 * 9).User("Check last night's database backup.", 0).Say("The 02:00 backup finished in 3 min 12 s (412 MB) and a test restore succeeded.", 200),
        New("ops", "Renew the TLS certificates", 60 * 52).User("The certificates expire next week. Renew them.", 0).Say("Renewed both certificates; they're valid for another 90 days and auto-renewal is now on.", 300),
    ];

    /// <summary>Chats, folders, the collab group: everything except the schedules (which go through the running gateway).</summary>
    public static void Write(HermesInstall hermes, Machine laptop, Machine studio, DateTimeOffset now, string dylib)
    {
        foreach (var (m, chats) in new[] { (laptop, Laptop), (studio, Studio) })
        {
            var spec = new JsonObject
            {
                ["profiles"] = new JsonArray([.. chats.GroupBy(c => c.Profile).Select(g => (JsonNode)new JsonObject
                {
                    ["home"] = m.ProfileHome(g.Key),
                    ["sessions"] = new JsonArray([.. g.Select(c => (JsonNode)c.ToJson(now))]),
                })]),
            };
            var specFile = Path.Combine(m.Root, "chats.json");
            File.WriteAllText(specFile, spec.ToJsonString());
            var seedFile = Path.Combine(m.Root, "seed_chats.py");
            File.WriteAllText(seedFile, SeedPy);
            var world = Path.GetDirectoryName(m.Root)!;
            // Hermes's own interpreter and bootstrap, so the rows go in through Hermes's store API with its schema.
            var boot = $"import sys; sys.path.insert(0, {Py(hermes.AgentRoot)}); sys._hermes_pin_default_home = True; import hermes_bootstrap, runpy; sys.argv = ['seed', {Py(specFile)}]; runpy.run_path({Py(seedFile)}, run_name='__main__')";
            Console.Write(Run.Checked(hermes.Python, ["-I", "-W", "ignore::DeprecationWarning", "-c", boot], Run.Env(m, world, null), world));
        }

        // Agent folders (Laptop): Scribe and Researcher in "Writing"; Coder stays loose.
        WriteMercuryFile(laptop, "agent-folders.json", new JsonObject
        {
            ["version"] = 1,
            ["folders"] = new JsonArray(new JsonObject { ["id"] = WritingFolder, ["name"] = "Writing", ["members"] = new JsonArray(Id("scribe", "Laptop"), Id("researcher", "Laptop")) }),
        });
        // A chat folder in Coder: the release chores.
        WriteMercuryFile(laptop, "chat-folders.json", new JsonObject
        {
            ["version"] = 1,
            ["agents"] = new JsonObject
            {
                [Id("coder", "Laptop")] = new JsonObject
                {
                    ["folders"] = new JsonArray(new JsonObject
                    {
                        ["id"] = ReleaseFolder, ["name"] = "Release 1.2",
                        ["chats"] = new JsonArray([.. Laptop.Where(c => c.Title is "Fix the flaky login test" or "Bump dependencies for 1.2").Select(c => (JsonNode)c.Id)]),
                    }),
                },
            },
        });

        // The collab group, homed on Laptop (Mercury mirrors it to Studio on its first sync).
        var group = $"""
            ---
            id: {GroupId}
            home: Laptop
            group: {GroupName}
            goal: Ship Tally 1.2 with dark mode, faster task lists and a new guide.
            max_exchanges: 8
            members:
              - profile: coder
                machine: Laptop
                tags: [macos, arm64, node]
                reach: laptop/coder
                agent_id: {Id("coder", "Laptop")}
              - profile: scribe
                machine: Laptop
                tags: [macos, arm64]
                reach: laptop/scribe
                agent_id: {Id("scribe", "Laptop")}
              - profile: designer
                machine: Studio
                tags: [linux, x64, gpu]
                reach: studio/designer
                agent_id: {Id("designer", "Studio")}
            ---

            # Collaboration group: {GroupName}

            Coder owns the code, Scribe the guides and release notes, Designer the look. Ask each other directly, and send results back with expects_reply=false.

            ## Board
            ### laptop/coder
            - Now: task list pagination, then infinite scroll
            - Done: dark mode toggle

            ### laptop/scribe
            - Now: getting-started guide (dark mode section added)

            ### studio/designer
            - Now: sidebar icons
            - Done: dark theme palette
            """;
        var dir = Path.Combine(laptop.HermesHome, "mercury", "groups", GroupId);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "group.md"), group + "\n");
        File.WriteAllText(Path.Combine(dir, "meta.json"), new JsonObject
        {
            ["id"] = GroupId, ["rev"] = 1,
            ["updated_by"] = new JsonObject { ["instance_id"] = "5e1f0c2a-demo-4c1a-9e2b-000000000001", ["instance_name"] = "Mercury on Laptop" },
            ["updated_at"] = now.AddDays(-2).ToString("O"), ["stamp_of_group_md"] = null, ["boards"] = new JsonObject(), ["home_since_rev"] = 1,
        }.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
    }

    static void WriteMercuryFile(Machine m, string name, JsonObject body)
    {
        Directory.CreateDirectory(Path.Combine(m.HermesHome, "mercury"));
        File.WriteAllText(Path.Combine(m.HermesHome, "mercury", name), body.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n");
    }

    /// <summary>Coder's and Ops's scheduled jobs, made through Hermes's own cron route. Their next runs are hours away.</summary>
    public static async Task SchedulesAsync(Machine m)
    {
        (string Profile, string Name, string Schedule, string Prompt)[] jobs = m.Label == "Laptop"
            ? [("coder", "Nightly test run", "0 2 * * *", "Run the full test suite and report failures."),
               ("coder", "Weekly dependency check", "0 9 * * 1", "List outdated dependencies and open a summary.")]
            : [("ops", "Backup check", "30 6 * * *", "Check last night's backup and test a restore.")];
        using var http = Serve.Client(m);
        var existing = new HashSet<string>();
        foreach (var profile in jobs.Select(j => j.Profile).Distinct())
        {
            var list = await http.GetFromJsonAsync<JsonNode>($"/api/cron/jobs?profile={profile}");
            foreach (var j in (list as JsonArray) ?? (list?["jobs"] as JsonArray) ?? []) existing.Add($"{profile}/{j?["name"]}");
        }
        foreach (var (profile, name, schedule, prompt) in jobs)
        {
            if (existing.Contains($"{profile}/{name}")) continue;
            var r = await http.PostAsJsonAsync($"/api/cron/jobs?profile={profile}", new { name, schedule, prompt, deliver = "local" });
            if (!r.IsSuccessStatusCode) Guard.Fail($"{m.Label}: cron create failed: {(int)r.StatusCode} {await r.Content.ReadAsStringAsync()}");
        }
    }

    static string Py(string s) => JsonSerializer.Serialize(s);

    // Runs inside Hermes's interpreter: creates each chat through hermes_state.SessionDB (Hermes's store API, so every column
    // and index is Hermes's own), then dates the rows to the times the script chose.
    const string SeedPy = """
        import json, sqlite3, sys
        from pathlib import Path
        from hermes_state import SessionDB

        spec = json.loads(Path(sys.argv[1]).read_text())
        KEEP = ("tool_name", "tool_calls", "tool_call_id", "finish_reason")
        for prof in spec["profiles"]:
            db_path = Path(prof["home"]) / "state.db"
            db = SessionDB(db_path)
            try:
                for s in prof["sessions"]:
                    db.create_session(s["id"], "gui", model=s["model"], cwd=s["cwd"])
                    for m in s["messages"]:
                        db.append_message(s["id"], m["role"], m["content"], timestamp=m["ts"], **{k: m[k] for k in KEEP if k in m})
                    db.set_session_title(s["id"], s["title"])
            finally:
                db.close()
            con = sqlite3.connect(db_path)
            try:
                for s in prof["sessions"]:
                    first, last = s["messages"][0]["ts"], s["messages"][-1]["ts"]
                    con.execute("UPDATE sessions SET started_at=?, last_activity_at=?, ended_at=NULL, hidden=?, last_read_at=? WHERE id=?",
                                (first - 2, last, 1 if s["hidden"] else 0, last + 1, s["id"]))
                con.commit()
            finally:
                con.close()
            print(f"  seeded {len(prof['sessions'])} chats in {Path(prof['home']).name}")
        """;
}

/// <summary>A headless Mercury pointed at the demo world: Laptop as this device, Studio as a remote.</summary>
sealed class MercuryApp(string exe, string world, Machine laptop, Machine studio, string dylib)
{
    string Data => Path.Combine(world, "mercury-data");
    string Home => Path.Combine(world, "mercury-home");

    public static MercuryApp Prepare(string repo, string world, Machine laptop, Machine studio, string dylib, bool noBuild)
    {
        if (!noBuild) Run.Checked("dotnet", ["build", Path.Combine(repo, "src", "Mercury.App"), "-v", "q", "-nologo"], null, null);
        var exe = Path.Combine(repo, "src", "Mercury.App", "bin", "Debug", "net10.0", "Mercury.app", "Contents", "MacOS", "Mercury");
        if (!File.Exists(exe)) Guard.Fail($"no Mercury build at {exe}");
        var app = new MercuryApp(exe, world, laptop, studio, dylib);
        Directory.CreateDirectory(app.Data);
        Directory.CreateDirectory(app.Home);
        // The files the hero chat names (~/projects/tally/…), so their rows open instead of reading as missing.
        foreach (var (rel, text) in Demo.ProjectFiles)
        {
            var path = Path.Combine(app.Home, "projects", "tally", rel);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
        }
        // The remotes registry Mercury reads from HERMES_HOME (as Hermes desktop writes it): Studio by token.
        File.WriteAllText(Path.Combine(laptop.HermesHome, "gateway-connections.json"), new JsonObject
        {
            ["version"] = 2, ["primary"] = "local",
            ["connections"] = new JsonArray(
                new JsonObject { ["id"] = "local", ["kind"] = "local", ["label"] = "This device" },
                new JsonObject
                {
                    ["id"] = studio.Id, ["kind"] = "remote", ["label"] = studio.Label, ["url"] = studio.Url, ["authMode"] = "token",
                    ["token"] = new JsonObject { ["encoding"] = "plain", ["value"] = studio.Token },
                }),
        }.ToJsonString());
        return app;
    }

    void WriteState(Shot shot)
    {
        var tabs = new JsonArray();
        Guid? active = null;
        foreach (var t in shot.Tabs)
        {
            var id = Guid.NewGuid();
            var gw = t.Machine == "Studio" ? studio.Id : laptop.Id;
            tabs.Add(new JsonObject
            {
                ["Id"] = id, ["Profile"] = t.Profile ?? "default", ["Title"] = t.Title, ["Draft"] = "", ["Gateway"] = gw, ["Group"] = t.Group,
                ["Session"] = t.SessionId is null ? null : new JsonObject { ["Profile"] = t.Profile, ["SessionId"] = t.SessionId, ["Gateway"] = gw },
            });
            if (t.Active) active = id;
        }
        File.WriteAllText(Path.Combine(Data, "tabs.json"), new JsonObject { ["Tabs"] = tabs, ["ActiveId"] = active }.ToJsonString());

        var layoutPath = Path.Combine(Data, "layout.json");
        var layout = File.Exists(layoutPath) ? JsonNode.Parse(File.ReadAllText(layoutPath)) as JsonObject ?? [] : [];
        layout["ChatsWidth"] = 300;
        layout["PreviewCollapsed"] = true;
        layout["PreviewWidth"] = 400;
        layout["Section"] = 0;
        layout["ChatsCollapsed"] = false;
        layout["InstanceName"] = "Mercury on Laptop";
        layout["ProfileExpansion"] = new JsonObject
        {
            ["default"] = false, ["coder"] = true, ["scribe"] = false, ["researcher"] = false,
            [$"{studio.Id}/default"] = false, [$"{studio.Id}/designer"] = false, [$"{studio.Id}/ops"] = false,
        };
        // The demo gateways run under no service supervisor; that warning is real but not what the pictures are about.
        var until = DateTimeOffset.UtcNow.AddHours(12).ToUnixTimeSeconds();
        layout["SnoozedGatewayWarnings"] = new JsonObject { [$"no-service:{laptop.Id}"] = until, [$"no-service:{studio.Id}"] = until };
        layout["FolderOpen"] = new JsonObject
        {
            [$"local/{Demo.WritingFolder}"] = false, [$"local/{Demo.ReleaseFolder}"] = true, [$"@group/{Demo.GroupId}"] = true,
        };
        File.WriteAllText(layoutPath, layout.ToJsonString());
    }

    Dictionary<string, string?> Env() => new()
    {
        ["HOME"] = Home,
        ["HERMES_HOME"] = laptop.HermesHome, // where Mercury reads the remotes registry
        ["PATH"] = "/usr/bin:/bin:/usr/sbin:/sbin",
        ["LANG"] = "en_US.UTF-8",
        ["DOTNET_ROOT"] = Environment.GetEnvironmentVariable("DOTNET_ROOT") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet"),
        ["MERCURY_GATEWAY_TOKEN"] = laptop.Token,
        ["DYLD_INSERT_LIBRARIES"] = dylib,
        ["DEMO_HOSTNAME"] = laptop.Label,
    };

    async Task<string> RunAsync(string script, string capture)
    {
        string[] argv = ["--headless", "--data-dir", Data, "--gateway-url", laptop.Url, "--remotes", "--capture", capture, "--capture-js", script];
        var env = Env();
        Guard.Env(env, world);
        using var p = Run.Start(exe, argv, env, world, cwd: world);
        Console.WriteLine($"  mercury pid {p.Id}");
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(TimeSpan.FromMinutes(4))) { p.Kill(entireProcessTree: true); Guard.Fail("Mercury didn't finish in 4 minutes"); }
        var output = await stdout + await stderr;
        Directory.CreateDirectory(Path.Combine(world, "logs"));
        File.WriteAllText(Path.Combine(world, "logs", Path.GetFileNameWithoutExtension(capture) + ".log"), output);
        var said = string.Join("\n", output.Split('\n').Where(l => l.StartsWith("CAPTURE", StringComparison.Ordinal)));
        Console.WriteLine("  " + said.Replace("\n", "\n  "));
        return said;
    }

    /// <summary>The first run installs Mercury's plugin on both machines (Mercury's own Install button) and lets the group store sync.</summary>
    public async Task SetupAsync()
    {
        Console.WriteLine("setup: Mercury plugin and group store");
        // Each member's Bot Chat is opened once here: until a chat has been resumed, the gateway's roster leaves it out
        // of canonical_session, and the group's Conversation (built from the members' Bot Chats) would stay empty.
        WriteState(new Shot("setup",
        [
            new Tab("Laptop", "coder", Demo.Hero.Id, Demo.Hero.Title, true),
            new Tab("Laptop", "coder", Demo.CoderBot.Id, "Bot Chat"),
            new Tab("Laptop", "scribe", Demo.ScribeBot.Id, "Bot Chat"),
            new Tab("Studio", "designer", Demo.DesignerBot.Id, "Bot Chat"),
        ], ""));
        var said = await RunAsync($"@@size {Shots.Width} {Shots.Height}@@\n" + Js.Prelude + """
            (async () => {
              const log = [];
              // The install buttons live in the Updates window; a blocked machine shows one line in the panel until it's done.
              const blocked = () => document.querySelectorAll('[data-update-line][data-line=blocked], [data-plugin-gate]').length;
              for (let i = 0; i < 120; i++) {
                if (blocked() && !document.querySelector('[data-updates-window]')) document.querySelector('[data-updates-row]')?.click();
                document.querySelectorAll('[data-updates-window] [data-action=gate-install]').forEach(b => { if (!b.dataset.clicked) { b.dataset.clicked = 1; b.click(); log.push('install'); } });
                if (i > 20 && blocked() === 0 && document.querySelectorAll('[data-profile]').length >= 5) break;
                await wait(500);
              }
              document.querySelector('[data-updates-window] [data-action=close-updates]')?.click();
              await wait(300);
              for (const tab of document.querySelectorAll('.tab')) { tab.click(); await wait(1500); }
              await wait(6000);
              log.push('gates:' + blocked());
              return log.join(' ');
            })()
            """, Path.Combine(world, "setup.png"));
        if (!said.Contains("gates:0")) Guard.Fail("the plugin gate didn't open on every machine");
    }

    public async Task CaptureAsync(Shot shot, string file)
    {
        Console.WriteLine($"shot {shot.Name}");
        WriteState(shot);
        var said = await RunAsync($"@@size {Shots.Width} {Shots.Height}@@\n" + Js.Prelude + shot.Script, file);
        if (!said.Contains($"-> {file}")) Guard.Fail($"shot {shot.Name} wasn't written");
        if (said.Contains("PROBLEM")) Guard.Fail($"shot {shot.Name}: {said}");
    }
}

record Tab(string Machine, string? Profile, string? SessionId, string Title, bool Active = false, string? Group = null);

record Shot(string Name, Tab[] Tabs, string Script);

static class Shots
{
    public const int Width = 1440, Height = 900;

    static Tab[] Common(bool heroActive = true, bool groupActive = false) =>
    [
        new("Laptop", "coder", Demo.Hero.Id, Demo.Hero.Title, heroActive),
        new("Laptop", "scribe", Demo.Laptop.First(c => c.Title == "Draft the getting-started guide").Id, "Draft the getting-started guide"),
        new("Studio", "designer", Demo.Studio.First(c => c.Title == "Dark theme palette").Id, "Dark theme palette"),
        new("Laptop", null, null, Demo.GroupName, groupActive, Demo.GroupId),
    ];

    public static IEnumerable<Shot> All(Machine laptop, Machine studio) =>
    [
        new("hero", Common(), Js.Ready("dark") + "return finish();})()"),
        new("command-center", Common(), Js.Ready("dark") + """
            mercuryPalette.toggle();
            const input = await until(() => document.querySelector('#palette-input'));
            input.value = 'dark'; input.dispatchEvent(new Event('input', { bubbles: true }));
            await until(() => [...document.querySelectorAll('.palette-row')].some(r => /Studio/.test(r.textContent)) && document.querySelectorAll('.palette-row').length > 4, 30000);
            await wait(2500);
            return finish();})()
            """),
        new("overview", Common(), Js.Ready("dark") + """
            document.querySelector('.tab-overview').click();
            await until(() => document.querySelector('[data-section=items] .ov-item'), 20000);
            await wait(2500);
            return finish();})()
            """),
        new("group", Common(heroActive: false, groupActive: true), Js.Ready("dark") + """
            document.querySelector('[data-group-tab=conversation]')?.click();
            // The demo machines run without peer links (they'd need each gateway's API server opened), so the composer's
            // "Not linked" hint is hidden in this one picture.
            for (const b of document.querySelectorAll('button')) if (/^Not linked/.test(b.textContent.trim())) b.style.visibility = 'hidden';
            await until(() => document.querySelectorAll('.group-thread').length > 0, 30000);
            await wait(1500);
            // Older finished threads start folded; open them so the bot-to-bot messages show.
            document.querySelectorAll('[data-action=thread-expand]').forEach(b => b.click());
            await wait(2000);
            return finish();})()
            """),
        new("agent-settings", Common(), Js.Ready("dark") + """
            document.querySelector('#rail-agents').click();
            const card = await until(() => document.querySelector('.agent-card[data-agent=coder]'), 20000);
            card.click();
            await until(() => document.querySelector('#agent-rename'), 20000);
            await wait(3000);
            return finish();})()
            """),
        new("hero-light", Common(), Js.Ready("light") + "return finish();})()"),
    ];
}

/// <summary>Page scripts the captures share.</summary>
static class Js
{
    public const string Prelude = """
        const wait = ms => new Promise(r => setTimeout(r, ms));
        async function until(f, ms = 15000) { const t = Date.now(); while (Date.now() - t < ms) { try { const v = f(); if (v) return v; } catch {} await wait(150); } return null; }
        function scheme(mode) {
          // The theme follows the OS; pin it for the picture by switching the stylesheet's colour-scheme blocks on or off.
          const walk = rules => { for (const r of rules) {
            if (r.media && /prefers-color-scheme/.test(r.media.mediaText)) {
              r.__orig ??= r.media.mediaText;
              const light = /light/.test(r.__orig);
              r.media.mediaText = (light === (mode === 'light')) ? 'all' : 'not all';
            }
            if (r.cssRules) walk(r.cssRules);
          } };
          for (const s of document.styleSheets) { try { walk(s.cssRules); } catch {} }
        }
        function problems() {
          const bad = [];
          const text = document.body.innerText;
          for (const w of ["can't reach", "Couldn't", 'Loading', 'Checking the Mercury plugin', 'needs its plugin', 'offline', '1970']) if (text.includes(w)) bad.push(w);
          document.querySelectorAll('[data-machine-health], [data-update-dot]').forEach(m => bad.push('mark ' + (m.dataset.machineHealth || m.dataset.updateDot) + ': ' + m.title));
          return bad;
        }
        """;

    /// <summary>Opens the script: waits for both machines, the chats, the group and the transcript; pins the theme.</summary>
    public static string Ready(string mode) => """
        (async () => {
          scheme('MODE');
          const finish = () => { scheme('MODE'); const p = problems(); return p.length ? 'PROBLEM ' + p.join(', ') : 'ok'; };
          await until(() => !document.querySelector('[data-plugin-gate]') && document.querySelectorAll('.device-header[data-device]').length >= 2 && document.querySelectorAll('[data-profile]').length >= 5, 60000);
          await until(() => !/Loading groups/.test(document.body.innerText), 60000);
          await until(() => document.querySelector('.tabpane.active .message, .tabpane.active [data-group-page]'), 30000);
          await wait(2500);
          scheme('MODE');
          // The demo machines run without peer links (README: What is staged), so the group row's broken-link mark is hidden.
          document.querySelectorAll('[data-group-link-problem]').forEach(m => m.style.visibility = 'hidden');

        """.Replace("MODE", mode);
}

static class Png
{
    public static void Optimise(string file)
    {
        var before = new FileInfo(file).Length;
        foreach (var dir in new[] { "/opt/homebrew/bin", "/usr/local/bin" })
        {
            var quant = Path.Combine(dir, "pngquant");
            if (File.Exists(quant)) { Run.Checked(quant, ["--force", "--skip-if-larger", "--strip", "--quality", "85-98", "--output", file, file], null, null); break; }
        }
        Console.WriteLine($"  {Path.GetFileName(file)}: {before / 1024} KB -> {new FileInfo(file).Length / 1024} KB");
    }
}
