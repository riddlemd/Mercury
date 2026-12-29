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
/// the files, turns the plugin on for each agent and opens the gate. No real machine is read or written.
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

            // Install in the card: the card already lists each agent, so its button installs straight away (no second list).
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
            check(done == "true|true" && fake.Memory.Writes.Count == expected && landed && string.Join(",", fake.Enabled) == "default,scribe" && fake.Restarts == 0 && !plugins.Blocks(GatewayPool.LocalId),
                $"confirming writes the plugin into each agent's folder, turns it on for each, and opens the gate: agents and the chat come back, no restart asked ('{done}', {fake.Memory.Writes.Count}/{expected} writes, enabled {string.Join(",", fake.Enabled)})");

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

            // The restart the install owes: the gateway keeps its old pid, so the card says no new gateway came up and gives the fix.
            if (plugins.Find(GatewayPool.LocalId) is { } owed) (owed.RestartPoll, owed.RestartMaxBackPolls) = (TimeSpan.Zero, 3);
            var notBack = await js($$"""
                (async () => {
                  {{Wait}}
                  const after = await wait(() => document.querySelector('[data-plugin-after="local"] [data-action="restart-gateway"]'), 5000);
                  if (!after) return 'no restart offer';
                  after.click();
                  const go = await wait(() => document.querySelector('[data-plugin-after="local"] [data-action="confirm-restart"]'), 3000);
                  if (!go) return 'no confirm';
                  go.click();
                  const failed = await wait(() => document.querySelector('[data-plugin-after="local"] [data-result="plugin-failed"]'), 8000);
                  return failed ? failed.textContent.trim() : 'no failure';
                })()
                """, null, 1).ConfigureAwait(false);
            check(fake.Restarts == 1 && notBack.Contains("This device", StringComparison.Ordinal) && notBack.Contains("schtasks /Run /TN Hermes_Gateway", StringComparison.Ordinal),
                $"a restart that leaves the old gateway pid shows that no new gateway came up, with the machine's start command, not a done card ('{notBack}', {fake.Restarts} restarts)");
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
}
