using Mercury.Core.Chat;
using Mercury.Core.Gateway;
using Mercury.Core.Gateway.Health;
using Mercury.Core.Groups.Store;
using Mercury.Core.Plugin;
using Mercury.Core.Tabs;
using Riftway;

namespace Mercury.App;

/// <summary>
/// The self-check's Mercury plugin steps, on FAKE machines only. Every machine is a plugin-ready fake (<see cref="ReadyMachine"/>) so
/// the rest of the self-check runs as before; this step swaps a fake that lacks the plugin in for This device and checks the gate:
/// the chats panel shows the setup card (each agent and what it lacks) instead of its agents, a new chat there gets no session, the
/// machine menu's New chat waits, Install opens the inline confirm listing each agent and writes nothing until confirmed, then writes
/// the files, turns the plugin on for each agent and opens the gate. Then the smooth update: an out-of-date fake updates from one confirm
/// that already says the gateway restarts, waits while its agents work, restarts once they stop and clears its result by itself; Update
/// all covers two more fakes side by side with a line each; automatic updates are off by default. No real machine is read or written,
/// and no real gateway is restarted.
/// </summary>
internal static class SelfCheckPlugin
{
    /// <summary>A machine whose every agent has this build's plugin, turned on (files in memory; the switch and restart do nothing).</summary>
    internal sealed class ReadyMachine(GatewayHost host) : IPluginMachine
    {
        private readonly MemoryMachineFiles _files = new("/check/hermes");

        public IMachineFiles Files => _files;

        public Task<IReadOnlyList<PluginProfile>> ProfilesAsync(CancellationToken ct)
        {
            // The agents Mercury shows (or the default one before the list is in), each with a current copy.
            var names = host.Chats?.Catalog?.Profiles.Select(p => p.Profile.Name).ToList() is { Count: > 0 } listed ? listed : ["default"];
            var profiles = names.Select(n => new PluginProfile(n, $"/check/hermes/profiles/{n}")).ToList();
            foreach (var p in profiles) _files.Put(PluginPaths.File(p.Home, "plugin.yaml"), MercuryPluginPackage.Files[0].Text);
            return Task.FromResult<IReadOnlyList<PluginProfile>>(profiles);
        }

        public Task<bool> IsOnAsync(string profile, CancellationToken ct) => Task.FromResult(true);

        public Task<bool> EnableAsync(string profile, CancellationToken ct) => Task.FromResult(false);

        public Task<GatewayFacts> GatewayAsync(CancellationToken ct) => Task.FromResult(new GatewayFacts());

        public Task RestartAsync(CancellationToken ct) => Task.CompletedTask;
    }

    /// <summary>A machine without the plugin: two agents, in-memory files, a recording switch (the second agent needs a gateway restart to
    /// load it) and a restart that only counts and leaves the gateway with its old pid, as a Windows machine that never starts a new one.</summary>
    private sealed class MissingMachine : IPluginMachine
    {
        public MemoryMachineFiles Memory { get; } = new("/home/check/.hermes");
        public IMachineFiles Files => Memory;
        public List<string> Enabled { get; } = [];
        public int Restarts { get; private set; }

        public Task<IReadOnlyList<PluginProfile>> ProfilesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PluginProfile>>([new("default", "/home/check/.hermes"), new("scribe", "/home/check/.hermes/profiles/scribe")]);

        public Task<bool> IsOnAsync(string profile, CancellationToken ct) => Task.FromResult(Enabled.Contains(profile));

        public Task<bool> EnableAsync(string profile, CancellationToken ct)
        {
            Enabled.Add(profile);
            return Task.FromResult(profile == "scribe");
        }

        public Task<GatewayFacts> GatewayAsync(CancellationToken ct) =>
            Task.FromResult(new GatewayFacts { ServiceKind = "windows", GatewayPid = 7 });

        public Task RestartAsync(CancellationToken ct)
        {
            Restarts++;
            return Task.CompletedTask;
        }
    }

    /// <summary>A machine whose agents have an older plugin: in-memory files, a switch that needs nothing, agents that work while
    /// <see cref="Busy"/> is set (Hermes's work list names them), and a restart that brings up a gateway with a new pid, or none at all
    /// when it has no service.</summary>
    internal sealed class OutdatedMachine(string home, bool service = true) : IPluginMachine
    {
        public MemoryMachineFiles Memory { get; } = Seeded(home);
        public IMachineFiles Files => Memory;
        public volatile bool Busy;
        public int Restarts { get; private set; }
        private int _pid = 100;

        private static MemoryMachineFiles Seeded(string home)
        {
            var files = new MemoryMachineFiles(home);
            foreach (var p in new[] { home, home + "/profiles/scribe" }) files.Put(PluginPaths.File(p, "plugin.yaml"), "name: mercury\nversion: \"0.0.1\"\n");
            return files;
        }

        public Task<IReadOnlyList<PluginProfile>> ProfilesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PluginProfile>>([new("default", home), new("scribe", home + "/profiles/scribe")]);

        public Task<bool> IsOnAsync(string profile, CancellationToken ct) => Task.FromResult(true);

        public Task<bool> EnableAsync(string profile, CancellationToken ct) => Task.FromResult(false);

        public Task<GatewayFacts> GatewayAsync(CancellationToken ct) => Task.FromResult(new GatewayFacts
        {
            Supervision = service ? GatewaySupervision.Installed : GatewaySupervision.None, ServiceKind = service ? "launchd" : null, GatewayPid = _pid,
        });

        public Task RestartAsync(CancellationToken ct)
        {
            Restarts++;
            _pid++;
            return Task.CompletedTask;
        }

        public Task<Mercury.Core.Updates.ActiveWork?> ActiveWorkAsync(CancellationToken ct) => Task.FromResult<Mercury.Core.Updates.ActiveWork?>(
            new(Busy ? [new("chat", "Fix login", "default", false), new("cron", "Nightly digest", "default", false)] : []));
    }

    /// <summary>A fake machine for the robust Update all: two agents at an old version, a check that can be held (a slow machine), a first
    /// install step that can be held, and a gateway whose api_server stays parked ("address already in use") for its first
    /// <see cref="ParkRestarts"/> restarts. Restarts and finished installs go to a shared list, so the order across machines can be read.</summary>
    private sealed class RobustMachine(string home, string label, List<string> events) : IPluginMachine
    {
        private readonly string[] _profiles = [home, home + "/profiles/scribe"];
        private int _enables;

        public MemoryMachineFiles Memory { get; } = SeededOld(home);
        public IMachineFiles Files => Memory;
        public volatile Task? CheckHold;
        public volatile Task? FirstEnableHold;
        public volatile int ParkRestarts;
        public int Restarts { get; private set; }

        private static MemoryMachineFiles SeededOld(string home)
        {
            var files = new MemoryMachineFiles(home);
            foreach (var p in new[] { home, home + "/profiles/scribe" }) files.Put(PluginPaths.File(p, "plugin.yaml"), "name: mercury\nversion: \"0.0.1\"\n");
            return files;
        }

        public async Task<IReadOnlyList<PluginProfile>> ProfilesAsync(CancellationToken ct)
        {
            if (CheckHold is { } hold) await hold.ConfigureAwait(false);
            return [new("default", _profiles[0]), new("scribe", _profiles[1])];
        }

        public Task<bool> IsOnAsync(string profile, CancellationToken ct) => Task.FromResult(true);

