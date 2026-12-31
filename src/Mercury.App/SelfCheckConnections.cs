using Mercury.Core.Peers;
using Riftway;

namespace Mercury.App;

/// <summary>
/// The self-check's Connections step: the group view's Connections section driven against two memory machines (never a real
/// one): plain statuses, the composer's hint jumping to the section, an in-page confirm listing every change with no key in
/// it, a run that ends verified, Test reading without sending, and Unlink. <c>MERCURY_CHECK_SHOTS=&lt;dir&gt;</c> saves pictures.
/// </summary>
internal static class SelfCheckConnections
{
    public const string TowerId = "check-tower";
    private const string StudioKey = "k-studio-check-0123456789abcdef";

    internal sealed class MemoryWorld(string localProfile) : IPeerWorld
    {
        public MemoryPeerMachine Studio { get; } = new("100.64.0.1") { Env = { [PeerNames.ServerKey] = StudioKey, [PeerNames.ServerHost] = "100.64.0.1" } };

        public MemoryPeerMachine Tower { get; } = new("100.64.0.2");

        public MemoryPeerNetwork Net { get; } = new();

        public IReadOnlyList<PeerMachine> Machines(GroupState group) =>
            [new("local", "Studio", "studio", [localProfile], IsLocal: true), new(TowerId, "Tower", "tower", ["scribe-bot"])];

        public IPeerMachineApi? Api(string hostId) => hostId switch { "local" => Studio, TowerId => Tower, _ => null };

        public bool Online(string hostId) => hostId is "local" or TowerId;

        public string? FallbackHost(string hostId) => hostId == "local" ? "100.64.0.1" : "100.64.0.2";

        public IPeerProbe Probe => Net;

        public MemoryWorld Started()
        {
            Studio.Start();
            Tower.Start();
            Net["http://100.64.0.1:8642"] = Studio;
            Net["http://100.64.0.2:8642"] = Tower;
            return this;
        }
    }

    // Clicks an element once it exists (a Blazor render after the previous click).
    internal static string Wait(string selector) =>
        "(async () => { const t = performance.now(); let e; while (!(e = document.querySelector('" + selector + "')) && performance.now() - t < 5000) await new Promise(r => setTimeout(r, 50)); e?.click(); return e ? 'ok' : 'missing'; })()";

    // Opens a group's own tab from the panel: a group row folds open, and its Group chat row is what opens the tab.
    internal static string OpenGroup(string key) =>
        "(async () => { const wait = async (sel) => { const t = performance.now(); let e; while (!(e = document.querySelector(sel)) && performance.now() - t < 8000) await new Promise(r => setTimeout(r, 50)); return e; };"
        + " const chatSel = '.group-chat-row[data-group-chat=" + key + "]'; const row = await wait('.group-row[data-group=" + key + "]'); if (!row) return 'no row';"
        + " if (!document.querySelector(chatSel)) row.click(); const chat = await wait(chatSel); chat?.click(); return chat ? 'ok' : 'no chat row'; })()";

    public static MemoryWorld World(string localProfile) => new MemoryWorld(localProfile).Started();

