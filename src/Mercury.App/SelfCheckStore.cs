using Mercury.Core.Groups;
using Mercury.Core.Groups.Store;
using Mercury.Core.Shell;
using Mercury.Core.Tabs;
using Riftway;

namespace Mercury.App;

/// <summary>
/// The self-check's group-store steps, on IN-MEMORY machines only (this Mac's stand-in and a far Windows one): nothing reaches
/// a real machine's files or the real layout. Another Mercury instance writes the home and this one's
/// save is refused with who did it, then Reload; a bot's board edit on its own machine's mirror shows after a sync tick; the home
/// going offline turns the group read-only; Make home moves it; and Import group file… (the picker stood in by a temp file) shows the imported group once.
/// </summary>
internal static class SelfCheckStore
{
    private const string Pane = ".tabpane.active ";

    public static async Task RunAsync(BrowserWindow window, GroupsService groups, TabStore tabs, ShellLayoutStore layout,
        Func<string, Func<string, bool>?, int, Task<string>> js, Action<bool, string> check)
    {
        Task<string> Q(string expr, Func<string, bool>? done = null, int tries = 100) => js(expr, done, tries);
        Task Click(string selector) => Q(SelfCheckConnections.Wait(selector), v => v == "ok", 1);
        var shots = Environment.GetEnvironmentVariable("MERCURY_CHECK_SHOTS");
        var host = GroupMembership.ShortHost(GroupsService.LocalNames[0]);
        var localOnline = true;
        var mac = new MemoryMachineFiles("/home/check/.hermes");
        var far = new MemoryMachineFiles(@"C:\Hermes\check");
        IReadOnlyList<StoreMachine> Machines() =>
        [
            new("local", "This device", host, true, localOnline, mac, GroupsService.LocalNames),
            new("far", "far", "far", false, true, far),
        ];
        var pickDir = Path.Combine(Path.GetTempPath(), $"mercury-store-import-{Environment.ProcessId}");
        var before = GroupStoreService.CheckMachines;
        GroupStoreService.Paused = true;
        GroupStoreService.CheckMachines = Machines;
        var store = groups.Shared;
        try
        {
            var text = $"---\ngroup: Store Check\ngoal: Check the store.\nmembers:\n  - profile: near\n    machine: {host}\n    reach: {host.ToLowerInvariant()}/near\n    agent_id: 0f8e4b2a-1111-4222-8333-000000000001\n  - profile: farbot\n    machine: far\n    reach: far/farbot\n    agent_id: 0f8e4b2a-1111-4222-8333-000000000002\n---\n# Store Check\n\n## Board\n### {host.ToLowerInvariant()}/near\n- Now: near\n\n### far/farbot\n- Now: far\n";
            var made = await store.Engine.CreateAsync(text, "local", () => "c0ffee").ConfigureAwait(false);
            await store.RefreshAsync().ConfigureAwait(false);
            const string Key = "store-check-c0ffee";
            check(made is null && mac.Exists(StorePaths.GroupFile(mac.Home, Key)) && far.Exists(StorePaths.GroupFile(far.Home, Key)),
                $"a new store group is written to its home and mirrored to the other member's machine ({made})");

            await Q(SelfCheckConnections.OpenGroup(Key), v => v == "ok", 1).ConfigureAwait(false);
            var line = await Q($"(() => {{ const l = document.querySelector('{Pane}[data-group-view={Key}] [data-store-line=store]'); return l ? l.dataset.storeHome + '|' + l.dataset.storeRev + '|' + l.textContent.replace(/\\s+/g, ' ').trim() : ''; }})()",
                v => v.Length > 0).ConfigureAwait(false);
            check(line == $"{host}|1|", $"the group page knows the store home and rev but shows no store line under the title ('{line}')");
            if (shots is not null) await SelfCheckConnections.ShotAsync(window, shots, "group-store-header.png").ConfigureAwait(false);

            // Another Mercury writes the home; this one's save is refused and names it, Reload picks theirs up, the save then lands.
            var other = new HermesGroupStore(Machines, () => new InstanceIdentity("i-other", "Mercury on other"));
            await other.RefreshAsync().ConfigureAwait(false);
            var theirs = await other.EditAsync(Key, t => GroupFileEditor.SetHeader(t, "Store Check", "Theirs.", null), "settings").ConfigureAwait(false);
            await Click($"{Pane}[data-action=group-settings]").ConfigureAwait(false);
            await Q($"(() => {{ const i = document.querySelector('{Pane}[data-field=goal]'); if (!i) return ''; i.value = 'Mine.'; i.dispatchEvent(new Event('input', {{ bubbles: true }})); return 'ok'; }})()", v => v == "ok").ConfigureAwait(false);
            await Click($"{Pane}[data-action=save-general]:not(:disabled)").ConfigureAwait(false);
            var refused = await Q($"document.querySelector('{Pane}[data-gs-msg=general]')?.textContent ?? ''", v => v.Length > 0).ConfigureAwait(false);
            var banner = await Q($"document.querySelector('{Pane}[data-store-conflict]')?.textContent ?? ''", v => v.Length > 0).ConfigureAwait(false);
            check(theirs.Ok && refused.StartsWith("Changed by Mercury on other", StringComparison.Ordinal) && banner.Contains("Reload", StringComparison.Ordinal)
                && mac.Read(StorePaths.GroupFile(mac.Home, Key))!.Contains("goal: Theirs.", StringComparison.Ordinal),
                $"a save over another Mercury's write is refused with who changed it, and nothing is overwritten ('{refused}')");
            await Click($"{Pane}[data-action=store-reload]").ConfigureAwait(false);
            var cleared = await Q($"document.querySelector('{Pane}[data-store-conflict]') ? 'shown' : 'gone'", v => v == "gone").ConfigureAwait(false);
            await Click($"{Pane}[data-action=save-general]:not(:disabled)").ConfigureAwait(false);
            var saved = await Q($"document.querySelector('{Pane}[data-gs-msg=general]')?.textContent ?? ''", v => v == "Saved.").ConfigureAwait(false);
            var meta = GroupMeta.Parse(mac.Read(StorePaths.Meta(mac.Home, Key)));
            check(cleared == "gone" && saved == "Saved." && meta?.Rev == 3 && far.Read(StorePaths.GroupFile(far.Home, Key))!.Contains("goal: Mine.", StringComparison.Ordinal),
                $"Reload clears the notice and the same save then lands as rev 3, mirrored ('{saved}', rev {meta?.Rev})");

            // A bot's own board edit, made in the copy on its own machine, reaches the group after a sync tick.
            var mirrorPath = StorePaths.GroupFile(far.Home, Key);
            far.Put(mirrorPath, far.Read(mirrorPath)!.Replace("- Now: far", "- Now: far board edit", StringComparison.Ordinal));
            await store.RefreshAsync().ConfigureAwait(false);
            await Click($"{Pane}[data-action=settings-back]").ConfigureAwait(false);
            await Click($"{Pane}[data-group-tab=members]").ConfigureAwait(false);
            var board = await Q($"document.querySelector('{Pane}[data-group-view={Key}] [data-board]')?.textContent ?? ''", v => v.Contains("far board edit", StringComparison.Ordinal)).ConfigureAwait(false);
            check(board.Contains("far board edit", StringComparison.Ordinal) && mac.Read(StorePaths.GroupFile(mac.Home, Key))!.Contains("far board edit", StringComparison.Ordinal),
                "a member's board edit on its own machine shows in the group after a sync tick and lands in the home");

            // Activity: newest first, with the board merge and the writes.
            await Click($"{Pane}[data-action=group-settings]").ConfigureAwait(false);
            await Click($"{Pane}[data-gs-section=activity]").ConfigureAwait(false);
            var acts = await Q($"[...document.querySelectorAll('{Pane}[data-activity-entry]')].map(e => e.dataset.activityEntry).join(',')", v => v.Split(',').Length >= 4).ConfigureAwait(false);
            check(acts == "board,settings,settings,create", $"Group settings › Activity lists the group's activity newest first ('{acts}')");
            if (shots is not null) await SelfCheckConnections.ShotAsync(window, shots, "group-store-activity.png").ConfigureAwait(false);

            // A member whose agent isn't on its machine (no agent "near", and no id to look for) reads "agent not found" on its card; Re-link
            // follows it to the agent picked there: that agent's permanent id is made in its own home and the member gets its profile, reach and id.
            var renamedHome = StorePaths.Join(mac.Home, "profiles", "near-renamed");
            mac.Agents = [new MachineAgent("default", mac.Home), new MachineAgent("near-renamed", renamedHome)];
            await store.RefreshAsync().ConfigureAwait(false);
            await Click($"{Pane}[data-action=settings-back]").ConfigureAwait(false);
            await Click($"{Pane}[data-group-tab=members]").ConfigureAwait(false);
            var notFound = await Q($"document.querySelector('{Pane}[data-group-view={Key}] .group-member[data-member=near] .group-member-state')?.textContent ?? ''",
                v => v.StartsWith("agent not found", StringComparison.Ordinal)).ConfigureAwait(false);
            await Click($"{Pane}[data-relink=near] [data-action=relink]:not(:disabled)").ConfigureAwait(false);
            var choices = await Q($"[...document.querySelectorAll('{Pane}[data-relink=near] [data-field=relink-agent] option')].map(o => o.value + '=' + o.textContent).join(',')",
                v => v.Contains("near-renamed", StringComparison.Ordinal)).ConfigureAwait(false);
            await Q($"(() => {{ const s = document.querySelector('{Pane}[data-relink=near] [data-field=relink-agent]'); s.value = 'near-renamed'; s.dispatchEvent(new Event('change', {{ bubbles: true }})); return 'ok'; }})()", v => v == "ok").ConfigureAwait(false);
            await Click($"{Pane}[data-relink=near] [data-action=relink-confirm]:not(:disabled)").ConfigureAwait(false);
            var relinked = await Q($"document.querySelector('{Pane}[data-group-view={Key}] .group-member[data-member=near-renamed]') ? 'relinked' : ''", v => v == "relinked").ConfigureAwait(false);
            var relinkedText = mac.Read(StorePaths.GroupFile(mac.Home, Key)) ?? "";
            var madeId = AgentIdFile.Parse(mac.Read(AgentIdFile.Path(renamedHome)));
            check(notFound.StartsWith("agent not found on ", StringComparison.Ordinal) && choices.Contains($"near-renamed={GroupMembership.Reach(host, "near-renamed")}", StringComparison.Ordinal) && relinked == "relinked"
                && madeId is not null && relinkedText.Contains("- profile: near-renamed\n", StringComparison.Ordinal) && relinkedText.Contains($"reach: {GroupMembership.Reach(host, "near-renamed")}\n", StringComparison.Ordinal)
                && relinkedText.Contains($"agent_id: {madeId}\n", StringComparison.Ordinal),
                $"a member whose agent isn't found says so on its card and Re-link follows it to the agent picked, giving that agent an id ('{notFound}', '{choices}', '{relinked}', id {madeId is not null})" + (relinked == "relinked" ? "" : " " + relinkedText.Replace("\n", "⏎")));
            if (shots is not null) await SelfCheckConnections.ShotAsync(window, shots, "group-member-relinked.png").ConfigureAwait(false);
            await Click($"{Pane}[data-action=group-settings]").ConfigureAwait(false);

            // The home goes offline: the freshest mirror shows, read-only, with the banner.
            localOnline = false;
            await store.RefreshAsync().ConfigureAwait(false);
            var readOnly = await Q($"document.querySelector('{Pane}[data-store-readonly]')?.textContent ?? ''", v => v.Contains("offline", StringComparison.Ordinal)).ConfigureAwait(false);
            check(readOnly.StartsWith($"Home ({host}) offline", StringComparison.Ordinal), $"with the home offline the group is read-only and says so ('{readOnly}')");

            // Make home: the far machine takes over (confirmed), with a higher rev.
            await Click($"{Pane}[data-gs-section=general]").ConfigureAwait(false);
            await Q($"(() => {{ const s = document.querySelector('{Pane}[data-field=home-machine]'); if (!s) return ''; s.value = 'far'; s.dispatchEvent(new Event('change', {{ bubbles: true }})); return 'ok'; }})()", v => v == "ok").ConfigureAwait(false);
            await Click($"{Pane}[data-action=make-home]:not(:disabled)").ConfigureAwait(false);
            var confirm = await Q($"document.querySelector('{Pane}[data-home-confirm]')?.dataset.homeConfirm ?? ''", v => v.Length > 0).ConfigureAwait(false);
            await Click($"{Pane}[data-action=confirm-make-home]").ConfigureAwait(false);
            var moved = await Q($"document.querySelector('{Pane}[data-store-line=store]')?.dataset.storeHome ?? ''", v => v == "far").ConfigureAwait(false);
            var farMeta = GroupMeta.Parse(far.Read(StorePaths.Meta(far.Home, Key)));
            var stillReadOnly = await Q($"document.querySelector('{Pane}[data-store-readonly]') ? 'shown' : 'gone'", v => v == "gone").ConfigureAwait(false);
            check(confirm == "far" && moved == "far" && farMeta?.Rev == 6 && farMeta.HomeSinceRev == 6 && stillReadOnly == "gone",
                $"Make home (after its confirm) moves the group to the far machine as rev 6 and it is editable again ('{moved}', rev {farMeta?.Rev})");
            localOnline = true;
            await store.RefreshAsync().ConfigureAwait(false);
            await Click($"{Pane}[data-action=settings-back]").ConfigureAwait(false);

            // Import group file…: the picker is stood in by one temp file; the confirm lists the writes; the group then shows once, from the store.
            Directory.CreateDirectory(pickDir);
            var pickedFile = Path.Combine(pickDir, "imported-check.md");
            var pickedText = $"---\ngroup: Imported Check\nmembers:\n  - profile: near\n    machine: {host}\n    reach: {host.ToLowerInvariant()}/near\n    agent_id: 0f8e4b2a-1111-4222-8333-000000000001\n  - profile: farbot\n    machine: far\n    reach: far/farbot\n    agent_id: 0f8e4b2a-1111-4222-8333-000000000002\n---\n# Imported Check\n\n## Board\n### {host.ToLowerInvariant()}/near\n";
            await File.WriteAllTextAsync(pickedFile, pickedText).ConfigureAwait(false);
            GroupStoreStatus.CheckPicker = () => Task.FromResult<IReadOnlyList<string>>([pickedFile]);
            layout.Update(l => l with { Section = ShellSection.Settings });
            await Click("[data-area=collab-groups]").ConfigureAwait(false);
            var machines = await Q("[...document.querySelectorAll('[data-store-machine]')].map(m => m.dataset.storeState).join(',')", v => v == "ok,ok").ConfigureAwait(false);
            await Click("[data-action=store-import]:not(:disabled)").ConfigureAwait(false);
            var request = await Q("document.querySelector('[data-import-confirm]')?.dataset.request ?? ''", v => v.Length > 0).ConfigureAwait(false);
            var beforeConfirm = await Q("document.querySelector('.group-row[data-group=imported-check]') ? 'listed' : 'not listed'", null, 1).ConfigureAwait(false);
            await Click("[data-action=confirm-import]").ConfigureAwait(false);
            var imported = await Q("document.querySelector('[data-gs-msg=import]')?.textContent ?? ''", v => v.Length > 0).ConfigureAwait(false);
            check(machines == "ok,ok" && beforeConfirm == "not listed" && request.Contains("\"key\":\"imported-check\"", StringComparison.Ordinal) && request.Contains($"\"home\":\"{host}\"", StringComparison.Ordinal)
                && imported.StartsWith("Imported Imported Check", StringComparison.Ordinal),
                $"Settings › Collab Groups › Import group file… lists the writes in a confirm, then imports the picked file ('{imported}')");
            if (shots is not null) await SelfCheckConnections.ShotAsync(window, shots, "settings-group-store.png").ConfigureAwait(false);
            layout.Update(l => l with { Section = ShellSection.Chats });
            var rows = await Q("[...document.querySelectorAll('.group-row')].filter(r => r.querySelector('.group-name')?.textContent === 'Imported Check').map(r => r.dataset.group).join(',')",
                v => v == "imported-check").ConfigureAwait(false);
            check(rows == "imported-check" && await File.ReadAllTextAsync(pickedFile).ConfigureAwait(false) == pickedText,
                $"after the import the group is listed once, from the store, and the picked file is unchanged ('{rows}')");
        }
        finally
        {
            GroupStoreService.CheckMachines = before;
            GroupStoreService.Paused = false;
            GroupStoreStatus.CheckPicker = null;
            layout.Update(l => l with { Section = ShellSection.Chats });
            try { Directory.Delete(pickDir, true); } catch (IOException) { }
            // Back to the connected machines (read-only listing): the in-memory groups drop out of the panel.
            await store.RefreshAsync().ConfigureAwait(false);
        }
    }
}
