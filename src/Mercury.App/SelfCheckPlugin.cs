using Mercury.Core.Gateway;
using Mercury.Core.Groups.Store;
using Mercury.Core.Plugin;

namespace Mercury.App;

/// <summary>
/// The self-check's Mercury plugin steps, on a FAKE machine only (in-memory files, a recording plugin switch, a restart that
/// only counts): This device's menu offers Install Mercury plugin, choosing it opens the confirm in Settings › Machines listing
/// each agent it writes and writes nothing, Install writes the files into every agent's plugins folder and turns the plugin on
/// for each, and afterwards the menu shows the installed version. No real machine is read or written.
/// </summary>
internal static class SelfCheckPlugin
{
    private sealed class FakeMachine : IPluginMachine
    {
        public MemoryMachineFiles Memory { get; } = new("/home/check/.hermes");
        public IMachineFiles Files => Memory;
        public List<string> Enabled { get; } = [];
        public int Restarts { get; private set; }

        public Task<IReadOnlyList<PluginProfile>> ProfilesAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PluginProfile>>([new("default", "/home/check/.hermes"), new("scribe", "/home/check/.hermes/profiles/scribe")]);

        public Task<bool> EnableAsync(string profile, CancellationToken ct)
        {
            Enabled.Add(profile);
            return Task.FromResult(false);
        }

        public Task RestartAsync(CancellationToken ct)
        {
            Restarts++;
            return Task.CompletedTask;
        }
    }

    private const string Wait = "const wait = (f, ms) => new Promise(res => { const s = performance.now(); const t = () => { const v = f(); if (v || performance.now() - s > ms) res(v); else setTimeout(t, 50); }; t(); });";

    public static async Task RunAsync(MercuryPluginService plugins, Func<string, Func<string, bool>?, int, Task<string>> js, Action<bool, string> check)
    {
        var before = MercuryPluginService.CheckMachine;
        var fake = new FakeMachine();
        MercuryPluginService.CheckMachine = host => host.IsLocal ? fake : null;
        var v = MercuryPluginPackage.Version;
        try
        {
            await plugins.RecheckAsync(GatewayRegistry.LocalId).ConfigureAwait(false);
            var menu = await js($$"""
                (async () => {
                  {{Wait}}
                  const header = document.querySelector('.device-header[data-device="local"]');
                  if (!header) return 'no header';
                  header.querySelector('.row-actions').click();
                  const menu = await wait(() => document.querySelector('.machine-actions-menu'), 3000);
                  if (!menu) return 'no menu';
                  const row = menu.querySelector('[data-action="mercury-plugin"]');
                  const label = row?.textContent.trim() ?? 'no row';
                  const enabled = !!row && !row.classList.contains('unavailable');
                  row?.click();
                  const card = await wait(() => document.querySelector('.settings-page .mver[data-machine-plugin="local"] [data-confirm="plugin"]'), 5000);
                  const plan = card ? [...card.querySelectorAll('[data-plan-line]')].map(l => l.textContent.trim()).join(';') : '';
                  return [label, enabled, !!card, plan].join('|');
                })()
                """, null, 1).ConfigureAwait(false);
            check(menu == $"Install Mercury plugin|true|true|default: install v{v};scribe: install v{v}" && fake.Memory.Writes.Count == 0 && fake.Enabled.Count == 0,
                $"This device's menu offers Install Mercury plugin; choosing it opens the confirm in Settings › Machines listing each agent, and nothing is written before Install ('{menu}', {fake.Memory.Writes.Count} writes)");

            var done = await js("""
                (async () => {
                  const wait = (f, ms) => new Promise(res => { const s = performance.now(); const t = () => { const v = f(); if (v || performance.now() - s > ms) res(v); else setTimeout(t, 50); }; t(); });
                  document.querySelector('.mver[data-machine-plugin="local"] [data-action="confirm-plugin"]')?.click();
                  const row = await wait(() => { const r = document.querySelector('.mver[data-machine-plugin="local"]'); return r?.dataset.phase === 'done' ? r : null; }, 5000);
                  if (!row) return 'no result: ' + (document.querySelector('.mver[data-machine-plugin="local"]')?.dataset.phase ?? 'no row');
                  return row.querySelector('[data-plugin-line]').textContent.trim() + '|' + (row.querySelector('[data-plugin-restart]') ? 'restart' : 'no restart');
                })()
                """, null, 1).ConfigureAwait(false);
            var expected = MercuryPluginPackage.Files.Count * 2;
            var landed = MercuryPluginPackage.Files.All(f => fake.Memory.Read(PluginPaths.File("/home/check/.hermes/profiles/scribe", f.Name)) == f.Text);
            check(done == $"v{v} · up to date|no restart" && fake.Memory.Writes.Count == expected && landed && string.Join(",", fake.Enabled) == "default,scribe" && fake.Restarts == 0,
                $"Install writes the plugin's files into each agent's plugins folder, turns it on for each through Hermes, and reports it up to date with no restart asked ('{done}', {fake.Memory.Writes.Count}/{expected} writes, enabled {string.Join(",", fake.Enabled)})");

            var after = await js("""
                (async () => {
                  const wait = (f, ms) => new Promise(res => { const s = performance.now(); const t = () => { const v = f(); if (v || performance.now() - s > ms) res(v); else setTimeout(t, 50); }; t(); });
                  document.body.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
                  await wait(() => !document.querySelector('.settings-page'), 3000);
                  const header = document.querySelector('.device-header[data-device="local"]');
                  header.querySelector('.row-actions').click();
                  const menu = await wait(() => document.querySelector('.machine-actions-menu'), 3000);
                  const row = menu?.querySelector('[data-action="mercury-plugin"]');
                  const out = (row?.textContent.trim() ?? 'no row') + '|' + (row?.classList.contains('unavailable') ?? false);
                  document.body.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
                  document.dispatchEvent(new MouseEvent('mousedown', { bubbles: true }));
                  await wait(() => !document.querySelector('.machine-actions-menu'), 3000);
                  return out;
                })()
                """, null, 1).ConfigureAwait(false);
            check(after == $"Mercury plugin v{v}|true", $"after the install the menu names the installed version, with nothing to run ('{after}')");
        }
        finally
        {
            MercuryPluginService.CheckMachine = before;
            await plugins.RecheckAsync(GatewayRegistry.LocalId).ConfigureAwait(false);
        }
    }
}
