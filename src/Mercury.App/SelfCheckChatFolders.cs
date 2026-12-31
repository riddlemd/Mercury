using System.Text.Json;
using Mercury.Core.Agents.Folders;
using Mercury.Core.Gateway;
using Mercury.Core.Groups.Store;
using Mercury.Core.Shell;
using Riftway;

namespace Mercury.App;

/// <summary>
/// The chat-folders step, on THIS device's real chat folders file (the only machine a check run reaches): the file's text is read first and
/// put back exactly at the end (deleted if there was none; so is an agent id file or a mercury folder the check made), so the person's
/// folders are as they were. Picks an agent with a chat in no folder, makes a throwaway folder from the agent menu (Escape and an empty name
/// make nothing), moves the chat in from its menu, takes it out again, drags it back in with real pointer events, folds the folder,
/// renames it and deletes it with the chat back among the loose ones. Never creates, archives or deletes a chat.
/// </summary>
internal static class SelfCheckChatFolders
{
    private const string Wait = "const wait = (f, ms) => new Promise(res => { const s = performance.now(); const t = () => { const v = f(); if (v || performance.now() - s > ms) res(v); else setTimeout(t, 50); }; t(); });";
    private const string Name = "Self-check folder";

    public static async Task RunAsync(BrowserWindow window, AgentFolderService folders, GatewayPool pool, ShellLayoutStore layout,
        Func<string, Func<string, bool>?, int, Task<string>> js, Action<bool, string> check)
    {
        var host = pool.Hosts.FirstOrDefault(h => h.IsLocal);
        if (host?.Chats?.Rest is not { } rest || host.Chats.Catalog is not { } catalog)
        {
            check(false, "chat folders: this device isn't connected, so the step could not run");
            return;
        }
        var shots = Environment.GetEnvironmentVariable("MERCURY_CHECK_SHOTS");
        var files = new RestMachineFiles(rest);
        var home = await files.HomeAsync().ConfigureAwait(false);
        var path = ChatFolderStore.PathOn(home);
        var before = await files.ReadTextAsync(path).ConfigureAwait(false);
        var hadRoot = await files.ListAsync(StorePaths.Root(home)).ConfigureAwait(false) is not null;
        await folders.RefreshAsync().ConfigureAwait(false);
        // The person's own folders may already hold chats: use a chat in none, so their folders are never touched.
        var pick = catalog.Profiles
            .Select(p => (State: p, Chat: p.Rows.FirstOrDefault(r => ChatFolderView.FolderOf(folders.Chats.Folders(host.Id, p.Profile.Name), r.Id) is null)))
            .FirstOrDefault(p => p.Chat is not null);
        if (pick.Chat is not { } chat)
        {
            check(false, "chat folders: no agent on this device has a chat outside a folder, so the step could not run");
            return;
        }
        var profile = pick.State.Profile.Name;
        var agentHome = (await files.AgentsAsync().ConfigureAwait(false))?.FirstOrDefault(a => a.Profile == profile)?.Home;
        var idPath = agentHome is null ? null : AgentIdFile.Path(agentHome);
        var hadId = idPath is not null && await files.ReadTextAsync(idPath).ConfigureAwait(false) is not null;
        var card = $"document.querySelector('.device-header[data-device=\"{host.Id}\"]').closest('.device-group').querySelector('.profile-card[data-profile={JsonSerializer.Serialize(profile)}]')";
        try
        {
            layout.Update(l => l with { Section = ShellSection.Chats, ProfileExpansion = l.ProfileExpansion.SetItem(profile, true) });
            check(folders.Chats.CanEdit(host.Id), "this device's chat folders file can be read and written, so the agent menu offers New folder");
            if (!folders.Chats.CanEdit(host.Id)) return;
            var already = folders.Chats.Folders(host.Id, profile).Count;

            // New folder from the agent menu: a name box, nothing written yet. Escape and an empty name make nothing.
            var box = await OpenNameBoxAsync(js, card).ConfigureAwait(false);
            await KeyAsync(js, card, "Typed", "Escape").ConfigureAwait(false);
            await OpenNameBoxAsync(js, card).ConfigureAwait(false);
            await KeyAsync(js, card, "  ", "Enter").ConfigureAwait(false);
            await Task.Delay(300).ConfigureAwait(false);
            await folders.RefreshAsync().ConfigureAwait(false);
            var unchanged = await files.ReadTextAsync(path).ConfigureAwait(false);
            check(box == "box|true" && folders.Chats.Folders(host.Id, profile).Count == already && unchanged == before,
                $"New folder in the agent menu shows a focused name box; Escape and an empty name make no folder and write nothing ('{box}')");

            // Enter with a name makes it, on the machine, under its own id.
            await OpenNameBoxAsync(js, card).ConfigureAwait(false);
            await KeyAsync(js, card, Name, "Enter").ConfigureAwait(false);
            var id = await PollAsync(folders, () => folders.Chats.Folders(host.Id, profile).FirstOrDefault(f => f.Name == Name)?.Id).ConfigureAwait(false);
            var shown = id is null ? "" : await js($"{card}?.querySelector('[data-chat-folder=\"{id}\"] [data-folder-name]')?.textContent.trim() ?? ''", v => v.Length > 0, 60).ConfigureAwait(false);
            check(id is not null && shown == Name && (await files.ReadTextAsync(path).ConfigureAwait(false))?.Contains(id, StringComparison.Ordinal) == true,
                $"typing a name and Enter adds the folder inside the agent, written to the machine under its own id ({id}, '{shown}')");
            if (id is null) return;
            var inFolder = $"{card}?.querySelector('[data-chat-folder=\"{id}\"] .folder-body [data-session=\"{chat.Id}\"]')";
            var inLoose = $"{card}?.querySelector(':scope > .session-list [data-session=\"{chat.Id}\"]')";

            // Move to folder from the chat's menu: the chat shows inside, the count reads 1 (or the working pill).
            var menu = await ChatMenuAsync(js, card, chat.Id, $"[data-move-folder=\"{id}\"]").ConfigureAwait(false);
            var moved = await js($"{inFolder} ? 'in' : 'out'", v => v == "in", 80).ConfigureAwait(false);
            var count = await js($"{card}?.querySelector('[data-chat-folder=\"{id}\"] .folder-head :is([data-folder-count],[data-folder-working])')?.textContent.trim() ?? ''", v => v == "1", 40).ConfigureAwait(false);
            check(menu == "ok" && moved == "in" && count == "1" && folders.Chats.Folders(host.Id, profile).First(f => f.Id == id).Chats.SequenceEqual([chat.Id]),
                $"Move to folder in the chat's menu puts the chat inside the folder, and the folder counts 1 ({menu}, {moved}, '{count}')");

            // Its menu now offers Remove from folder, which puts it back among the loose chats.
            var removed = await ChatMenuAsync(js, card, chat.Id, "[data-action=\"remove-from-folder\"]").ConfigureAwait(false);
            var back = await js($"{inLoose} ? 'loose' : 'in'", v => v == "loose", 80).ConfigureAwait(false);
            check(removed == "ok" && back == "loose", $"Remove from folder takes the chat out to the agent's loose chats ({removed}, {back})");

            // A real pointer drag of the chat row onto the folder row moves it in.
            await Task.Delay(300).ConfigureAwait(false);
            var drag = await DragAsync(js, card, chat.Id, id).ConfigureAwait(false);
            var dragged = await js($"{inFolder} ? 'in' : 'out'", v => v == "in", 80).ConfigureAwait(false);
            check(dragged == "in", $"dragging a chat row onto a chat folder row moves it into that folder ({drag}, {dragged})");

            // Folded, the body goes and the count stays in the end slot; it opens again.
            var fold = await js($$"""
                (async () => {
                  {{Wait}}
                  await new Promise(r => setTimeout(r, 600));
                  const head = () => {{card}}.querySelector('[data-chat-folder="{{id}}"] > .folder-head');
                  head().click();
                  await wait(() => !{{card}}.querySelector('[data-chat-folder="{{id}}"] .folder-body'), 3000);
                  const closed = !{{card}}.querySelector('[data-chat-folder="{{id}}"] .folder-body');
                  const end = head().querySelector('.folder-end :is([data-folder-count],[data-folder-working])')?.textContent.trim() ?? '';
                  head().click();
                  const open = await wait(() => {{card}}.querySelector('[data-chat-folder="{{id}}"] .folder-body'), 3000);
                  return [closed, end, !!open].join('|');
                })()
                """, null, 1).ConfigureAwait(false);
            check(fold == "true|1|true", $"a chat folder folds (its chats hide, the count stays) and opens again ('{fold}')");

            // Rename from the folder's menu.
            var renamed = await js($$"""
                (async () => {
                  {{Wait}}
                  const head = {{card}}.querySelector('[data-chat-folder="{{id}}"] > .folder-head');
                  head.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 80, clientY: 120 }));
                  const item = await wait(() => document.querySelector('.folder-actions-menu [data-action="rename-folder"]'), 3000);
                  if (!item) return 'no menu';
                  item.click();
                  const input = await wait(() => {{card}}.querySelector('[data-chat-folder="{{id}}"] [data-folder-name-input]'), 3000);
                  if (!input) return 'no box';
                  input.value = 'Self-check renamed';
                  input.dispatchEvent(new Event('input', { bubbles: true }));
                  input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }));
                  return 'ok';
                })()
                """, null, 1).ConfigureAwait(false);
            var newName = await PollAsync(folders, () => folders.Chats.Folders(host.Id, profile).FirstOrDefault(f => f.Id == id && f.Name == "Self-check renamed")?.Name).ConfigureAwait(false);
            var row = await js($"{card}?.querySelector('[data-chat-folder=\"{id}\"] [data-folder-name]')?.textContent.trim() ?? ''", v => v == "Self-check renamed", 60).ConfigureAwait(false);
            check(renamed == "ok" && newName is not null && row == "Self-check renamed", $"Rename in the folder's menu saves the new name, same id ({renamed}, '{row}')");

            // Inside the agent's soft block, a foldered chat's title lines up under the folder's name (measured, not judged by eye).
            var align = await js($$"""
                (() => {
                  const f = {{card}}.querySelector('[data-chat-folder="{{id}}"]');
                  const name = f?.querySelector('.folder-head [data-folder-name]')?.getBoundingClientRect().left;
                  const title = f?.querySelector('.folder-body .row-title')?.getBoundingClientRect().left;
                  const block = {{card}}.getBoundingClientRect(), head = f?.querySelector('.folder-head').getBoundingClientRect();
                  return [Math.round(title - name), head.left >= block.left, head.right <= block.right].join('|');
                })()
                """, null, 1).ConfigureAwait(false);
            check(align is "0|true|true" or "1|true|true" or "-1|true|true", $"a foldered chat's title lines up under the folder name and the folder row stays inside the agent's block ('{align}')");

            if (shots is not null) await ShotsAsync(window, js, card, shots).ConfigureAwait(false);

            // Delete folder: the folder goes, the chat is back among the loose ones and still exists.
            var deleted = await js($$"""
                (async () => {
                  {{Wait}}
                  const head = {{card}}.querySelector('[data-chat-folder="{{id}}"] > .folder-head');
                  head.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 80, clientY: 120 }));
                  const del = await wait(() => document.querySelector('.folder-actions-menu [data-action="delete-folder"]'), 3000);
                  if (!del) return 'no menu';
                  const labels = [...document.querySelectorAll('.folder-actions-menu [role=menuitem]')].map(b => b.textContent.trim()).join(',');
                  del.click();
                  await wait(() => !{{card}}.querySelector('[data-chat-folder="{{id}}"]'), 5000);
                  const loose = await wait(() => {{inLoose}}, 3000);
                  return labels + '|' + !{{card}}.querySelector('[data-chat-folder="{{id}}"]') + '|' + !!loose;
                })()
                """, null, 1).ConfigureAwait(false);
            var still = host.Chats.Catalog?.Profiles.FirstOrDefault(p => p.Profile.Name == profile)?.Rows.Any(r => r.Id == chat.Id) == true;
            check(deleted == "New chat here,Rename,Delete folder|true|true" && folders.Chats.Folders(host.Id, profile).All(f => f.Id != id) && still,
                $"the chat folder menu lists New chat here, Rename and Delete folder; Delete removes the folder and the chat is loose again, not deleted ('{deleted}', {still})");
        }
        finally
        {
            // Put the person's chat folders file, and any agent id or folder the check made, back exactly as found.
            try
            {
                if (before is null) { if (await files.ReadTextAsync(path).ConfigureAwait(false) is not null) await files.DeleteAsync(path, false).ConfigureAwait(false); }
                else await files.WriteTextAsync(path, before).ConfigureAwait(false);
                if (!hadId && idPath is not null && await files.ReadTextAsync(idPath).ConfigureAwait(false) is not null) await files.DeleteAsync(idPath, false).ConfigureAwait(false);
                if (!hadRoot && await files.ListAsync(StorePaths.Root(home)).ConfigureAwait(false) is { Count: 0 }) await files.DeleteAsync(StorePaths.Root(home), true).ConfigureAwait(false);
            }
            catch (MachineFilesException e) { check(false, $"chat folders: the file could not be put back ({e.Message})"); }
            await folders.RefreshAsync().ConfigureAwait(false);
            var now = await files.ReadTextAsync(path).ConfigureAwait(false);
            check(now == before, "the chat folders file is exactly as it was before the check");
        }
    }

