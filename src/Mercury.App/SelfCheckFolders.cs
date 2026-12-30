using Mercury.Core.Gateway;
using Riftway;
using Mercury.Core.Agents.Folders;
using Mercury.Core.Groups.Store;
using Mercury.Core.Shell;

namespace Mercury.App;

/// <summary>
/// The agent-folders step, on THIS device's real folders file (the only machine a check run reaches): the file's text is read first and put
/// back exactly at the end (deleted if there was none; so is an agent id file the check made), so the person's folders are as they were.
/// Creates a folder from the machine menu, checks its name box, renames it (Enter saves, Escape keeps, blank keeps), drags one real agent onto
/// it with real pointer events, checks the row's count beside the name and its fold, opens the + (New agent, then Cancel; never creates an agent), and
/// deletes the folder with the agent back among the loose ones. Never creates or deletes an agent.
/// </summary>
internal static class SelfCheckFolders
{
    private const string Wait = "const wait = (f, ms) => new Promise(res => { const s = performance.now(); const t = () => { const v = f(); if (v || performance.now() - s > ms) res(v); else setTimeout(t, 50); }; t(); });";

    public static async Task RunAsync(BrowserWindow window, AgentFolderService folders, GatewayPool pool, ShellLayoutStore layout,
        Func<string, Func<string, bool>?, int, Task<string>> js, Action<bool, string> check)
    {
        var host = pool.Hosts.FirstOrDefault(h => h.IsLocal);
        if (host?.Chats?.Rest is not { } rest || host.Chats.Catalog?.Profiles.FirstOrDefault() is not { } first)
        {
            check(false, "agent folders: this device isn't connected, so the step could not run");
            return;
        }
        var shots = Environment.GetEnvironmentVariable("MERCURY_CHECK_SHOTS");
        var files = new RestMachineFiles(rest);
        var home = await files.HomeAsync().ConfigureAwait(false);
        var path = AgentFolderStore.PathOn(home);
        var before = await files.ReadTextAsync(path).ConfigureAwait(false);
        var hadRoot = await files.ListAsync(StorePaths.Root(home)).ConfigureAwait(false) is not null;
        // The person's own folders may already hold agents: drag one that is loose, so their folders are never touched.
        await folders.RefreshAsync().ConfigureAwait(false);
        var shownProfiles = host.Chats.Catalog.Profiles.Select(p => p.Profile.Name).ToList();
        var agent = folders.Store.Layout(host.Id, shownProfiles).Loose.FirstOrDefault() ?? first.Profile.Name;
        var agentHome = (await files.AgentsAsync().ConfigureAwait(false))?.FirstOrDefault(a => a.Profile == agent)?.Home;
        var idPath = agentHome is null ? null : AgentIdFile.Path(agentHome);
        var hadId = idPath is not null && await files.ReadTextAsync(idPath).ConfigureAwait(false) is not null;
        try
        {
            layout.Update(l => l with { Section = ShellSection.Chats });
            await folders.RefreshAsync().ConfigureAwait(false);
            check(folders.Store.CanEdit(host.Id), "this device's folders file can be read and written, so the machine menu offers New folder");
            if (!folders.Store.CanEdit(host.Id)) return;
            var already = folders.Store.Folders(host.Id).Count;

            // New folder from the machine menu: made at once as "New folder", its name in a box with the text selected.
            var made = await js($$"""
                (async () => {
                  {{Wait}}
                  const header = await wait(() => document.querySelector('.device-header[data-device="local"]'), 5000);
                  if (!header) return 'no header';
                  header.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 60, clientY: 60 }));
                  const item = await wait(() => document.querySelector('.machine-actions-menu [data-action="new-folder"]'), 3000);
                  if (!item) return 'no menu row';
                  item.click();
                  const input = await wait(() => document.querySelector('[data-folder-name-input]'), 5000);
                  if (!input) return 'no name box';
                  await wait(() => document.activeElement === input, 1500);
                  return [input.value, input.selectionStart === 0 && input.selectionEnd === input.value.length, document.activeElement === input, !document.querySelector('.machine-actions-menu')].join('|');
                })()
                """, null, 1).ConfigureAwait(false);
            check(made == "New folder|true|true|true", $"New folder in the machine menu adds a folder named 'New folder' with its name in a selected text box ('{made}')");
            var id = folders.Store.Folders(host.Id).Skip(already).FirstOrDefault()?.Id;
            check(id is not null && folders.Store.Folders(host.Id).Count == already + 1 && (await files.ReadTextAsync(path).ConfigureAwait(false))?.Contains(id, StringComparison.Ordinal) == true,
                $"the folder is in the file on the machine under its own id ({id})");
            if (id is null) return;

            // Enter saves the typed name; the box goes and the row reads it.
            var typed = await TypeAsync(js, id, "Work", "Enter").ConfigureAwait(false);
            await NameSavedAsync(folders, host.Id, id, "Work").ConfigureAwait(false);
            check(typed == "Work" && folders.Store.Folders(host.Id).First(f => f.Id == id).Name == "Work", $"Enter saves the typed name, shown on the row and written to the file ('{typed}')");

            // Escape keeps the old name; a blank name keeps it too.
            await OpenRenameAsync(js, id).ConfigureAwait(false);
            await TypeAsync(js, id, "Dropped", "Escape").ConfigureAwait(false);
            await OpenRenameAsync(js, id).ConfigureAwait(false);
            await TypeAsync(js, id, "   ", "Enter").ConfigureAwait(false);
            await NameSavedAsync(folders, host.Id, id, "Work").ConfigureAwait(false);
            var kept = folders.Store.Folders(host.Id).First(f => f.Id == id).Name;
            var shown = await js($"document.querySelector('[data-folder=\"{id}\"] [data-folder-name]')?.textContent.trim() ?? ''", v => v.Length > 0, 40).ConfigureAwait(false);
            check(kept == "Work" && shown == "Work", $"Escape and a blank name keep the old name ('{kept}', '{shown}')");

            // A real pointer drag of the agent's card onto the folder row moves it in (appended), by the folder's id.
            var drag = await DragAsync(js, agent, id, toFolder: true).ConfigureAwait(false);
            var inside = await js($"document.querySelector('[data-folder=\"{id}\"] .folder-body [data-profile=\"{agent}\"]') ? 'in' : 'out'", v => v == "in", 60).ConfigureAwait(false);
            var members = folders.Store.Folders(host.Id).First(f => f.Id == id).Members;
            check(inside == "in" && members.Count == 1, $"dragging an agent card onto a folder row moves it into that folder ({drag}, {inside}, {members.Count} member)");

            // The row: count 1 (or the working pill when the agent is mid-turn); closed, it shows one face and hides the card; reopened, it comes back.
            var row = await js($$"""
                (async () => {
                  {{Wait}}
                  const f = document.querySelector('[data-folder="{{id}}"]');
                  const count = f.querySelector('[data-folder-count], [data-folder-working]')?.textContent.trim();
                  const openCards = f.querySelectorAll('.folder-body .profile-card').length;
                  // The click that ends a drag is swallowed for a moment; wait it out like a person would.
                  await new Promise(r => setTimeout(r, 600));
                  f.querySelector('.folder-head').click();
                  await wait(() => !document.querySelector('[data-folder="{{id}}"] .folder-body'), 3000);
                  const g = document.querySelector('[data-folder="{{id}}"]');
                  const faces = g.querySelectorAll('.folder-head .avatar').length + ':' + (g.querySelector('.folder-head .folder-end [data-folder-count], .folder-head .folder-end [data-folder-working]')?.textContent.trim() ?? '');
                  const hidden = !g.querySelector('.folder-body');
                  g.querySelector('.folder-head').click();
                  await wait(() => document.querySelector('[data-folder="{{id}}"] .folder-body'), 3000);
                  return [count, openCards, faces, hidden, document.querySelector('[data-folder="{{id}}"] .folder-body') ? 'reopened' : 'stuck'].join('|');
                })()
                """, null, 1).ConfigureAwait(false);
            var parts = row.Split('|');
            check(parts.Length == 5 && parts[0] == "1" && parts[1] == "1" && parts[2] == "0:1" && parts[3] == "true" && parts[4] == "reopened",
                $"the folder row shows its count, closed it shows no faces, the count in the end slot, and hides the card, and it reopens ('{row}')");
            if (shots is not null) await SelfCheckConnections.ShotAsync(window, shots, "agent-folders.png").ConfigureAwait(false);

            // The + opens New agent for this machine (Cancel closes it; no agent is made).
            var plus = await js($$"""
                (async () => {
                  {{Wait}}
                  document.querySelector('[data-folder="{{id}}"] [data-folder-new-agent]').click();
                  const dialog = await wait(() => document.querySelector('[data-create-machine]'), 5000);
                  const machine = dialog?.dataset.createMachine ?? 'none';
                  [...(dialog?.querySelectorAll('button') ?? [])].find(b => b.textContent.trim() === 'Cancel')?.click();
                  await wait(() => !document.querySelector('[data-create-machine]'), 3000);
                  return machine;
                })()
                """, null, 1).ConfigureAwait(false);
            check(plus == host.Id, $"a folder's + opens New agent for its machine and Cancel makes nothing ('{plus}')");
            layout.Update(l => l with { Section = ShellSection.Chats });

            // Delete folder (right-click menu): the folder goes and the agent is back among the loose ones.
            var deleted = await js($$"""
                (async () => {
                  {{Wait}}
                  const head = await wait(() => document.querySelector('[data-folder="{{id}}"] .folder-head'), 5000);
                  head.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 80, clientY: 120 }));
                  const del = await wait(() => document.querySelector('.folder-actions-menu [data-action="delete-folder"]'), 3000);
                  if (!del) return 'no menu';
                  const labels = [...document.querySelectorAll('.folder-actions-menu [role=menuitem]')].map(b => b.textContent.trim()).join(',');
                  del.click();
                  await wait(() => !document.querySelector('[data-folder="{{id}}"]'), 5000);
                  const loose = await wait(() => document.querySelector('.device-profiles [data-profile="{{agent}}"]'), 3000);
                  return labels + '|' + !document.querySelector('[data-folder="{{id}}"]') + '|' + !!loose;
                })()
                """, null, 1).ConfigureAwait(false);
            check(deleted == "New agent here,Rename,Delete folder|true|true" && folders.Store.Folders(host.Id).All(f => f.Id != id),
                $"the folder menu lists New agent here, Rename and Delete folder; Delete removes the folder and the agent is loose again ('{deleted}')");
        }
        finally
        {
            // Put the person's folders file, and any agent id the check made, back exactly as found.
            try
            {
                if (before is null) await files.DeleteAsync(path, false).ConfigureAwait(false);
                else await files.WriteTextAsync(path, before).ConfigureAwait(false);
                if (!hadRoot) await files.DeleteAsync(StorePaths.Root(home), true).ConfigureAwait(false);
                if (!hadId && idPath is not null && await files.ReadTextAsync(idPath).ConfigureAwait(false) is not null) await files.DeleteAsync(idPath, false).ConfigureAwait(false);
            }
            catch (MachineFilesException e) { check(false, $"agent folders: the folders file could not be put back ({e.Message})"); }
            await folders.RefreshAsync().ConfigureAwait(false);
            var now = await files.ReadTextAsync(path).ConfigureAwait(false);
            check(now == before, "the folders file is exactly as it was before the check");
        }
    }