        public async Task<bool> EnableAsync(string profile, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _enables) == 1 && FirstEnableHold is { } hold) await hold.ConfigureAwait(false);
            if (profile == "scribe") lock (events) events.Add("installed " + label);
            return false;
        }

        public Task<GatewayFacts> GatewayAsync(CancellationToken ct)
        {
            var parked = Restarts > 0 && Restarts <= ParkRestarts;
            PlatformFact api = parked ? new("api_server", "fatal", "bind_error", "Could not bind 192.0.2.10:8642: address already in use", true) : new("api_server", "connected");
            return Task.FromResult(new GatewayFacts { Supervision = GatewaySupervision.Installed, ServiceKind = "launchd", GatewayPid = 100 + Restarts, Platforms = [api, new("telegram", "connected")] });
        }

        public Task RestartAsync(CancellationToken ct)
        {
            Restarts++;
            lock (events) events.Add("restart " + label);
            return Task.CompletedTask;
        }

        public Task<Mercury.Core.Updates.ActiveWork?> ActiveWorkAsync(CancellationToken ct) => Task.FromResult<Mercury.Core.Updates.ActiveWork?>(new([]));
    }

    /// <summary>A fake machine with a slow service: after a restart its gateway is down for <see cref="Gap"/>, and a reconnect by Mercury
    /// in that gap (simulated by a loop that "connects" every 40 ms unless the reconnect is held) makes Hermes's session relay start a
    /// sessions-only gateway, which then keeps the lock; otherwise the full gateway comes up when the gap ends.</summary>
    private sealed class SlowMachine(string home, List<string> events) : IPluginMachine
    {
        private static readonly TimeSpan Gap = TimeSpan.FromMilliseconds(700);
        private DateTime? _downAt;
        private volatile bool _standIn;
        private int _pid = 100;

        public MemoryMachineFiles Memory { get; } = SeededOld(home);
        public IMachineFiles Files => Memory;
        public volatile bool Held;
        public int Restarts { get; private set; }
        public int Starts { get; private set; }
        public int ConnectsInGap;
        public int ConnectsHeldBack;

        private static MemoryMachineFiles SeededOld(string home)
        {
            var files = new MemoryMachineFiles(home);
            foreach (var p in new[] { home, home + "/profiles/scribe" }) files.Put(PluginPaths.File(p, "plugin.yaml"), "name: mercury\nversion: \"0.0.1\"\n");
            return files;
        }

        public IDisposable Hold()
        {
            Held = true;
            lock (events) events.Add("hold");
            return new Release(this, events);
        }

        private sealed class Release(SlowMachine machine, List<string> events) : IDisposable
        {
            public void Dispose() { machine.Held = false; lock (events) events.Add("release"); }
        }

        public Task<IReadOnlyList<PluginProfile>> ProfilesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PluginProfile>>([new("default", home), new("scribe", home + "/profiles/scribe")]);

        public Task<bool> IsOnAsync(string profile, CancellationToken ct) => Task.FromResult(true);

        public Task<bool> EnableAsync(string profile, CancellationToken ct) => Task.FromResult(false);

        public Task<GatewayFacts> GatewayAsync(CancellationToken ct)
        {
            if (_downAt is { } down && DateTime.UtcNow - down < Gap) throw new HttpRequestException("connection refused");
            var standIn = _standIn;
            return Task.FromResult(new GatewayFacts
            {
                Supervision = GatewaySupervision.Installed, ServiceKind = "windows", GatewayPid = _pid, SessionsOnly = standIn,
                Platforms = standIn ? [] : [new("api_server", "connected")],
            });
        }

        // POST /api/gateway/start replaces the stand-in: the full gateway takes a moment, and a connect in that moment lets the relay start
        // a new stand-in, exactly as after a restart.
        public Task StartGatewayAsync(CancellationToken ct)
        {
            Starts++;
            lock (events) events.Add("start");
            return GoDown();
        }

        public Task RestartAsync(CancellationToken ct)
        {
            Restarts++;
            lock (events) events.Add("restart");
            return GoDown();
        }

        private Task GoDown()
        {
            _pid++;
            _standIn = false;
            _downAt = DateTime.UtcNow;
            // Mercury's supervisor dialling every few tens of ms while the gateway is down, as it does after a drop.
            _ = Task.Run(async () =>
            {
                var until = DateTime.UtcNow + Gap + TimeSpan.FromMilliseconds(300);
                while (DateTime.UtcNow < until)
                {
                    if (DateTime.UtcNow - _downAt < Gap)
                    {
                        if (Held) Interlocked.Increment(ref ConnectsHeldBack);
                        else { Interlocked.Increment(ref ConnectsInGap); _standIn = true; }
                    }
                    await Task.Delay(40).ConfigureAwait(false);
                }
            }, CancellationToken.None);
            return Task.CompletedTask;
        }

        public Task<Mercury.Core.Updates.ActiveWork?> ActiveWorkAsync(CancellationToken ct) => Task.FromResult<Mercury.Core.Updates.ActiveWork?>(new([]));
    }

    // Quick waits so a restart's looks take no real time, a short cap so a stuck wait can't hang the run, and no real chats counted.
    private static void Quick(MachinePlugin plugin)
    {
        (plugin.RestartPoll, plugin.RestartMaxBackPolls, plugin.WaitCap, plugin.DoneClearAfter) = (TimeSpan.FromMilliseconds(150), 10, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1.5));
        plugin.RestartRetryDelay = TimeSpan.FromMilliseconds(300);
        plugin.MercuryWork = null;
    }

    private const string Wait = "const wait = (f, ms) => new Promise(res => { const s = performance.now(); const t = () => { const v = f(); if (v || performance.now() - s > ms) res(v); else setTimeout(t, 50); }; t(); });";

    public static async Task RunAsync(BrowserWindow window, MercuryPluginService plugins, GatewayPool pool, TabStore tabs, ChatHub hub, string? localAgent,
        Func<string, Func<string, bool>?, int, Task<string>> js, Action<bool, string> check)
    {
        var before = MercuryPluginService.CheckMachine;
        var fake = new MissingMachine();
        MercuryPluginService.CheckMachine = host => host.IsLocal ? fake : before?.Invoke(host);
        var v = MercuryPluginPackage.Version;
        var shots = Environment.GetEnvironmentVariable("MERCURY_CHECK_SHOTS");
        Guid? probe = null;
        var back = tabs.ActiveId;
        try
        {
            // The Updates row is in the panel exactly when the model counts a machine with anything update-related: at rest that is only
            // a Hermes update waiting on this device, so the row follows this device's own version check.
            var atRest = UpdatesWindows.For(plugins, pool).Refresh().Summary;
            var restRow = await js("""
                (() => document.querySelector('[data-updates-row]') ? document.querySelector('[data-updates-machines]').textContent.trim() : 'hidden')()
                """, null, 1).ConfigureAwait(false);
            check(restRow == (atRest.Visible ? atRest.Machines.ToString() : "hidden") && (atRest.Visible || pool.Updates.Find(GatewayPool.LocalId)?.Version.CanUpdate != true),
                $"the panel's Updates row is hidden when no machine has an update and otherwise counts the machines that do ('{restRow}', model counts {atRest.Machines})");

            await plugins.ResetAsync(GatewayPool.LocalId).ConfigureAwait(false);

            // The panel: This device, held back by its plugin, lists no agents: one line under its header says why and opens the window,
            // its header carries one update arrow, and the Updates row counts it.
            var card = await js($$"""
                (async () => {
                  {{Wait}}
                  const group = [...document.querySelectorAll('.device-group')].find(g => g.querySelector(':scope > .device-header[data-device="local"]'));
                  if (!group) return 'no section';
                  if (group.querySelector('.device-header').getAttribute('aria-expanded') === 'false') group.querySelector('.device-header').click();
                  const line = await wait(() => group.querySelector('[data-update-line="local"][data-line="blocked"]'), 5000);
                  if (!line) return 'no line';
                  const mark = group.querySelector('[data-update-mark="local"]');
                  const row = document.querySelector('[data-updates-row]');
                  return [line.querySelector('.update-line-text').textContent.trim(), line.querySelector('.update-line-link').textContent.trim(), group.querySelectorAll('.profile-card').length,
                    mark?.dataset.mark ?? 'no mark', (mark?.title ?? '').split(' · ')[0], row ? 'row' : 'no row', document.querySelector('[data-updates-needs]') ? 'pill' : 'no pill',
                    group.querySelector('[data-plugin-gate], .plugin-gate, .plugin-gate-after') ? 'card' : 'no card', document.querySelector('[data-updates-window]') ? 'window' : 'no window',
                    // The tooltip may add this Mac's real Hermes update after the plugin reason; only the plugin part is ours.
                    // The mark sits right after the name (within 6 px), as the update arrow always did, and is the circled arrow.
                    (() => { const n = group.querySelector('.device-header .device-name').getBoundingClientRect(), m = mark?.getBoundingClientRect(); return m && m.left - n.right >= 0 && m.left - n.right <= 6 ? 'by name' : `gap ${m ? Math.round(m.left - n.right) : '?'}`; })(),
                    mark?.querySelector('svg circle') ? 'circled' : 'plain'].join('|');
                })()
                """, null, 1).ConfigureAwait(false);
            check(card == "Needs the Mercury plugin|Review…|0|available|Mercury plugin needed|row|no pill|no card|no window|by name|circled",
                $"a machine without the Mercury plugin is held back: one line under its header says so with Review…, no agents, one circled-arrow mark right of the name, the Updates row counts it, and no card is drawn in the panel ('{card}')");

            // A chat opened there gets no session (no chat traffic) and shows the short card: the title, one sentence and Review…, with
            // no agent list (that is in the window).
            var newTab = tabs.NewChat(localAgent ?? "default");
            probe = newTab.Id;
            var pane = await js($$"""
                (async () => {
                  {{Wait}}
                  const p = await wait(() => document.querySelector('.tabpane[data-tab="{{newTab.Id}}"] [data-gated-chat="local"] [data-plugin-gate]'), 5000);
                  if (!p) return 'none';
                  return ['card', p.querySelector('[data-gate-title]')?.textContent.trim(), p.querySelector('[data-action="gate-review"]')?.textContent.trim(), p.querySelector('[data-gate-agent]') ? 'agents' : 'no agents', p.querySelector('[data-action="gate-install"]') ? 'install' : 'no install'].join('|');
                })()
                """, null, 1).ConfigureAwait(false);
            check(pane == "card|Mercury needs its plugin on This device|Review…|no agents|no install" && hub.Get(newTab.Id) is null, $"a chat on the held-back machine shows the short card (title, one sentence, Review…) and gets no session ('{pane}')");
            if (shots is not null) await SelfCheckConnections.ShotAsync(window, shots, "plugin-gate-card.png").ConfigureAwait(false);
            if (shots is not null) await SelfCheckConnections.ShotAsync(window, shots, "updates-pane-blocked.png").ConfigureAwait(false);

            // The machine menu: New chat waits for the plugin; the plugin row offers the install.
            var menu = await js($$"""
                (async () => {
                  {{Wait}}
                  const header = document.querySelector('.device-header[data-device="local"]');
                  header.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: header.getBoundingClientRect().left + 40, clientY: header.getBoundingClientRect().bottom }));
                  const m = await wait(() => document.querySelector('.machine-actions-menu'), 3000);
                  if (!m) return 'no menu';
                  const chat = m.querySelector('[data-action="new-chat"]');
                  const out = [chat?.classList.contains('unavailable') ?? 'none', chat?.title ?? '', m.querySelector('[data-action="mercury-plugin"]')?.textContent.trim() ?? 'no row'].join('|');
                  document.body.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
                  document.dispatchEvent(new MouseEvent('mousedown', { bubbles: true }));
                  await wait(() => !document.querySelector('.machine-actions-menu'), 3000);
                  return out;
                })()
                """, null, 1).ConfigureAwait(false);
            check(menu == "true|Mercury needs its plugin on This device.|Install Mercury plugin", $"the machine menu's New chat waits for the plugin and the plugin row offers the install ('{menu}')");

            // The line opens the window at that machine (its section outlined) with the agents and what each lacks; its Install runs at
            // once, with no second confirm repeating the list. The second agent needs a gateway restart, which follows on its own.
            var local = plugins.Find(GatewayPool.LocalId);
            var localWork = local?.MercuryWork;
            if (local is not null) { Quick(local); local.RestartMaxBackPolls = 3; }
            var confirm = await js($$"""
                (async () => {
                  {{Wait}}
                  document.querySelector('[data-update-line="local"]').click();
                  const win = await wait(() => document.querySelector('[data-updates-window]'), 3000);
                  if (!win) return 'no window';
                  const sec = win.querySelector('[data-update-section="local"]');
                  const agents = [...sec.querySelectorAll('[data-gate-agent]')].map(l => l.dataset.gateAgent).join(';');
                  const outlined = sec.classList.contains('hl') && getComputedStyle(sec).outlineStyle === 'solid' && parseFloat(getComputedStyle(sec).outlineWidth) >= 2;
                  const title = sec.querySelector('[data-update-title]').textContent.trim();
                  sec.querySelector('[data-action="gate-install"]').click();
                  await new Promise(r => setTimeout(r, 100));
                  return [agents, outlined, title, sec.querySelector('[data-confirm="plugin"]') ? 'second confirm' : 'none', win.querySelector('[data-updates-count]').textContent.trim()].join('|');
                })()
                """, null, 1).ConfigureAwait(false);
            check(confirm == $"default;scribe|true|Mercury plugin v{v} (not installed)|none|1 machine",
                $"the line opens the window at that machine with its section outlined and the agents listed, and Install runs without a second confirm repeating the list ('{confirm}')");

            // The window stays open while it installs; the gate opens behind it: agents and the chat come back.
            var done = await js($$"""
                (async () => {
                  {{Wait}}
                  const group = [...document.querySelectorAll('.device-group')].find(g => g.querySelector(':scope > .device-header[data-device="local"]'));
                  const open = await wait(() => !group.querySelector('[data-update-line][data-line="blocked"]') && group.querySelector('.profile-card'), 8000);
                  const chat = await wait(() => document.querySelector('.tabpane[data-tab="{{newTab.Id}}"] .chat'), 5000);
                  return [!!open, !!chat, document.querySelector('[data-updates-window]') ? 'window stays' : 'window gone'].join('|');
                })()
                """, null, 1).ConfigureAwait(false);
            var expected = MercuryPluginPackage.Files.Count * 2;
            var landed = MercuryPluginPackage.Files.All(f => fake.Memory.Read(PluginPaths.File("/home/check/.hermes/profiles/scribe", f.Name)) == f.Text);
            check(done == "true|true|window stays" && fake.Memory.Writes.Count == expected && landed && string.Join(",", fake.Enabled) == "default,scribe" && !plugins.Blocks(GatewayPool.LocalId),
                $"confirming writes the plugin into each agent's folder, turns it on for each, and opens the gate while the window stays open: agents and the chat come back ('{done}', {fake.Memory.Writes.Count}/{expected} writes, enabled {string.Join(",", fake.Enabled)})");

            // The restart the install owes runs by itself once the machine is idle; this gateway keeps its old pid, so the window says no
            // new gateway came up and gives the fix, with no restart confirm on the way; the pane shows the warning mark, the red line
            // and the count of machines that need the person.
            var notBack = await js($$"""
                (async () => {
                  {{Wait}}
                  const problem = await wait(() => document.querySelector('[data-update-section="local"] [data-update-problem]'), 8000);
                  const header = document.querySelector('.device-header[data-device="local"]');
                  const line = await wait(() => document.querySelector('[data-update-line="local"][data-line="needsyou"]'), 3000);
                  return [problem ? problem.textContent.trim() : 'no problem', document.querySelector('[data-update-section="local"] [data-action="confirm-restart"]') ? 'asked' : 'not asked',
                    header.querySelector('[data-update-mark]')?.dataset.mark ?? 'no mark', line ? 'red line' : 'no line', document.querySelector('[data-updates-needs]')?.textContent.trim() ?? 'no pill'].join('|');
                })()
                """, null, 1).ConfigureAwait(false);
            var nb = notBack.Split('|');
            check(fake.Restarts == 1 && nb.Length == 5 && nb[0].Contains("This device", StringComparison.Ordinal) && nb[0].Contains("schtasks /Run /TN Hermes_Gateway", StringComparison.Ordinal) && nb[1] == "not asked"
                    && nb[2] == "needsyou" && nb[3] == "red line" && System.Text.RegularExpressions.Regex.IsMatch(nb[4], @"^\d+ needs you$"),
                $"the restart an install needs runs without a second confirm, and one that leaves the old gateway pid shows in the window that no new gateway came up, with the machine's start command; the pane shows the warning mark, the red line and the needs-you count ('{notBack}', {fake.Restarts} restarts)");

            if (shots is not null) await SelfCheckConnections.ShotAsync(window, shots, "updates-window-needsyou.png").ConfigureAwait(false);

            // The window closes with its ✕; the mark opens it again at that machine; Escape closes it and focus goes back to the mark.
            // While it is open Tab stays inside. The Updates row lines up with the device rows.
            var keys = await js($$"""
                (async () => {
                  {{Wait}}
                  {{CloseWindow}}
                  const closedByX = !document.querySelector('[data-updates-window]');
                  const key = (el, k, shift = false) => el.dispatchEvent(new KeyboardEvent('keydown', { key: k, shiftKey: shift, bubbles: true, cancelable: true }));
                  const mark = document.querySelector('[data-update-mark="local"]');
                  mark.focus();
                  mark.click();
                  const win = await wait(() => document.querySelector('[data-updates-window]'), 3000);
                  if (!win) return 'no window';
                  const outlined = win.querySelector('[data-update-section="local"]').classList.contains('hl');
                  const inside = win.contains(document.activeElement);
                  const items = [...win.querySelectorAll('button, summary, [tabindex]')].filter(e => !e.disabled && e.tabIndex >= 0 && e.offsetParent !== null);
                  items.at(-1).focus(); key(items.at(-1), 'Tab');
                  const wrapped = document.activeElement === items[0];
                  key(items[0], 'Tab', true);
                  const wrappedBack = document.activeElement === items.at(-1);
                  key(document.activeElement, 'Escape');
                  const closed = await wait(() => !document.querySelector('[data-updates-window]'), 3000);
                  const back = !!await wait(() => document.activeElement === document.querySelector('[data-update-mark="local"]'), 3000);
                  const header = document.querySelector('.device-header[data-device="local"]').getBoundingClientRect();
                  const dot = document.querySelector('.device-header[data-device="local"] .device-dot').getBoundingClientRect();
                  const row = document.querySelector('[data-updates-row]');
                  const r = row.getBoundingClientRect(), icon = row.querySelector('.updates-row-icon').getBoundingClientRect();
                  const aligned = Math.abs(r.left - header.left) < 0.5 && Math.abs(icon.left - dot.left) < 0.5 && Math.abs(r.right - header.right) < 0.5;
                  return [closedByX, outlined, inside, wrapped, wrappedBack, !!closed, back, aligned, r.height, 'row ' + r.left.toFixed(1) + '/' + r.right.toFixed(1) + ' header ' + header.left.toFixed(1) + '/' + header.right.toFixed(1) + ' icon ' + icon.left.toFixed(1) + ' dot ' + dot.left.toFixed(1)].join('|');
                })()
                """, null, 1).ConfigureAwait(false);
            var kp = keys.Split('|');
            check(kp.Length == 10 && kp[..8].All(x => x == "true") && kp[8] == "30",
                $"the ✕ closes the window; a machine's mark opens it at that machine, Tab stays inside, Escape closes it and focus returns to the mark; the Updates row is 30 px and lines up with the device rows ('{keys}')");

            var after = await js($$"""
                (async () => {
                  {{Wait}}
                  const header = document.querySelector('.device-header[data-device="local"]');
                  header.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: header.getBoundingClientRect().left + 40, clientY: header.getBoundingClientRect().bottom }));
                  const m = await wait(() => document.querySelector('.machine-actions-menu'), 3000);
                  const row = m?.querySelector('[data-action="mercury-plugin"]');
                  const out = (row?.textContent.trim() ?? 'no row') + '|' + (row?.classList.contains('unavailable') ?? false) + '|' + (m?.querySelector('[data-action="new-chat"]')?.classList.contains('unavailable') ?? 'none');
                  document.body.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
                  document.dispatchEvent(new MouseEvent('mousedown', { bubbles: true }));
                  await wait(() => !document.querySelector('.machine-actions-menu'), 3000);
                  return out;
                })()
                """, null, 1).ConfigureAwait(false);
            check(after == $"Mercury plugin v{v}|true|false", $"after the install the menu names the installed version and New chat is back ('{after}')");
            local?.MarkRestarted();
            local?.Dismiss();

            await UpdateFlowAsync(window, plugins, js, check, shots).ConfigureAwait(false);
            if (local is not null) local.MercuryWork = localWork;
        }
        finally
        {
            MercuryPluginService.CheckMachine = before;
            // The fake's restart is still owed; the checks after this one must not see the machine as waiting for it.
            plugins.Find(GatewayPool.LocalId)?.MarkRestarted();
            if (probe is { } id) tabs.Close(id);
            if (back is { } b) tabs.Activate(b);
            await plugins.ResetAsync(GatewayPool.LocalId).ConfigureAwait(false);
        }
    }

    /// <summary>The smooth update on fakes: This device updates from Settings > Machines with one confirm that says the gateway restarts
    /// once idle, waits (Restart now / Cancel shown) while its agents work, restarts when they stop and clears its result by itself; then
    /// Update all covers two more fakes side by side (one waits for its agents, one has no service and needs the person) and ends with one
    /// summary; automatic updates are off by default and touch neither.</summary>
    private static async Task UpdateFlowAsync(BrowserWindow window, MercuryPluginService plugins, Func<string, Func<string, bool>?, int, Task<string>> js, Action<bool, string> check, string? shots)
    {
        var prior = MercuryPluginService.CheckMachine;
        var outdated = new OutdatedMachine("/home/check/.hermes") { Busy = true };
        MercuryPluginService.CheckMachine = host => host.IsLocal ? outdated : prior?.Invoke(host);
        var studio = new OutdatedMachine("/home/studio/.hermes") { Busy = true };
        var laptop = new OutdatedMachine("/home/laptop/.hermes", service: false);
        try
        {
            if (plugins.Find(GatewayPool.LocalId) is not { } local) { check(false, "This device has a plugin row"); return; }
            Quick(local);
            await plugins.ResetAsync(GatewayPool.LocalId).ConfigureAwait(false);
            await local.ReadPlanAsync().ConfigureAwait(false);

            // One confirm: Update in Settings > Machines opens a confirm that already says the gateway restarts once idle; confirming
            // installs and waits while agents work, showing what runs with Restart now and Cancel.
            var waiting = await js($$"""
                (async () => {
                  {{Wait}}
                  document.querySelector('[data-update-line="local"]')?.click();
                  const win = await wait(() => document.querySelector('[data-updates-window]'), 3000);
                  const gateRestart = win?.querySelector('[data-update-section="local"] .update-detail')?.textContent.trim() ?? 'no detail line';
                  {{CloseWindow}}
                  document.querySelector('#rail-settings').click();
                  if (!await wait(() => document.querySelector('.settings-page'), 5000)) return 'no page';
                  document.querySelector('.settings-area-btn[data-area="machines"]').click();
                  const row = await wait(() => document.querySelector('[data-machine-plugin="local"][data-state="outdated"]'), 5000);
                  if (!row) return 'no outdated row';
                  row.querySelector('[data-action="install-plugin"]').click();
                  const confirm = await wait(() => row.querySelector('[data-confirm="plugin"]'), 3000);
                  if (!confirm) return 'no confirm';
                  const words = confirm.querySelector('strong').textContent.trim() + ' ' + confirm.querySelector('p').textContent.trim();
                  confirm.querySelector('[data-action="confirm-plugin"]').click();
                  const wait2 = await wait(() => row.querySelector('[data-plugin-wait] [data-wait-detail]'), 5000);
                  if (!wait2) return 'no wait';
                  row.scrollIntoView({ block: 'center' });
                  const text = row.querySelector('[data-wait-text]').textContent.trim();
                  const buttons = [...row.querySelectorAll('.plugin-wait-actions button')].map(b => b.textContent.trim()).join(',');
                  const mark = document.querySelector('.device-header[data-device="local"] [data-update-mark]');
                  return [gateRestart, words, text, wait2.textContent.trim(), buttons, document.querySelectorAll('[data-confirm="plugin-restart"]').length, mark?.dataset.mark, mark?.title].join('|');
                })()
                """, null, 1).ConfigureAwait(false);
            var v = MercuryPluginPackage.Version;
            check(waiting == $"2 agents · Its gateway restarts once no agent there is working.|Update the Mercury plugin on This device to v{v}? Adds the plugin to each agent below and turns it on. Its gateway restarts once no agent there is working.|Waiting for agents on This device to finish…|Still running: Fix login, Nightly digest|Cancel,Restart now|0|running|Updating the Mercury plugin: waiting for agents to finish"
                && outdated.Restarts == 0,
                $"the window's item says up front the gateway restarts once idle; updating in Settings takes one confirm; while agents work it waits, names them and offers Restart now and Cancel, with no restart yet, and the machine's mark turns into a spinner ('{waiting}', {outdated.Restarts} restarts)");
            if (shots is not null) await SelfCheckConnections.ShotAsync(window, shots, "plugin-wait.png").ConfigureAwait(false);

            // The agents stop: the gateway restarts on its own, the row says so, and the result clears by itself (given long enough
            // here for the page to be read on a loaded machine).
            local.DoneClearAfter = TimeSpan.FromSeconds(4);
            outdated.Busy = false;
            var restarted = await js($$"""
                (async () => {
                  {{Wait}}
                  const row = document.querySelector('[data-machine-plugin="local"]');
                  const done = await wait(() => row.querySelector('[data-result="plugin-done"]'), 8000);
                  if (!done) return 'no done';
                  const text = done.textContent.trim();
                  const dismiss = done.querySelector('[data-action="dismiss-plugin"]') ? 'dismiss' : 'no dismiss';
                  const cleared = await wait(() => !row.querySelector('[data-result="plugin-done"]'), 8000);
                  return [text, dismiss, cleared ? 'cleared' : 'stayed'].join('|');
                })()
                """, null, 1).ConfigureAwait(false);
            check(restarted == $"Plugin v{v} installed · gateway restarted|no dismiss|cleared" && outdated.Restarts == 1,
                $"once its agents stop the gateway restarts by itself, the row says so and the result clears without a Dismiss click ('{restarted}', {outdated.Restarts} restarts)");

            // Update all: two more out-of-date fakes. Reading them changes nothing while automatic updates are off (the default).
            var s = plugins.AddCheckPlugin("check-studio", "Studio", studio);
            var l = plugins.AddCheckPlugin("check-laptop", "Laptop", laptop);
            Quick(s);
            Quick(l);
            await Task.WhenAll(s.CheckAsync(), l.CheckAsync()).ConfigureAwait(false);
            await Task.Delay(300).ConfigureAwait(false);
            var autoSwitch = await js("""
                (() => { const sw = document.querySelector('[data-row="plugin-auto-update"] input.setting-switch'); return sw ? String(sw.checked) : 'no switch'; })()
                """, null, 1).ConfigureAwait(false);
            check(autoSwitch == "false" && !plugins.Auto.Enabled && studio.Memory.Writes.Count == 0 && laptop.Memory.Writes.Count == 0 && studio.Restarts + laptop.Restarts == 0,
                $"automatic plugin updates are off by default: the switch in Settings > Machines is off and out-of-date machines are left alone ('{autoSwitch}', {studio.Memory.Writes.Count + laptop.Memory.Writes.Count} writes)");

            var confirmAll = await js($$"""
                (async () => {
                  {{Wait}}
                  const offer = await wait(() => document.querySelector('.settings-page [data-update-all-offer] [data-action="review-updates"]'), 5000);
                  if (!offer) return 'no offer';
                  offer.click();
                  const win = await wait(() => document.querySelector('[data-updates-window]'), 3000);
                  if (!win) return 'no window';
                  const all = win.querySelector('[data-action="update-all"]');
                  const secs = [...win.querySelectorAll('[data-update-section^="check-"]')].map(s => s.querySelector('.update-machine').textContent.trim() + '=' + s.querySelector('[data-update-title]').textContent.trim()).join(';');
                  return [offer.textContent.trim(), all?.textContent.trim() ?? 'no button', secs].join('|');
                })()
                """, null, 1).ConfigureAwait(false);
            check(confirmAll == $"Review…|Update all (2)|Studio=Mercury plugin v0.0.1 → v{v};Laptop=Mercury plugin v0.0.1 → v{v}" && studio.Memory.Writes.Count == 0,
                $"with two machines out of date Settings > Machines offers Review…, which opens the window: a section per machine and one Update all (2) that writes nothing yet ('{confirmAll}')");
            if (shots is not null) await SelfCheckConnections.ShotAsync(window, shots, "plugin-update-all-confirm.png").ConfigureAwait(false);

            var lines = await js($$"""
                (async () => {
                  {{Wait}}
                  document.querySelector('[data-updates-window] [data-action="update-all"]').click();
                  const ready = await wait(() => {
                    const w = document.querySelector('[data-updates-window]');
                    const s = w.querySelector('[data-update-section="check-studio"]');
                    const l = w.querySelector('[data-update-section="check-laptop"]');
                    const now = s?.querySelector('[data-step-state="now"] .update-step-text');
                    return s && l && now && now.textContent.trim() === 'Waiting for agents to finish, then restarting' && l.querySelector('[data-update-problem]') ? [s, l] : null;
                  }, 8000);
                  if (!ready) return 'no lines: ' + [...document.querySelectorAll('[data-updates-window] [data-update-section]')].map(s => s.dataset.updateSection + ':' + s.dataset.rank).join(',');
                  const [s, l] = ready;
                  s.scrollIntoView({ block: 'center' });
                  return [s.querySelector('[data-wait-detail]')?.textContent.trim(), [...s.querySelectorAll('.update-actions button')].map(b => b.textContent.trim()).join(','), s.querySelector('[data-update-status]').textContent.trim(),
                    l.querySelector('[data-update-problem]').textContent.trim(), l.querySelector('[data-update-status]').textContent.trim(),
                    document.querySelector('[data-updates-window] [data-action="update-all"]') ? 'button stays' : 'button gone'].join('|');
                })()
                """, null, 1).ConfigureAwait(false);
            check(lines == $"Still running: Fix login, Nightly digest|Restart now,Cancel|Updating|{PluginWording.NeedsService("Laptop")}|Needs you|button gone" && studio.Restarts == 0 && laptop.Restarts == 0,
                $"Update all runs from the window with no confirm: each machine's section shows its steps side by side, one waits for its agents (Restart now, Cancel), one without a service needs the person and is never restarted ('{lines}')");
            if (shots is not null) await SelfCheckConnections.ShotAsync(window, shots, "plugin-update-all-lines.png").ConfigureAwait(false);

            studio.Busy = false;
            var summary = await js($$"""
                (async () => {
                  {{Wait}}
                  const sum = await wait(() => document.querySelector('[data-updates-window] [data-update-all-summary]'), 8000);
                  if (!sum) return 'no summary';
                  const text = sum.querySelector('span').textContent.trim();
                  const statuses = [...document.querySelectorAll('[data-updates-window] [data-update-section^="check-"]')].map(s => s.querySelector('[data-update-status]').textContent.trim()).join(',');
                  sum.querySelector('[data-action="dismiss-update-all"]').click();
                  const gone = await wait(() => !document.querySelector('[data-updates-window] [data-update-all-summary]'), 3000);
                  const doneGone = await wait(() => !document.querySelector('[data-updates-window] [data-update-section="check-studio"]'), 3000);
                  const needsStays = !!document.querySelector('[data-updates-window] [data-update-section="check-laptop"]');
                  {{CloseWindow}}
                  document.body.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
                  await wait(() => !document.querySelector('.settings-page'), 3000);
                  return [text, statuses, gone ? 'gone' : 'stayed', doneGone ? 'done section gone' : 'done section stayed', needsStays ? 'needs-you stays' : 'needs-you gone'].join('|');
                })()
                """, null, 1).ConfigureAwait(false);
            check(summary == "Updated 1 of 2 machines. Laptop needs you.|Needs you,Updated|gone|done section gone|needs-you stays" && studio.Restarts == 1 && laptop.Restarts == 0,
                $"when its agents stop the waiting machine restarts and its section keeps Updated until the summary is dismissed, and Update all ends with one summary naming the machine that needs the person, whose section stays ('{summary}', restarts {studio.Restarts}/{laptop.Restarts})");

            await RobustAsync(plugins, js, check).ConfigureAwait(false);
            await SlowRestartAsync(plugins, js, check).ConfigureAwait(false);
        }
        finally
        {
            plugins.RemoveCheckPlugin("check-studio");
            plugins.RemoveCheckPlugin("check-laptop");
            MercuryPluginService.CheckMachine = prior;
        }
    }
    private const string OpenMachines = """
        document.querySelector('#rail-settings').click();
        if (!await wait(() => document.querySelector('.settings-page'), 5000)) return 'no page';
        document.querySelector('.settings-area-btn[data-area="machines"]').click();
        """;

    private const string CloseWindow = """
        document.querySelector('[data-action="close-updates"]')?.click();
        await wait(() => !document.querySelector('[data-updates-window]'), 3000);
        """;

    private const string CloseSettings = """
        document.body.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
        await wait(() => !document.querySelector('.settings-page'), 3000);
        """;

    /// <summary>The robust Update all on fakes: a machine still being checked joins and This device's restart waits for every install
    /// (and is retried once when its api_server stays parked); a platform that never binds ends as Needs you with a Restart gateway
    /// button; a run left by a dead Mercury resumes in a restarted service. Nothing real is read, written or restarted.</summary>
    private static async Task RobustAsync(MercuryPluginService plugins, Func<string, Func<string, bool>?, int, Task<string>> js, Action<bool, string> check)
    {
        var before = MercuryPluginService.CheckMachine;
        var events = new List<string>();
        var v = MercuryPluginPackage.Version;
        var ids = new[] { "robust-studio", "robust-laptop", "robust-tower", "robust-x", "robust-y" };
        try
        {
            if (plugins.Find(GatewayPool.LocalId) is not { } localPlugin) { check(false, "This device has a plugin row"); return; }

            // One: four machines. Tower is still being checked when Update all is pressed; Laptop's install is slow; This device's
            // api_server stays parked after its first restart.
            var local = new RobustMachine("/home/check/.hermes", "This device", events) { ParkRestarts = 1 };
            var studio = new RobustMachine("/home/studio/.hermes", "Studio", events);
            var laptopInstall = new TaskCompletionSource();
            var laptop = new RobustMachine("/home/laptop/.hermes", "Laptop", events) { FirstEnableHold = laptopInstall.Task };
            var towerRead = new TaskCompletionSource();
            var tower = new RobustMachine("/home/tower/.hermes", "Tower", events) { CheckHold = towerRead.Task };
            MercuryPluginService.CheckMachine = host => host.IsLocal ? local : before?.Invoke(host);
            Quick(localPlugin);
            await plugins.ResetAsync(GatewayPool.LocalId).ConfigureAwait(false);
            var s = plugins.AddCheckPlugin(ids[0], "Studio", studio);
            var l = plugins.AddCheckPlugin(ids[1], "Laptop", laptop);
            var t = plugins.AddCheckPlugin(ids[2], "Tower", tower);
            foreach (var p in new[] { s, l, t }) Quick(p);
            await Task.WhenAll(s.CheckAsync(), l.CheckAsync()).ConfigureAwait(false);
            var towerCheck = t.CheckAsync();
            await Task.Delay(300).ConfigureAwait(false);

            var confirm = await js($$"""
                (async () => {
                  {{Wait}}
                  {{OpenMachines}}
                  const offer = await wait(() => document.querySelector('.settings-page [data-update-all-offer] [data-action="review-updates"]'), 5000);
                  if (!offer) return 'no offer';
                  offer.click();
                  const win = await wait(() => document.querySelector('[data-updates-window]'), 3000);
                  if (!win) return 'no window';
                  const ids = [...win.querySelectorAll('[data-update-section^="robust-"], [data-update-section="local"]')].map(s => s.dataset.updateSection).join(',');
                  const status = win.querySelector('[data-updates-checking]')?.textContent.trim() ?? 'no checking line';
                  return [win.querySelector('[data-action="update-all"]')?.textContent.trim(), ids, /^Still checking \d+ machines?…$/.test(status) ? 'still checking' : status,
                    win.querySelector('[data-updates-empty]') ? 'says up to date' : 'no up-to-date claim'].join('|');
                })()
                """, null, 1).ConfigureAwait(false);
            check(confirm == "Update all (4)|local,robust-studio,robust-laptop|still checking|no up-to-date claim",
                $"Update all counts a machine still being checked (no section yet) beside the three with a gap, and the window says it is still checking instead of claiming up to date ('{confirm}')");

            var held = await js($$"""
                (async () => {
                  {{Wait}}
                  document.querySelector('[data-updates-window] [data-action="update-all"]').click();
                  const ok = await wait(() => {
                    const w = document.querySelector('[data-updates-window]');
                    const tw = w.querySelector('[data-update-section="robust-tower"] [data-kind="checking"] [data-update-title]');
                    const lo = w.querySelector('[data-update-section="local"] [data-step-state="now"] .update-step-text');
                    return tw && lo && lo.textContent.trim() === 'Waiting for the other machines to finish installing, then restarting' ? [tw, lo] : null;
                  }, 8000);
                  if (!ok) return 'no held lines: ' + [...document.querySelectorAll('[data-updates-window] [data-update-section]')].map(s => s.dataset.updateSection + ':' + s.dataset.rank).join(',');
                  return ok.map(e => e.textContent.trim()).join(';');
                })()
                """, null, 1).ConfigureAwait(false);
            int localRestartsWhileHeld = local.Restarts;
            check(held == "Checking the Mercury plugin…;Waiting for the other machines to finish installing, then restarting" && localRestartsWhileHeld == 0,
                $"the machine still being checked reads Checking the Mercury plugin… in its section and This device holds its restart while the others install ('{held}', {localRestartsWhileHeld} restarts)");

            towerRead.SetResult();
            await towerCheck.ConfigureAwait(false);
            laptopInstall.SetResult();
            var finished = await js($$"""
                (async () => {
                  {{Wait}}
                  const sum = await wait(() => document.querySelector('[data-updates-window] [data-update-all-summary]'), 15000);
                  if (!sum) return 'no summary: ' + [...document.querySelectorAll('[data-updates-window] [data-update-section]')].map(s => s.dataset.updateSection + ':' + s.dataset.rank).join(',');
                  const text = sum.querySelector('span').textContent.trim();
                  sum.querySelector('[data-action="dismiss-update-all"]').click();
                  {{CloseWindow}}
                  {{CloseSettings}}
                  return text;
                })()
                """, null, 1).ConfigureAwait(false);
            string[] order; lock (events) order = [.. events];
            var lastInstall = order.Select((e, i) => (e, i)).Where(x => x.e.StartsWith("installed ")).Max(x => x.i);
            var firstLocalRestart = Array.IndexOf(order, "restart This device");
            check(finished == "Updated 4 machines." && tower.Restarts == 1 && firstLocalRestart > lastInstall && local.Restarts == 2,
                $"the late machine joined and was updated, This device restarted only after every install and was retried once for its parked api_server ('{finished}', order {string.Join(" > ", order)})");

            // Two: a platform that never binds ends as Needs you with a Restart gateway button, and is not Done.
            var stuck = new RobustMachine("/home/check/.hermes", "This device", events) { ParkRestarts = 99 };
            MercuryPluginService.CheckMachine = host => host.IsLocal ? stuck : before?.Invoke(host);
            await plugins.ResetAsync(GatewayPool.LocalId).ConfigureAwait(false);
            var parked = await js($$"""
                (async () => {
                  {{Wait}}
                  {{OpenMachines}}
                  const row = await wait(() => document.querySelector('[data-machine-plugin="local"][data-state="outdated"]'), 5000);
                  if (!row) return 'no outdated row';
                  row.querySelector('[data-action="install-plugin"]').click();
                  const c = await wait(() => row.querySelector('[data-confirm="plugin"]'), 3000);
                  c.querySelector('[data-action="confirm-plugin"]').click();
                  const down = await wait(() => row.querySelector('[data-result="plugin-platform-down"]'), 10000);
                  if (!down) return 'no platform-down: ' + row.textContent.trim().slice(0, 120);
                  down.scrollIntoView({ block: 'center' });
                  return [down.querySelector('span').textContent.trim(), down.querySelector('[data-action="restart-gateway-again"]')?.textContent.trim() ?? 'no button', row.querySelector('[data-result="plugin-done"]') ? 'done' : 'not done'].join('|');
                })()
                """, null, 1).ConfigureAwait(false);
            check(parked == "Needs you: api_server didn't start after the restart (address already in use)|Restart gateway|not done" && stuck.Restarts == 2,
                $"a platform still parked after the one retry ends as Needs you with a Restart gateway button, never Done ('{parked}', {stuck.Restarts} restarts)");
            stuck.ParkRestarts = 0;
            var fixedUp = await js($$"""
                (async () => {
                  {{Wait}}
                  document.querySelector('[data-updates-row]').click();
                  const win = await wait(() => document.querySelector('[data-updates-window]'), 3000);
                  if (!win) return 'no window';
                  const sec = win.querySelector('[data-update-section="local"]');
                  const problem = sec.querySelector('[data-update-problem]')?.textContent.trim();
                  const pill = document.querySelector('[data-updates-needs]')?.textContent.trim();
                  sec.querySelector('[data-action="restart-gateway-again"]').click();
                  const done = await wait(() => { const t = win.querySelector('[data-update-section="local"] [data-update-title]')?.textContent.trim(); return t && t.startsWith('Plugin v') ? t : null; }, 10000);
                  {{CloseWindow}}
                  {{CloseSettings}}
                  return [problem, pill, done ?? 'no done'].join('|');
                })()
                """, null, 1).ConfigureAwait(false);
            var fx = fixedUp.Split('|');
            check(fx.Length == 3 && fx[0] == "api_server didn't start after the restart (address already in use). Mercury retried once." && System.Text.RegularExpressions.Regex.IsMatch(fx[1], @"^\d+ needs you$") && fx[2] == $"Plugin v{v} installed · gateway restarted" && stuck.Restarts == 3,
                $"the window shows the parked platform as the machine's problem with the needs-you count, and Restart gateway there brings it up and the section reads installed until the window closes ('{fixedUp}', {stuck.Restarts} restarts)");

            // Three: Mercury dies mid-run (a second service stands in for it and is abandoned), and a restarted one resumes the run.
            MercuryPluginService.CheckMachine = before;
            var (pool, runs) = plugins.Restartable;
            var xEvents = new List<string>();
            var stopHalf = new TaskCompletionSource();
            var x = new RobustMachine("/home/x/.hermes", "Xray", xEvents) { FirstEnableHold = stopHalf.Task };
            var y = new RobustMachine("/home/y/.hermes", "Yankee", xEvents);
            using (var dying = new MercuryPluginService(pool, null, null, runs, resume: false))
            using (var cut = new CancellationTokenSource())
            {
                var dx = dying.AddCheckPlugin(ids[3], "Xray", x);
                var dy = dying.AddCheckPlugin(ids[4], "Yankee", y);
                Quick(dx);
                Quick(dy);
                await Task.WhenAll(dx.CheckAsync(), dy.CheckAsync()).ConfigureAwait(false);
                dying.UpdateAll.Request();
                _ = dying.UpdateAll.ConfirmAsync(cut.Token);
                for (var i = 0; i < 100 && y.Restarts == 0; i++) await Task.Delay(100).ConfigureAwait(false);
                // Xray stays stuck in its first agent's install: half updated. Mercury dies here.
                cut.Cancel();
            }
            var saved = runs.Load();
            check(saved is { Machines.Count: 2 } && y.Restarts == 1 && x.Memory.Writes.Count > 0,
                $"a run cut short by Mercury dying is still saved, with Xray half updated and Yankee restarted ({saved?.Machines.Count} machines saved, {y.Restarts} Yankee restarts)");

            var recheck = new TaskCompletionSource();
            x.FirstEnableHold = null;
            x.CheckHold = recheck.Task;
            var writesBefore = x.Memory.Writes.Count;
            var rx = plugins.AddCheckPlugin(ids[3], "Xray", x);
            var ry = plugins.AddCheckPlugin(ids[4], "Yankee", y);
            Quick(rx);
            Quick(ry);
            var resume = plugins.UpdateAll.ResumeAsync();
            var resumed = await js($$"""
                (async () => {
                  {{Wait}}
                  {{OpenMachines}}
                  document.querySelector('[data-updates-row]').click();
                  const win = await wait(() => document.querySelector('[data-updates-window]'), 3000);
                  const note = await wait(() => win?.querySelector('[data-update-all-resumed]'), 5000);
                  if (!note) return 'no resumed note';
                  const items = [...win.querySelectorAll('[data-update-section]')].map(s => s.dataset.updateSection + '=' + s.querySelector('[data-update-title]').textContent.trim());
                  return [note.textContent.trim(), ...items].join('|');
                })()
                """, null, 1).ConfigureAwait(false);
            check(resumed.StartsWith("Resumed after Mercury restarted|") && resumed.Contains("robust-x=Checking the Mercury plugin…"),
                $"a restarted Mercury shows the unfinished run as resumed at the top of the window, rechecking each machine ('{resumed}')");
            recheck.SetResult();
            await resume.ConfigureAwait(false);
            var after = await js($$"""
                (async () => {
                  {{Wait}}
                  const sum = await wait(() => document.querySelector('[data-updates-window] [data-update-all-summary]'), 8000);
                  const text = sum ? sum.querySelector('span').textContent.trim() : 'no summary';
                  if (sum) sum.querySelector('[data-action="dismiss-update-all"]').click();
                  {{CloseWindow}}
                  {{CloseSettings}}
                  return text;
                })()
                """, null, 1).ConfigureAwait(false);
            var newWrites = x.Memory.Writes.Skip(writesBefore).ToList();
            check(after == "Updated 2 machines." && x.Restarts == 1 && y.Restarts == 1 && newWrites.Count > 0 && newWrites.All(w => w.Contains("scribe")) && runs.Load() is null,
                $"the resumed run updates only the agent Xray was missing, doesn't restart Yankee again, and leaves no saved run ('{after}', {newWrites.Count} writes, restarts {x.Restarts}/{y.Restarts})");
        }
        finally
        {
            foreach (var id in ids) plugins.RemoveCheckPlugin(id);
            MercuryPluginService.CheckMachine = before;
            plugins.Find(GatewayPool.LocalId)?.MarkRestarted();
            await plugins.ResetAsync(GatewayPool.LocalId).ConfigureAwait(false);
        }
    }

    /// <summary>A machine whose service is slow to bring its gateway back: with the reconnect held the restart is verified clean the first
    /// time, the gate never goes blocked and no Restart gateway button shows while it runs; without the hold (the control) the machine's
    /// own reconnect makes the sessions-only gateway win, and only then, settled, does the button appear. Fakes only.</summary>
    private static async Task SlowRestartAsync(MercuryPluginService plugins, Func<string, Func<string, bool>?, int, Task<string>> js, Action<bool, string> check)
    {
        const string id = "robust-slow";
        var events = new List<string>();
        try
        {
            foreach (var held in new[] { true, false })
            {
                events.Clear();
                var machine = new SlowMachine("/home/slow/.hermes", events);
                var plugin = plugins.AddCheckPlugin(id, "Slowpoke", machine);
                Quick(plugin);
                plugin.DoneClearAfter = TimeSpan.FromSeconds(30);
                if (held) plugin.HoldReconnect = machine.Hold;
                var seen = new List<(PluginPhase Phase, PluginGate Gate)>();
                plugin.Changed += () => { lock (seen) seen.Add((plugin.Phase, plugin.Gate)); };
                await plugin.CheckAsync().ConfigureAwait(false);

                var run = await js($$"""
                    (async () => {
                      {{Wait}}
                      {{OpenMachines}}
                      document.querySelector('[data-updates-row]').click();
                      const win = await wait(() => document.querySelector('[data-updates-window]'), 3000);
                      if (!win) return 'no window';
                      const sec = () => win.querySelector('[data-update-section="{{id}}"]');
                      const start = await wait(() => sec()?.querySelector('[data-action="gate-install"]'), 5000);
                      if (!start) return 'no update button';
                      start.click();
                      let button = 0, samples = 0, end = 'timeout', steps = new Set(), buttonAtEnd = false;
                      const t0 = performance.now();
                      while (performance.now() - t0 < 20000) {
                        const s = sec();
                        const has = !!s?.querySelector('[data-action="restart-gateway-again"]');
                        const title = s?.querySelector('[data-update-title]')?.textContent.trim() ?? '';
                        const problem = s?.querySelector('[data-update-problem]')?.textContent.trim() ?? '';
                        s?.querySelectorAll('[data-step-state="now"] .update-step-text').forEach(e => steps.add(e.textContent.trim()));
                        samples++;
                        if (title.startsWith('Plugin v')) { end = 'done'; break; }
                        if (problem.includes('sessions-only')) { end = 'needs you'; buttonAtEnd = has; break; }
                        if (has) button++;
                        await new Promise(r => setTimeout(r, 30));
                      }
                      const problem = sec()?.querySelector('[data-update-problem]')?.textContent.trim() ?? '';
                      {{CloseWindow}}
                      {{CloseSettings}}
                      return [end, 'button before the end: ' + button, 'button at the end: ' + buttonAtEnd, samples > 10 ? 'sampled' : 'few samples', problem].join('|');
                    })()
                    """, null, 1).ConfigureAwait(false);
                (PluginPhase Phase, PluginGate Gate)[] phases; lock (seen) phases = [.. seen];
                var from = Array.FindIndex(phases, x => x.Phase == PluginPhase.WaitingForIdle);
                var blocked = from >= 0 && phases.Skip(from).Any(x => x.Gate == PluginGate.Blocked);
                string[] order; lock (events) order = [.. events];
                if (held)
                {
                    check(run == "done|button before the end: 0|button at the end: false|sampled|" && machine.ConnectsInGap == 0 && machine.ConnectsHeldBack > 0 && machine.Restarts == 1
                            && string.Join(">", order) == "hold>restart>release" && !blocked && plugin.Restarted,
                        $"a slow machine's restart with the reconnect held: no connect reached the gap ({machine.ConnectsHeldBack} held back), verified clean after one restart, the gate never blocked, no Restart gateway button during it ('{run}', {string.Join(">", order)}, blocked={blocked})");
                }
                else
                {
                    var want = "needs you|button before the end: 0|button at the end: true|sampled|Slowpoke's gateway came back in sessions-only mode (no messaging, no api_server). Mercury retried once.";
                    check(run == want && machine.ConnectsInGap > 0 && machine.Restarts == 1 && machine.Starts == 1 && !blocked,
                        $"without the hold the same machine's own reconnect lets the sessions-only gateway win: retried once with a start (not another restart), then Needs you in plain words, and the Restart gateway button only at that settled end ('{run}', {machine.Restarts} restarts, {machine.Starts} starts, blocked={blocked})");
                }
                plugins.RemoveCheckPlugin(id);
            }
        }
        finally
        {
            plugins.RemoveCheckPlugin(id);
        }
    }
}