    // The agent's right-click menu, New folder; returns whether the name box showed focused.
    private static Task<string> OpenNameBoxAsync(Func<string, Func<string, bool>?, int, Task<string>> js, string card) => js($$"""
        (async () => {
          {{Wait}}
          const head = await wait(() => {{card}}?.querySelector(':scope > .profile-head'), 5000);
          if (!head) return 'no agent';
          head.scrollIntoView({ block: 'center' });
          head.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 60, clientY: 60 }));
          const item = await wait(() => document.querySelector('.agent-actions-menu [data-action="new-chat-folder"]'), 3000);
          if (!item) return 'no menu row';
          item.click();
          const input = await wait(() => {{card}}.querySelector('[data-chat-folder="new"] [data-folder-name-input]'), 5000);
          if (!input) return 'no box';
          await wait(() => document.activeElement === input, 1500);
          return 'box|' + (document.activeElement === input);
        })()
        """, null, 1);

    private static Task<string> KeyAsync(Func<string, Func<string, bool>?, int, Task<string>> js, string card, string text, string key) => js($$"""
        (async () => {
          {{Wait}}
          const input = await wait(() => {{card}}.querySelector('[data-chat-folder="new"] [data-folder-name-input]'), 3000);
          if (!input) return 'no box';
          input.value = {{JsonSerializer.Serialize(text)}};
          input.dispatchEvent(new Event('input', { bubbles: true }));
          input.dispatchEvent(new KeyboardEvent('keydown', { key: '{{key}}', bubbles: true, cancelable: true }));
          const gone = await wait(() => !{{card}}.querySelector('[data-chat-folder="new"]'), 3000);
          return gone ? 'gone' : 'box stayed';
        })()
        """, null, 1);