    // Types into the open name box and presses a key; returns what the row read afterwards (or the box's text for Escape).
    private static Task<string> TypeAsync(Func<string, Func<string, bool>?, int, Task<string>> js, string id, string text, string key) => js($$"""
        (async () => {
          {{Wait}}
          const input = await wait(() => document.querySelector('[data-folder="{{id}}"] [data-folder-name-input]'), 3000);
          if (!input) return 'no box';
          input.value = {{System.Text.Json.JsonSerializer.Serialize(text)}};
          input.dispatchEvent(new Event('input', { bubbles: true }));
          input.dispatchEvent(new KeyboardEvent('keydown', { key: '{{key}}', bubbles: true, cancelable: true }));
          const gone = await wait(() => !document.querySelector('[data-folder-name-input]'), 3000);
          return gone ? (document.querySelector('[data-folder="{{id}}"] [data-folder-name]')?.textContent.trim() ?? '') : 'box stayed';
        })()
        """, null, 1);

    private static Task<string> OpenRenameAsync(Func<string, Func<string, bool>?, int, Task<string>> js, string id) => js($$"""
        (async () => {
          {{Wait}}
          const head = await wait(() => document.querySelector('[data-folder="{{id}}"] .folder-head'), 3000);
          head.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 80, clientY: 120 }));
          const rename = await wait(() => document.querySelector('.folder-actions-menu [data-action="rename-folder"]'), 3000);
          rename?.click();
          await wait(() => document.querySelector('[data-folder-name-input]'), 3000);
          return 'ok';
        })()
        """, null, 1);

