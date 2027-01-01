using Mercury.Core.Gateway.Health;
using Mercury.Core.Groups.Store;

namespace Mercury.App;

/// <summary>
/// The self-check's serve keeper steps (docs/serve-keeper.md), on a fake machine only: This device is made to offer a network address
/// and to keep its files in memory, Settings › Machines › Keep Mercury's connection running is switched on (serve.json written with the
/// offered host and port and no token; the token in its own file), the plugin's status is staged as given up (the row and the
/// machine's warning mark say so) and as external (managed by something else), and the switch is turned off again. Nothing reaches a
/// real machine's files.
/// </summary>
internal static class SelfCheckServeKeeper
{
    private const string Wait = "const wait = (f, ms) => new Promise(res => { const s = performance.now(); const t = () => { const v = f(); if (v || performance.now() - s > ms) res(v); else setTimeout(t, 50); }; t(); });";
    private const string Token = "self-check-token-7f3a";

    public static async Task RunAsync(GatewayHealthService health, Func<string, Func<string, bool>?, int, Task<string>> js, Action<bool, string> check)
    {
        var files = new MemoryMachineFiles("/h");
        GatewayHealthService.CheckServeOffer = id => id == "local" ? ServeSettings.ForConnection(new Uri("http://studio.example:9119"), false) : null;
        GatewayHealthService.CheckServeMachine = id => id == "local" ? (files, Token) : null;
        try
        {
            var on = await js($$"""
                (async () => {
                  {{Wait}}
                  document.querySelector('#rail-settings').click();
                  if (!await wait(() => document.querySelector('.settings-page'), 5000)) return 'no page';
                  document.querySelector('.settings-area-btn[data-area="machines"]').click();
                  const r = await wait(() => document.querySelector('.mserve[data-machine-serve="local"]'), 5000);
                  if (!r) return 'no row';
                  const before = r.querySelector('[data-serve-line]').textContent.trim();
                  r.querySelector('[data-field="keep-serve"]').click();
                  const after = await wait(() => { const t = r.querySelector('[data-serve-line]').textContent.trim(); return t !== before ? t : null; }, 5000);
                  return [before, after ?? 'unchanged', r.querySelector('[data-field="keep-serve"]').checked].join('|');
                })()
                """, null, 1).ConfigureAwait(false);
            var written = await files.ReadTextAsync("/h/mercury/serve.json").ConfigureAwait(false);
            var settings = ServeSettings.Parse(written);
            var token = await files.ReadTextAsync("/h/mercury/serve.token").ConfigureAwait(false);
            check(on == "Off|On · waiting for the machine to pick it up|true"
                  && settings == new ServeSettings(true, "studio.example", 9119, true, "mercury/serve.token")
                  && written?.Contains(Token, StringComparison.Ordinal) == false && token == Token,
                $"Settings › Machines › Keep Mercury's connection running writes serve.json with the machine's host and port and no token, the token in its own file ('{on}', settings {settings}, token file {(token == Token ? "holds the token" : "wrong")})");

            await files.WriteTextAsync("/h/mercury/serve-status.json",
                """{"version":1,"state":"gave-up","keeper_pid":1,"last_error":"studio.example never appeared on this machine in 10 min"}""").ConfigureAwait(false);
            await health.RefreshServeAsync("local").ConfigureAwait(false);
            var gaveUp = await js($$"""
                (async () => {
                  {{Wait}}
                  const r = document.querySelector('.mserve[data-machine-serve="local"]');
                  const line = await wait(() => { const t = r?.querySelector('[data-serve-line]').textContent.trim(); return t?.startsWith('On · gave up') ? t : null; }, 5000);
                  const m = await wait(() => document.querySelector('[data-machine-health="local"]'), 5000);
                  return [line ?? 'no line', m ? m.title : 'no mark'].join('|');
                })()
                """, null, 1).ConfigureAwait(false);
            check(gaveUp == "On · gave up: studio.example never appeared on this machine in 10 min|This device: Mercury stopped restarting its connection",
                $"a keeper that gave up shows the reason in Settings › Machines and the machine's warning mark ('{gaveUp}')");

            await files.WriteTextAsync("/h/mercury/serve-status.json", """{"version":1,"state":"external","keeper_pid":1,"serve_pid":4321}""").ConfigureAwait(false);
            await health.RefreshServeAsync("local").ConfigureAwait(false);
            var external = await js($$"""
                (async () => {
                  {{Wait}}
                  const r = document.querySelector('.mserve[data-machine-serve="local"]');
                  const line = await wait(() => { const t = r?.querySelector('[data-serve-line]').textContent.trim(); return t?.includes('something else') ? t : null; }, 5000);
                  const note = r?.querySelector('[data-serve-note]')?.textContent.trim() ?? 'no note';
                  const mark = document.querySelector('[data-machine-health="local"]') ? 'mark' : 'no mark';
                  return [line ?? 'no line', note.includes('pid 4321'), mark].join('|');
                })()
                """, null, 1).ConfigureAwait(false);
            check(external == "On · managed by something else|true|no mark",
                $"a serve the keeper didn't start reads \"managed by something else\" with its pid, and no warning ('{external}')");

            var off = await js($$"""
                (async () => {
                  {{Wait}}
                  const r = document.querySelector('.mserve[data-machine-serve="local"]');
                  r.querySelector('[data-field="keep-serve"]').click();
                  const line = await wait(() => { const t = r.querySelector('[data-serve-line]').textContent.trim(); return t === 'Off' ? t : null; }, 5000);
                  document.body.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
                  await wait(() => !document.querySelector('.settings-page'), 3000);
                  return line ?? 'unchanged';
                })()
                """, null, 1).ConfigureAwait(false);
            var after = ServeSettings.Parse(await files.ReadTextAsync("/h/mercury/serve.json").ConfigureAwait(false));
            check(off == "Off" && after == settings! with { Enabled = false },
                $"turning the switch off sets enabled false and keeps the rest ('{off}', {after})");
        }
        finally
        {
            GatewayHealthService.CheckServeOffer = null;
            GatewayHealthService.CheckServeMachine = null;
            health.SetFacts("local", new GatewayFacts());
        }
    }
}