    // The chat row's right-click menu, Move to folder, then the given row of its list.
    private static Task<string> ChatMenuAsync(Func<string, Func<string, bool>?, int, Task<string>> js, string card, string chatId, string pick) => js($$"""
        (async () => {
          {{Wait}}
          await new Promise(r => setTimeout(r, 300));
          const row = await wait(() => {{card}}?.querySelector('[data-session="{{chatId}}"]'), 5000);
          if (!row) return 'no row';
          row.scrollIntoView({ block: 'center' });
          row.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 80, clientY: 120 }));
          const move = await wait(() => document.querySelector('.chat-actions-menu [data-action="move-to-folder"]'), 3000);
          if (!move) return 'no move row';
          move.click();
          const target = await wait(() => document.querySelector('.chat-actions-menu .move-folders {{pick}}'), 3000);
          if (!target) return 'no target';
          target.click();
          await wait(() => !document.querySelector('.chat-actions-menu'), 3000);
          return 'ok';
        })()
        """, null, 1);

    // Pointer events on the row, the window's pointermove and pointerup: the same path a mouse takes.
    private static Task<string> DragAsync(Func<string, Func<string, bool>?, int, Task<string>> js, string card, string chatId, string folderId) => js($$"""
        (async () => {
          {{Wait}}
          const row = {{card}}?.querySelector(':scope > .session-list [data-session="{{chatId}}"]');
          const target = {{card}}?.querySelector('[data-chat-folder="{{folderId}}"] > .folder-head');
          if (!row || !target) return 'missing:' + !!row + ':' + !!target;
          target.scrollIntoView({ block: 'center' });
          await new Promise(r => setTimeout(r, 100));
          const a = row.getBoundingClientRect();
          const at = (r) => ({ clientX: r.left + r.width / 2, clientY: r.top + r.height / 2, bubbles: true, cancelable: true, button: 0, pointerId: 1 });
          row.dispatchEvent(new PointerEvent('pointerdown', at(a)));
          window.dispatchEvent(new PointerEvent('pointermove', { ...at(a), clientY: a.top + a.height / 2 - 12 }));
          await new Promise(r => setTimeout(r, 50));
          const c = target.getBoundingClientRect();
          for (const f of [0.25, 0.5, 0.75, 1]) {
            window.dispatchEvent(new PointerEvent('pointermove', { ...at(c), clientY: a.top + a.height / 2 + (c.top + c.height / 2 - a.top - a.height / 2) * f }));
            await new Promise(r => setTimeout(r, 30));
          }
          const marked = target.closest('.chat-folder').classList.contains('drop-into');
          window.dispatchEvent(new PointerEvent('pointerup', at(target.getBoundingClientRect())));
          return 'dragged|' + marked;
        })()
        """, null, 1);