    // Pointer events on the card's handle, the window's pointermove and pointerup: the same path a mouse takes.
    private static Task<string> DragAsync(Func<string, Func<string, bool>?, int, Task<string>> js, string agent, string folderId, bool toFolder) => js($$"""
        (async () => {
          {{Wait}}
          const card = document.querySelector('.device-profiles [data-profile="{{agent}}"]');
          const handle = card?.querySelector('.profile-head');
          const target = document.querySelector('[data-folder="{{folderId}}"] .folder-head');
          if (!handle || !target) return 'missing:' + !!handle + ':' + !!target;
          // The person's own folders can push the new one out of view; drags only land on what is on screen.
          target.scrollIntoView({ block: 'center' });
          await new Promise(r => setTimeout(r, 100));
          const a = handle.getBoundingClientRect(), b = target.getBoundingClientRect();
          const at = (r) => ({ clientX: r.left + r.width / 2, clientY: r.top + r.height / 2, bubbles: true, cancelable: true, button: 0, pointerId: 1 });
          handle.dispatchEvent(new PointerEvent('pointerdown', at(a)));
          window.dispatchEvent(new PointerEvent('pointermove', { ...at(a), clientY: a.top + a.height / 2 + 12 }));
          // Starting a drag folds open lists above, so the folder row moves: aim at where it is now, not where it was.
          await new Promise(r => setTimeout(r, 50));
          const c = target.getBoundingClientRect();
          for (const f of [0.25, 0.5, 0.75, 1]) {
            window.dispatchEvent(new PointerEvent('pointermove', { ...at(c), clientY: a.top + a.height / 2 + (c.top + c.height / 2 - a.top - a.height / 2) * f }));
            await new Promise(r => setTimeout(r, 30));
          }
          const marked = target.closest('.agent-folder').classList.contains('drop-into');
          window.dispatchEvent(new PointerEvent('pointerup', at(target.getBoundingClientRect())));
          return 'dragged|' + marked + '|' + '{{agent}}' + '|' + Math.round(a.top) + '>' + Math.round(b.top) + '>' + Math.round(c.top);
        })()
        """, null, 1);

    // The write goes to the machine's file and back through a refresh; a slow machine takes longer than any fixed pause.
    private static async Task NameSavedAsync(AgentFolderService folders, string machine, string id, string name)
    {
        for (var i = 0; i < 50 && folders.Store.Folders(machine).FirstOrDefault(f => f.Id == id)?.Name != name; i++)
        {
            await folders.RefreshAsync().ConfigureAwait(false);
            await Task.Delay(100).ConfigureAwait(false);
        }
    }
}
