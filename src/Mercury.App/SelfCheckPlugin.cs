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

    // Quick waits so a restart's looks take no real time, a short cap so a stuck wait can't hang the run, and no real chats counted.
    private static void Quick(MachinePlugin plugin)
    {
        (plugin.RestartPoll, plugin.RestartMaxBackPolls, plugin.WaitCap, plugin.DoneClearAfter) = (TimeSpan.FromMilliseconds(150), 10, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1.5));
        plugin.RestartRetryDelay = TimeSpan.FromMilliseconds(300);
        plugin.MercuryWork = null;
    }

    private const string Wait = "const wait = (f, ms) => new Promise(res => { const s = performance.now(); const t = () => { const v = f(); if (v || performance.now() - s > ms) res(v); else setTimeout(t, 50); }; t(); });";

    public static async Task RunAsync(BrowserWindow window, MercuryPluginService plugins, TabStore tabs, ChatHub hub, string? localAgent,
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
            await plugins.ResetAsync(GatewayPool.LocalId).ConfigureAwait(false);

            // The panel: This device shows the setup card with each agent's gap, not its agents.
            var card = await js($$"""
                (async () => {
                  {{Wait}}
                  const group = [...document.querySelectorAll('.device-group')].find(g => g.querySelector(':scope > .device-header[data-device="local"]'));
                  if (!group) return 'no section';
                  if (group.querySelector('.device-header').getAttribute('aria-expanded') === 'false') group.querySelector('.device-header').click();
                  const gate = await wait(() => group.querySelector('[data-plugin-gate="local"][data-gate="blocked"]'), 5000);
                  if (!gate) return 'no card';
                  const agents = [...gate.querySelectorAll('[data-gate-agent]')].map(a => a.dataset.gateAgent + '=' + a.querySelector('.muted').textContent.trim()).join(';');
                  return [gate.querySelector('[data-gate-title]').textContent.trim(), agents, group.querySelectorAll('.profile-card').length, gate.querySelector('[data-action=gate-install]')?.textContent.trim() ?? ''].join('|');
                })()
                """, null, 1).ConfigureAwait(false);
            check(card == "Mercury needs its plugin on This device|default=not installed;scribe=not installed|0|Install",
                $"a machine without the Mercury plugin is gated: its section shows the setup card listing each agent's gap, and none of its agents ('{card}')");

            // A chat opened there gets no session (no chat traffic) and shows the same card.
            var newTab = tabs.NewChat(localAgent ?? "default");
            probe = newTab.Id;
            var pane = await js($$"""
                (async () => {
                  {{Wait}}
                  const p = await wait(() => document.querySelector('.tabpane[data-tab="{{newTab.Id}}"] [data-gated-chat="local"] [data-plugin-gate]'), 5000);
                  return p ? 'card' : 'none';
                })()
                """, null, 1).ConfigureAwait(false);
            check(pane == "card" && hub.Get(newTab.Id) is null, $"a chat on the gated machine shows the setup card and gets no session ('{pane}')");
            if (shots is not null) await SelfCheckConnections.ShotAsync(window, shots, "plugin-gate-card.png").ConfigureAwait(false);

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

            // Install in the card: the card already lists each agent, so its button installs straight away (no second list). The second
            // agent needs a gateway restart, which follows on its own (no second confirm).
            var local = plugins.Find(GatewayPool.LocalId);
            var localWork = local?.MercuryWork;
            if (local is not null) { Quick(local); local.RestartMaxBackPolls = 3; }
            var confirm = await js($$"""
                (async () => {
                  {{Wait}}
                  const gate = document.querySelector('.device-group [data-plugin-gate="local"]');
                  const agents = [...gate.querySelectorAll('[data-gate-agent]')].map(l => l.dataset.gateAgent).join(';');
                  gate.querySelector('[data-action="gate-install"]').click();
                  await new Promise(r => setTimeout(r, 100));
                  return [agents, gate.querySelector('[data-confirm="plugin"]') ? 'second confirm' : 'none'].join('|');
                })()
                """, null, 1).ConfigureAwait(false);
            check(confirm == "default;scribe|none",
                $"the setup card lists each agent and its Install runs without a second confirm repeating the list ('{confirm}')");

            var done = await js($$"""
                (async () => {
                  {{Wait}}
                  const group = [...document.querySelectorAll('.device-group')].find(g => g.querySelector(':scope > .device-header[data-device="local"]'));
                  const open = await wait(() => !group.querySelector('[data-plugin-gate][data-gate="blocked"]') && group.querySelector('.profile-card'), 8000);
                  const chat = await wait(() => document.querySelector('.tabpane[data-tab="{{newTab.Id}}"] .chat'), 5000);
                  return [!!open, !!chat].join('|');
                })()
                """, null, 1).ConfigureAwait(false);
            var expected = MercuryPluginPackage.Files.Count * 2;
            var landed = MercuryPluginPackage.Files.All(f => fake.Memory.Read(PluginPaths.File("/home/check/.hermes/profiles/scribe", f.Name)) == f.Text);
            check(done == "true|true" && fake.Memory.Writes.Count == expected && landed && string.Join(",", fake.Enabled) == "default,scribe" && !plugins.Blocks(GatewayPool.LocalId),
                $"confirming writes the plugin into each agent's folder, turns it on for each, and opens the gate: agents and the chat come back ('{done}', {fake.Memory.Writes.Count}/{expected} writes, enabled {string.Join(",", fake.Enabled)})");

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

            // The restart the install owes runs by itself once the machine is idle; this gateway keeps its old pid, so the machine's section
            // says no new gateway came up and gives the fix, with no restart confirm on the way.
            var notBack = await js($$"""
                (async () => {
                  {{Wait}}
                  const failed = await wait(() => document.querySelector('[data-plugin-after="local"] [data-result="plugin-failed"]'), 8000);
                  return (failed ? failed.textContent.trim() : 'no failure') + '|' + (document.querySelector('[data-plugin-after="local"] [data-action="confirm-restart"]') ? 'asked' : 'not asked');
                })()
                """, null, 1).ConfigureAwait(false);
            check(fake.Restarts == 1 && notBack.Contains("This device", StringComparison.Ordinal) && notBack.Contains("schtasks /Run /TN Hermes_Gateway", StringComparison.Ordinal) && notBack.EndsWith("|not asked", StringComparison.Ordinal),
                $"the restart an install needs runs without a second confirm, and one that leaves the old gateway pid shows that no new gateway came up, with the machine's start command ('{notBack}', {fake.Restarts} restarts)");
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
                  const gateRestart = document.querySelector('[data-plugin-gate="local"] [data-gate-restart]')?.textContent.trim() ?? 'no gate line';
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
                  return [gateRestart, words, text, wait2.textContent.trim(), buttons, document.querySelectorAll('[data-confirm="plugin-restart"]').length].join('|');
                })()
                """, null, 1).ConfigureAwait(false);
            var v = MercuryPluginPackage.Version;
            check(waiting == $"Its gateway restarts once no agent there is working.|Update the Mercury plugin on This device to v{v}? Adds the plugin to each agent below and turns it on. Its gateway restarts once no agent there is working.|Waiting for agents on This device to finish…|Still running: Fix login, Nightly digest|Cancel,Restart now|0"
                && outdated.Restarts == 0,
                $"updating takes one confirm that says up front the gateway restarts once idle; while agents work it waits, names them and offers Restart now and Cancel, with no restart yet ('{waiting}', {outdated.Restarts} restarts)");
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
                  const offer = await wait(() => document.querySelector('.settings-page [data-update-all-offer] [data-action="update-all"]'), 5000);
                  if (!offer) return 'no offer';
                  const label = offer.textContent.trim();
                  offer.click();
                  const confirm = await wait(() => document.querySelector('.settings-page [data-confirm="update-all"]'), 3000);
                  if (!confirm) return 'no confirm';
                  confirm.scrollIntoView({ block: 'center' });
                  const lines = [...confirm.querySelectorAll('[data-update-all-machine]')].map(li => li.textContent.trim()).join(';');
                  return [label, confirm.querySelector('strong').textContent.trim(), lines].join('|');
                })()
                """, null, 1).ConfigureAwait(false);
            check(confirmAll == $"Update all (2 machines)|Update the Mercury plugin on 2 machines to v{v}?|Studio: v0.0.1 → v{v};Laptop: v0.0.1 → v{v}" && studio.Memory.Writes.Count == 0,
                $"with two machines out of date Settings > Machines offers Update all, whose one confirm lists both and writes nothing yet ('{confirmAll}')");
            if (shots is not null) await SelfCheckConnections.ShotAsync(window, shots, "plugin-update-all-confirm.png").ConfigureAwait(false);

            var lines = await js($$"""
                (async () => {
                  {{Wait}}
                  document.querySelector('.settings-page [data-action="confirm-update-all"]').click();
                  const ready = await wait(() => {
                    const s = document.querySelector('.settings-page [data-update-all-line="check-studio"]');
                    const l = document.querySelector('.settings-page [data-update-all-line="check-laptop"]');
                    return s && l && s.dataset.step === 'waitingforagents' && s.querySelector('.update-all-text').textContent.trim() === 'Waiting for agents to finish' && l.dataset.step === 'needsyou' ? [s, l] : null;
                  }, 8000);
                  if (!ready) return 'no lines: ' + [...document.querySelectorAll('.settings-page [data-update-all-line]')].map(li => li.dataset.step).join(',');
                  ready[0].scrollIntoView({ block: 'center' });
                  return ready.map(li => li.querySelector('.update-all-name').textContent.trim() + '=' + li.querySelector('.update-all-text').textContent.trim()).join(';');
                })()
                """, null, 1).ConfigureAwait(false);
            check(lines == "Studio=Waiting for agents to finish;Laptop=Needs you: no service brings its gateway back (run hermes gateway install, then hermes gateway start there)" && studio.Restarts == 0 && laptop.Restarts == 0,
                $"Update all runs each machine side by side with one line each: one waits for its agents, one without a service needs the person and is never restarted ('{lines}')");
            if (shots is not null) await SelfCheckConnections.ShotAsync(window, shots, "plugin-update-all-lines.png").ConfigureAwait(false);

            studio.Busy = false;
            var summary = await js($$"""
                (async () => {
                  {{Wait}}
                  const sum = await wait(() => document.querySelector('.settings-page [data-update-all-summary]'), 8000);
                  if (!sum) return 'no summary';
                  const text = sum.querySelector('span').textContent.trim();
                  const steps = [...document.querySelectorAll('.settings-page [data-update-all-line]')].map(li => li.dataset.step).join(',');
                  sum.querySelector('[data-action="dismiss-update-all"]').click();
                  const gone = await wait(() => !document.querySelector('.settings-page [data-update-all]'), 3000);
                  document.body.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
                  await wait(() => !document.querySelector('.settings-page'), 3000);
                  return [text, steps, gone ? 'gone' : 'stayed'].join('|');
                })()
                """, null, 1).ConfigureAwait(false);
            check(summary == "Updated 1 of 2 machines. Laptop needs you.|done,needsyou|gone" && studio.Restarts == 1 && laptop.Restarts == 0,
                $"when its agents stop the waiting machine restarts, and Update all ends with one summary naming the machine that needs the person ('{summary}', restarts {studio.Restarts}/{laptop.Restarts})");

            await RobustAsync(plugins, js, check).ConfigureAwait(false);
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
                  const offer = await wait(() => document.querySelector('.settings-page [data-update-all-offer] [data-action="update-all"]'), 5000);
                  if (!offer) return 'no offer';
                  const label = offer.textContent.trim();
                  offer.click();
                  const c = await wait(() => document.querySelector('.settings-page [data-confirm="update-all"]'), 3000);
                  if (!c) return 'no confirm';
                  c.scrollIntoView({ block: 'center' });
                  return [label, [...c.querySelectorAll('[data-update-all-machine]')].map(li => li.textContent.trim()).join(';')].join('|');
                })()
                """, null, 1).ConfigureAwait(false);
            check(confirm == $"Update all (4 machines)|This device: v0.0.1 → v{v};Studio: v0.0.1 → v{v};Laptop: v0.0.1 → v{v};Tower (still checking)",
                $"Update all counts a machine still being checked and lists it as such ('{confirm}')");

            var held = await js($$"""
                (async () => {
                  {{Wait}}
                  document.querySelector('.settings-page [data-action="confirm-update-all"]').click();
                  const ok = await wait(() => {
                    const get = id => document.querySelector(`.settings-page [data-update-all-line="${id}"]`);
                    const tw = get('robust-tower'), lo = get('local');
                    return tw && lo && tw.dataset.step === 'checking' && lo.dataset.step === 'waitingforothers' ? [tw, lo] : null;
                  }, 8000);
                  if (!ok) return 'no held lines: ' + [...document.querySelectorAll('.settings-page [data-update-all-line]')].map(li => li.dataset.step).join(',');
                  return ok.map(li => li.querySelector('.update-all-text').textContent.trim()).join(';');
                })()
                """, null, 1).ConfigureAwait(false);
            int localRestartsWhileHeld = local.Restarts;
            check(held == "Checking…;Waiting for the other machines to finish installing…" && localRestartsWhileHeld == 0,
                $"the machine still being checked reads Checking… and This device holds its restart while the others install ('{held}', {localRestartsWhileHeld} restarts)");

            towerRead.SetResult();
            await towerCheck.ConfigureAwait(false);
            laptopInstall.SetResult();
            var finished = await js($$"""
                (async () => {
                  {{Wait}}
                  const sum = await wait(() => document.querySelector('.settings-page [data-update-all-summary]'), 15000);
                  if (!sum) return 'no summary: ' + [...document.querySelectorAll('.settings-page [data-update-all-line]')].map(li => li.dataset.step + ':' + li.querySelector('.update-all-text').textContent.trim()).join(',');
                  const text = sum.querySelector('span').textContent.trim();
                  sum.querySelector('[data-action="dismiss-update-all"]').click();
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
                  const row = document.querySelector('[data-machine-plugin="local"]');
                  row.querySelector('[data-action="restart-gateway-again"]').click();
                  const done = await wait(() => row.querySelector('[data-result="plugin-done"]'), 10000);
                  {{CloseSettings}}
                  return done ? done.textContent.trim() : 'no done';
                })()
                """, null, 1).ConfigureAwait(false);
            check(fixedUp == $"Plugin v{v} installed · gateway restarted" && stuck.Restarts == 3,
                $"Restart gateway brings the platform up and the machine is then done ('{fixedUp}', {stuck.Restarts} restarts)");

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
                  const note = await wait(() => document.querySelector('.settings-page [data-update-all-resumed]'), 5000);
                  if (!note) return 'no resumed note';
                  const steps = [...document.querySelectorAll('.settings-page [data-update-all-line]')].map(li => li.dataset.updateAllLine + '=' + li.querySelector('.update-all-text').textContent.trim());
                  return [note.textContent.trim(), ...steps].join('|');
                })()
                """, null, 1).ConfigureAwait(false);
            check(resumed.StartsWith("Resumed after Mercury restarted|") && resumed.Contains("robust-x=Checking…"),
                $"a restarted Mercury shows the unfinished run as resumed, rechecking each machine ('{resumed}')");
            recheck.SetResult();
            await resume.ConfigureAwait(false);
            var after = await js($$"""
                (async () => {
                  {{Wait}}
                  const sum = await wait(() => document.querySelector('.settings-page [data-update-all-summary]'), 8000);
                  const text = sum ? sum.querySelector('span').textContent.trim() : 'no summary';
                  if (sum) sum.querySelector('[data-action="dismiss-update-all"]').click();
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
}