    // Pictures of the open agent with its folder, dark then light (the light palette's variables put on the page for the shot only).
    private static async Task ShotsAsync(BrowserWindow window, Func<string, Func<string, bool>?, int, Task<string>> js, string card, string dir)
    {
        await js($"(() => {{ {card}?.scrollIntoView({{ block: 'center' }}); return 'ok'; }})()", null, 1).ConfigureAwait(false);
        await SelfCheckConnections.ShotAsync(window, dir, "chat-folders-dark.png").ConfigureAwait(false);
        await js("""
            (() => {
              const s = document.createElement('style');
              s.id = 'check-light';
              s.textContent = ':root { color-scheme: light; --background: #ffffff; --foreground: #1f2328; --card: #f6f8fa; --muted: #f6f6f6; --muted-foreground: #656d76; --popover: #ffffff; --primary: #0053fd; --primary-foreground: #ffffff; --secondary: #deeaff; --accent: #e3edff; --border: #d0d7de; --input: #ffffff; --ring: #0053fd; --sidebar-background: #f6f8fa; --sidebar-border: #d0d7de; }';
              document.head.appendChild(s);
              return 'ok';
            })()
            """, null, 1).ConfigureAwait(false);
        await SelfCheckConnections.ShotAsync(window, dir, "chat-folders-light.png").ConfigureAwait(false);
        await js("(() => { document.getElementById('check-light')?.remove(); return 'ok'; })()", null, 1).ConfigureAwait(false);
    }

    // A write goes to the machine's file and back through a refresh; a slow machine takes longer than any fixed pause.
    private static async Task<string?> PollAsync(AgentFolderService folders, Func<string?> read)
    {
        for (var i = 0; i < 50; i++)
        {
            if (read() is { } hit) return hit;
            await folders.RefreshAsync().ConfigureAwait(false);
            await Task.Delay(100).ConfigureAwait(false);
        }
        return read();
    }
}
