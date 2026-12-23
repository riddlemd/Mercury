using System.Text.Json.Nodes;
using Mercury.Core.Gateway.Health;
using Mercury.Core.Groups;
using Riftway;

namespace Mercury.App;

/// <summary>
/// The self-check's machine-name steps (docs/mercury-plugin.md § Which member am I), on staged facts only: This device is made to hold a
/// member whose group file names it differently from its hostname, the chats panel's header shows the amber name mark, Settings › Machines
/// shows the "Name in collab groups" row, and typing the group's name there saves it through a RECORDING write (never the real config) and
/// clears the mark. Nothing here reads or writes a real machine's config.
/// </summary>
internal static class SelfCheckMachineName
{
    private const string Wait = "const wait = (f, ms) => new Promise(res => { const s = performance.now(); const t = () => { const v = f(); if (v || performance.now() - s > ms) res(v); else setTimeout(t, 50); }; t(); });";

    public static async Task RunAsync(GatewayHealthService health, Func<string, Func<string, bool>?, int, Task<string>> js, Action<bool, string> check)
    {
        var before = health.MemberMachines;
        var written = new List<string>();
        GatewayHealthService.CheckWrite = (_, patch) => { written.Add(patch.ToJsonString()); return Task.CompletedTask; };
        try
        {
            health.MemberMachines = _ => ["Studio-Mac"];
            health.SetFacts("local", new GatewayFacts { Hostname = "host-7" });

            var mark = await js($$"""
                (async () => {
                  {{Wait}}
                  const m = await wait(() => document.querySelector('[data-machine-health="local"]'), 5000);
                  return m ? [m.dataset.severity, m.title].join('|') : 'no mark';
                })()
                """, null, 1).ConfigureAwait(false);
            check(mark == "amber|This device: its name doesn't match the collab group",
                $"a machine that hosts a group member under a name its hostname doesn't match shows the amber name mark in the chats panel ('{mark}')");

            var row = await js($$"""
                (async () => {
                  {{Wait}}
                  document.querySelector('#rail-settings').click();
                  if (!await wait(() => document.querySelector('.settings-page'), 5000)) return 'no page';
                  document.querySelector('.settings-area-btn[data-area="machines"]').click();
                  const r = await wait(() => document.querySelector('.mname[data-machine-name="local"]'), 5000);
                  if (!r) return 'no row';
                  const input = r.querySelector('[data-field="collab-name"]');
                  const before = [r.querySelector('[data-name-line]').textContent.trim(), input.placeholder, input.value].join('~');
                  input.value = 'Studio-Mac';
                  input.dispatchEvent(new Event('change', { bubbles: true }));
                  const line = await wait(() => { const t = r.querySelector('[data-name-line]').textContent.trim(); return t.includes('setting') ? t : null; }, 5000);
                  return before + '|' + (line ?? 'unchanged');
                })()
                """, null, 1).ConfigureAwait(false);
            check(row == "Using the computer's name: host-7~host-7~|Using the setting: Studio-Mac" && written.SequenceEqual(["""{"mercury":{"machine_name":"Studio-Mac"}}"""]),
                $"Settings › Machines shows \"Name in collab groups\" with the hostname as its placeholder, and typing the group's name saves mercury.machine_name through the config write ('{row}', wrote {string.Join(';', written)})");

            var gone = await js($$"""
                (async () => {
                  {{Wait}}
                  document.body.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
                  await wait(() => !document.querySelector('.settings-page'), 3000);
                  return (await wait(() => !document.querySelector('[data-machine-health="local"]'), 5000)) ? 'cleared' : 'still shown';
                })()
                """, null, 1).ConfigureAwait(false);
            check(gone == "cleared", $"the name mark clears once the machine's name matches the group ('{gone}')");
        }
        finally
        {
            GatewayHealthService.CheckWrite = null;
            health.MemberMachines = before;
            health.SetFacts("local", new GatewayFacts());
        }
    }
}