    public static async Task RunAsync(BrowserWindow window, MemoryWorld world, string localProfile, Func<string, Func<string, bool>?, int, Task<string>> js, Action<bool, string> check)
    {
        const string Section = "document.querySelector('.tabpane.active [data-connections]')";
        string Links() => $"[...{Section}?.querySelectorAll('[data-link]') ?? []].map(l => l.dataset.link + '=' + l.dataset.sends + '/' + l.dataset.receives).join(',')";
        var shots = Environment.GetEnvironmentVariable("MERCURY_CHECK_SHOTS");

        // A member chip on an unlinked machine says so; the composer's hint says it for the chosen member, and both lead to
        // Group settings › Connections (the section lives there now). Chips sit on the Members tab, the composer on Conversation.
        await js(Wait(".tabpane.active [data-group-tab=members]"), v => v == "ok", 5).ConfigureAwait(false);
        var chip = await js("document.querySelector('.tabpane.active [data-chip-not-linked]')?.textContent?.trim() ?? ''", v => v.Length > 0, 100).ConfigureAwait(false);
        check(chip == "Not linked — Set up connections", $"a member chip on an unlinked machine says 'Not linked — Set up connections' ('{chip}')");
        await js(Wait(".tabpane.active [data-group-tab=conversation]"), v => v == "ok", 5).ConfigureAwait(false);
        await Task.Delay(150).ConfigureAwait(false);
        await js($$"""
            (() => {
              const to = document.querySelector('.tabpane.active [data-group-to]');
              to.value = '{{localProfile}}'; to.dispatchEvent(new Event('change', { bubbles: true }));
              return 'ok';
            })()
            """, null, 1).ConfigureAwait(false);
        var hint = await js("document.querySelector('.tabpane.active [data-not-linked] button')?.textContent?.trim() ?? ''", v => v.Length > 0, 50).ConfigureAwait(false);
        check(hint == "Not linked — Set up connections", $"the composer hints that the chosen member's machine isn't linked ('{hint}')");
        await js("(() => { document.querySelector('.tabpane.active [data-not-linked] button')?.click(); return 'ok'; })()", null, 1).ConfigureAwait(false);
        var opened = await js("document.querySelector('.tabpane.active [data-group-settings][data-section=connections] [data-connections]') ? 'yes' : ''", v => v == "yes", 100).ConfigureAwait(false);
        check(opened == "yes", "the hint opens Group settings at Connections");

        // One card per machine; a card with a problem starts open, with a row for the other machine saying what each direction needs.
        var before = await js(Links(), v => v.Contains("=fix", StringComparison.Ordinal), 100).ConfigureAwait(false);
        check(before == $"local>{TowerId}=fix/fix,{TowerId}>local=fix/fix", $"Connections shows one open card per machine with a row for the other, both directions needing a link ('{before}')");
        var reason = await js($"{Section}?.querySelector('[data-link=\"local>{TowerId}\"] .conn-why')?.textContent ?? ''", v => v.Length > 0, 50).ConfigureAwait(false);
        check(reason.StartsWith("Studio has no link to Tower", StringComparison.Ordinal), $"the row says why ('{reason}')");
        var fixAll = await js($"{Section}?.querySelector('[data-action=link-machines]')?.textContent?.trim() ?? ''", v => v.Length > 0, 50).ConfigureAwait(false);
        check(fixAll.StartsWith("Fix all (", StringComparison.Ordinal) && fixAll.EndsWith("steps)", StringComparison.Ordinal), $"the header offers Fix all with its step count ('{fixAll}')");

        // Link machines: an in-page confirm lists every change per machine, with no key value.
        await js($"(() => {{ {Section}.querySelector('[data-action=link-machines]').click(); return 'ok'; }})()", null, 1).ConfigureAwait(false);
        var confirm = await js($"{Section}?.querySelector('[data-connections-confirm]')?.innerText ?? ''", v => v.Length > 0, 50).ConfigureAwait(false);
        var machines = await js($"[...{Section}.querySelectorAll('[data-confirm-machine]')].map(m => m.dataset.confirmMachine + ':' + m.querySelectorAll('li').length).join(',')", null, 1).ConfigureAwait(false);
        check(machines == $"Tower:6,Studio:{(PeerNames.IsRootProfile(localProfile) ? 2 : 3)}" && confirm.Contains("Restart the gateway", StringComparison.Ordinal) && !confirm.Contains(StudioKey, StringComparison.Ordinal)
            && world.Studio.Calls.All(c => !c.StartsWith("set", StringComparison.Ordinal)) && world.Tower.Calls.All(c => !c.StartsWith("set", StringComparison.Ordinal)),
            $"Link machines first shows what changes on which machine, without key values, and writes nothing yet ('{machines}')");
        // The default opens a machine to the tailnet only: its own tailnet address, never 0.0.0.0; the restart asks with a box.
        var bind = await js($"{Section}?.querySelector('[data-connections-confirm]')?.innerText ?? ''", null, 1).ConfigureAwait(false);
        var ask = await js($"{Section}?.querySelector('[data-restart-ask] [data-field=restart]')?.checked + ''", null, 1).ConfigureAwait(false);
        check(bind.Contains("API_SERVER_HOST=100.64.0.2", StringComparison.Ordinal) && !bind.Contains("0.0.0.0", StringComparison.Ordinal) && ask == "true",
            $"the confirm opens the machine on its Tailscale address only and asks about the restart ('{ask}')");
        if (shots is not null) await ShotAsync(window, shots, "connections-confirm.png").ConfigureAwait(false);

        await js($"(() => {{ {Section}.querySelector('[data-action=confirm-link]').click(); return 'ok'; }})()", null, 1).ConfigureAwait(false);
        var result = await js($"{Section}?.querySelector('[data-connections-result]')?.textContent ?? ''", v => v.Length > 0, 100).ConfigureAwait(false);
        // Healthy cards fold on their own and say how many machines they send to and receive from.
        var after = await js($"[...{Section}.querySelectorAll('[data-card]')].map(c => c.dataset.card + ':' + (c.dataset.open === 'true') + ':' + c.querySelector('[data-pill]')?.textContent + ':' + (c.querySelector('[data-summary]')?.textContent ?? '')).join(',')", null, 1).ConfigureAwait(false);
        var steps = await js($"[...{Section}.querySelectorAll('[data-connections-run] li')].map(l => l.dataset.state).join(',')", null, 1).ConfigureAwait(false);
        check(result == "Checked: all 2 links work." && after == "local:false:Ready:1 of 1 send · 1 of 1 receive,check-tower:false:Ready:1 of 1 send · 1 of 1 receive" && steps.Split(',').All(s => s == "done")
            && world.Tower.Restarts == 1 && world.Studio.Env[PeerNames.KeyVar("tower")] == world.Tower.Env[PeerNames.ServerKey],
            $"confirming runs every step with progress and the read-back shows both directions linked ('{result}' {after} [{steps}])");
        if (shots is not null)
        {
            await ShotAsync(window, shots, "connections-linked.png").ConfigureAwait(false);
            // Picture only: one machine loses its API server key, so its card opens with the problem while the healthy one stays folded.
            var key = world.Studio.Env[PeerNames.ServerKey];
            world.Studio.Env.Remove(PeerNames.ServerKey);
            await js($"(() => {{ {Section}.querySelector('[data-action=connections-refresh]').click(); return 'ok'; }})()", null, 1).ConfigureAwait(false);
            await js($"{Section}?.querySelector('[data-card=\"local\"] [data-pill]')?.textContent ?? ''", v => v != "Ready" && v.Length > 0, 100).ConfigureAwait(false);
            await ShotAsync(window, shots, "connections-problem.png").ConfigureAwait(false);
            world.Studio.Env[PeerNames.ServerKey] = key;
            await js($"(() => {{ {Section}.querySelector('[data-action=connections-refresh]').click(); return 'ok'; }})()", null, 1).ConfigureAwait(false);
            await js($"{Section}?.querySelector('[data-card=\"local\"] [data-pill]')?.textContent ?? ''", v => v == "Ready", 100).ConfigureAwait(false);
        }
        await js(Wait(".tabpane.active [data-action=settings-back]"), null, 1).ConfigureAwait(false);
        var hintGone = await js("document.querySelector('.tabpane.active [data-group-composer]') && !document.querySelector('.tabpane.active [data-not-linked], .tabpane.active [data-chip-not-linked]') ? 'gone' : 'shown'", v => v == "gone", 100).ConfigureAwait(false);
        check(hintGone == "gone", "once linked, the composer's hint and the chips' hint are gone");
        await js(Wait(".tabpane.active [data-action=group-settings]"), null, 1).ConfigureAwait(false);
        await js(Wait(".tabpane.active [data-gs-section=connections]"), null, 1).ConfigureAwait(false);
        await js($"{Section} ? 'ok' : ''", v => v == "ok", 100).ConfigureAwait(false);

        // A click on a folded card's header opens it; the choice is kept for the card.
        await js($"(() => {{ {Section}.querySelector('[data-card=\"local\"] [data-fold=card]').click(); return 'ok'; }})()", null, 1).ConfigureAwait(false);
        var opened2 = await js($"{Section}?.querySelector('[data-card=\"local\"]')?.dataset.open ?? ''", v => v == "true", 50).ConfigureAwait(false);
        check(opened2 == "true", "clicking a folded card's header opens it");

        // Test reads the far machine's Bot Chat lookup with the stored key; nothing is sent.
        await js($"(() => {{ {Section}.querySelector('[data-link=\"local>{TowerId}\"] [data-action=row-menu]').click(); return 'ok'; }})()", null, 1).ConfigureAwait(false);
        await js(Wait($".tabpane.active [data-connections] [data-link=\"local>{TowerId}\"] [data-action=test-link]"), null, 1).ConfigureAwait(false);
        var test = await js($"{Section}?.querySelector('[data-link=\"local>{TowerId}\"] [data-test]')?.textContent ?? ''", v => v.Length > 0, 50).ConfigureAwait(false);
        check(test.StartsWith("Studio reaches Tower", StringComparison.Ordinal) && world.Net.Lookups.Count > 0 && world.Net.Sends.Count == 0,
            $"Test reads through the peer path and sends nothing ('{test}')");

        // Unlink asks in place, then removes that one direction.
        await js($"(() => {{ {Section}.querySelector('[data-link=\"local>{TowerId}\"] [data-action=row-menu]').click(); return 'ok'; }})()", null, 1).ConfigureAwait(false);
        await js(Wait($".tabpane.active [data-connections] [data-link=\"local>{TowerId}\"] [data-action=unlink]"), null, 1).ConfigureAwait(false);
        await js($"{Section}?.querySelector('[data-unlink-confirm]') ? 'ok' : ''", v => v == "ok", 50).ConfigureAwait(false);
        await js($"(() => {{ {Section}.querySelector('[data-action=confirm-unlink]').click(); return 'ok'; }})()", null, 1).ConfigureAwait(false);
        var unlinked = await js(Links(), v => v.StartsWith($"local>{TowerId}=fix", StringComparison.Ordinal), 100).ConfigureAwait(false);
        check(unlinked == $"local>{TowerId}=fix/works,{TowerId}>local=works/fix" && !world.Studio.Peers.ContainsKey("tower") && world.Studio.Restarts == 0,
            $"Unlink removes only that direction, without a restart ('{unlinked}')");
        await js(Wait(".tabpane.active [data-action=settings-back]"), null, 1).ConfigureAwait(false);
    }

    internal static async Task ShotAsync(BrowserWindow window, string dir, string name)
    {
        await Task.Delay(400).ConfigureAwait(false);
        var image = await window.CapturePageAsync().ConfigureAwait(false);
        var png = image.ToPng(2.0);
        Directory.CreateDirectory(dir);
        await File.WriteAllBytesAsync(Path.Combine(dir, name), png.Length > 0 ? png : image.ToPng()).ConfigureAwait(false);
        Console.WriteLine($"SHOT {Path.Combine(dir, name)}");
    }
}
