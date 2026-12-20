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
        public MemoryPeerMachine Studio { get; } = new("studio-addr") { Env = { [PeerNames.ServerKey] = StudioKey, [PeerNames.ServerHost] = "studio-addr" } };

        public MemoryPeerMachine Tower { get; } = new("tower-addr");

        public MemoryPeerNetwork Net { get; } = new();

        public IReadOnlyList<PeerMachine> Machines(GroupState group) =>
            [new("local", "Studio", "studio", [localProfile], IsLocal: true), new(TowerId, "Tower", "tower", ["scribe-bot"])];

        public IPeerMachineApi? Api(string hostId) => hostId switch { "local" => Studio, TowerId => Tower, _ => null };

        public bool Online(string hostId) => hostId is "local" or TowerId;

        public string? FallbackHost(string hostId) => hostId == "local" ? "studio-addr" : "tower-addr";

        public IPeerProbe Probe => Net;

        public MemoryWorld Started()
        {
            Studio.Start();
            Tower.Start();
            Net["http://studio-addr:8642"] = Studio;
            Net["http://tower-addr:8642"] = Tower;
            return this;
        }
    }

    public static MemoryWorld World(string localProfile) => new MemoryWorld(localProfile).Started();

    public static async Task RunAsync(BrowserWindow window, MemoryWorld world, string localProfile, Func<string, Func<string, bool>?, int, Task<string>> js, Action<bool, string> check)
    {
        const string Section = "document.querySelector('.tabpane.active [data-connections]')";
        string Links() => $"[...{Section}?.querySelectorAll('[data-link]') ?? []].map(l => l.dataset.link + '=' + l.dataset.status).join(',')";
        var shots = Environment.GetEnvironmentVariable("MERCURY_CHECK_SHOTS");

        var before = await js(Links(), v => v.Contains("=broken", StringComparison.Ordinal), 100).ConfigureAwait(false);
        check(before == $"local>{TowerId}=broken,{TowerId}>local=broken", $"Connections lists both directions as not linked in plain words ('{before}')");
        var reason = await js($"{Section}?.querySelector('[data-link=\"local>{TowerId}\"] .conn-reason')?.textContent ?? ''", v => v.Length > 0, 50).ConfigureAwait(false);
        check(reason.StartsWith("Studio has no link to Tower", StringComparison.Ordinal), $"each direction says why ('{reason}')");

        // The composer's hint for a member on an unlinked machine jumps to the section.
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
        var focused = await js("document.activeElement?.closest('[data-connections]') && document.activeElement.tagName === 'H3' ? 'yes' : ''", v => v == "yes", 50).ConfigureAwait(false);
        check(focused == "yes", "the hint brings the Connections section into view");

        // Link machines: an in-page confirm lists every change per machine, with no key value.
        await js($"(() => {{ {Section}.querySelector('[data-action=link-machines]').click(); return 'ok'; }})()", null, 1).ConfigureAwait(false);
        var confirm = await js($"{Section}?.querySelector('[data-connections-confirm]')?.innerText ?? ''", v => v.Length > 0, 50).ConfigureAwait(false);
        var machines = await js($"[...{Section}.querySelectorAll('[data-confirm-machine]')].map(m => m.dataset.confirmMachine + ':' + m.querySelectorAll('li').length).join(',')", null, 1).ConfigureAwait(false);
        check(machines == $"Tower:6,Studio:{(PeerNames.IsRootProfile(localProfile) ? 2 : 3)}" && confirm.Contains("Restart the gateway", StringComparison.Ordinal) && !confirm.Contains(StudioKey, StringComparison.Ordinal)
            && world.Studio.Calls.All(c => !c.StartsWith("set", StringComparison.Ordinal)) && world.Tower.Calls.All(c => !c.StartsWith("set", StringComparison.Ordinal)),
            $"Link machines first shows what changes on which machine, without key values, and writes nothing yet ('{machines}')");
        if (shots is not null) await ShotAsync(window, shots, "connections-confirm.png").ConfigureAwait(false);

        await js($"(() => {{ {Section}.querySelector('[data-action=confirm-link]').click(); return 'ok'; }})()", null, 1).ConfigureAwait(false);
        var result = await js($"{Section}?.querySelector('[data-connections-result]')?.textContent ?? ''", v => v.Length > 0, 100).ConfigureAwait(false);
        var after = await js(Links(), null, 1).ConfigureAwait(false);
        var steps = await js($"[...{Section}.querySelectorAll('[data-connections-run] li')].map(l => l.dataset.state).join(',')", null, 1).ConfigureAwait(false);
        check(result == "Checked: all 2 links work." && after == $"local>{TowerId}=linked,{TowerId}>local=linked" && steps.Split(',').All(s => s == "done")
            && world.Tower.Restarts == 1 && world.Studio.Env[PeerNames.KeyVar("tower")] == world.Tower.Env[PeerNames.ServerKey],
            $"confirming runs every step with progress and the read-back shows both directions linked ('{result}' {after} [{steps}])");
        var hintGone = await js("document.querySelector('.tabpane.active [data-not-linked]') ? 'shown' : 'gone'", v => v == "gone", 50).ConfigureAwait(false);
        check(hintGone == "gone", "once linked, the composer's hint is gone");
        if (shots is not null) await ShotAsync(window, shots, "connections-linked.png").ConfigureAwait(false);

        // Test reads the far machine's Bot Chat lookup with the stored key; nothing is sent.
        await js($"(() => {{ {Section}.querySelector('[data-link=\"local>{TowerId}\"] [data-action=test-link]').click(); return 'ok'; }})()", null, 1).ConfigureAwait(false);
        var test = await js($"{Section}?.querySelector('[data-link=\"local>{TowerId}\"] [data-test]')?.textContent ?? ''", v => v.Length > 0, 50).ConfigureAwait(false);
        check(test.StartsWith("Studio reaches Tower", StringComparison.Ordinal) && world.Net.Lookups.Count > 0 && world.Net.Sends.Count == 0,
            $"Test reads through the peer path and sends nothing ('{test}')");

        // Unlink asks in place, then removes that one direction.
        await js($"(() => {{ {Section}.querySelector('[data-link=\"local>{TowerId}\"] [data-action=unlink]').click(); return 'ok'; }})()", null, 1).ConfigureAwait(false);
        await js($"{Section}?.querySelector('[data-unlink-confirm]') ? 'ok' : ''", v => v == "ok", 50).ConfigureAwait(false);
        await js($"(() => {{ {Section}.querySelector('[data-action=confirm-unlink]').click(); return 'ok'; }})()", null, 1).ConfigureAwait(false);
        var unlinked = await js(Links(), v => v.StartsWith($"local>{TowerId}=broken", StringComparison.Ordinal), 100).ConfigureAwait(false);
        check(unlinked == $"local>{TowerId}=broken,{TowerId}>local=linked" && !world.Studio.Peers.ContainsKey("tower") && world.Studio.Restarts == 0,
            $"Unlink removes only that direction, without a restart ('{unlinked}')");
    }

    private static async Task ShotAsync(BrowserWindow window, string dir, string name)
    {
        await Task.Delay(400).ConfigureAwait(false);
        var image = await window.CapturePageAsync().ConfigureAwait(false);
        var png = image.ToPng(2.0);
        Directory.CreateDirectory(dir);
        await File.WriteAllBytesAsync(Path.Combine(dir, name), png.Length > 0 ? png : image.ToPng()).ConfigureAwait(false);
        Console.WriteLine($"SHOT {Path.Combine(dir, name)}");
    }
}
