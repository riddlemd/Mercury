# Group store protocol

The routes the group store (`Mercury.Core/Groups/Store/`, rules in `docs/collab-groups.md` § Group store) uses on each
Hermes machine, read from Hermes source (`hermes_cli/web_routers/files.py`, models in `hermes_cli/web_models.py`) and
checked live: the write routes on two remote Windows gateways (a throwaway folder, removed again), the read routes
(profiles, list, stat) on this device through the ticket client. No Hermes change is needed.

Credentials are the ones Mercury already holds: a remote's `X-Hermes-Session-Token` (`RemoteHttpClient`), this device's
one-use `native-http` ticket (`NativeHttpClient`). The store sends no `profile=` parameter: the routes then resolve paths on
the gateway host itself (a profile whose terminal backend is an SSH workspace would route `fs/*` to that SSH machine).

| Use | Route | Body / query | Answer |
|---|---|---|---|
| Root home | `GET /api/profiles` | | `{profiles:[{name, path, …}]}`: the shortest `path` is the root home (`/api/status` doesn't report it to a remote) |
| Stat | `GET /api/fs/stat?path=` | | `{mtimeMs, path, size, stamp}`; `404 File not found` when missing. `stamp` = sha256 of path, device, inode, size, mtime_ns and change time (`_fs_stat_stamp`), so every rewrite moves it: the compare-and-swap token |
| Read | `GET /api/fs/read-text?path=` | | `{text, byteSize, truncated, …}`; reads at most 512 KiB (`_FS_TEXT_PREVIEW_MAX_BYTES`): a `truncated` answer is refused, never written back; 404 when missing |
| Write | `POST /api/fs/write-text` | `{path, content}` | `{ok, path, byteSize}`. Temp file + `os.replace` (`atomic_write_text`); the parent folder must exist (`400 Parent directory does not exist`); max 8 MiB (`413`) |
| Make folder | `POST /api/files/mkdir` | `{path}` | `mkdir(parents=True, exist_ok=True)`: not atomic, not a lock |
| Delete | `DELETE /api/files` | `{path, recursive}` | non-recursive; used by the member-rules clean-up (`MemberRulesSync`), which removes the rules and details files of members no longer in the group. The store never deletes a group's own files |
| List | `GET /api/fs/list?path=` | | `{entries:[{name, path, isDirectory}]}`; a missing folder is `{entries:[], error:"ENOENT"}` (not a 404) |

Paths are the machine's own: `C:\Users\…\AppData\Local\hermes\mercury\groups\<id>\group.md` on Windows,
`~/.hermes/mercury/groups/<id>/group.md` on macOS. Sensitive-file guards (`auth.json`, `config.yaml`, `.env`, …) don't touch
the store's names. A gateway with a locked managed-files root (hosted deployments) would refuse paths outside that root:
such a machine reports its error in Settings › Collab Groups › Group store.

Not part of the store: agents' `collab_groups` requests live beside it in `<home>/mercury/requests/` (one writer per file, never listed with the groups; `docs/mercury-plugin.md`).

Not available: an atomic compare-and-swap or lock. The store's CAS is stat-then-write (narrow race window), which is why
every write also checks `meta.json`'s `rev`, the activity log re-reads when its stamp moved, and the home is the single
writer of a group's authoritative copy.

## Agent folders

The chats panel's per-machine folders live on the machine they group, so every Mercury that reaches it shows the same ones
(`Mercury.Core/Agents/Folders/`, tests `AgentFolder*Tests`). Same routes as above; one file per machine:

- **Where**: `<root home>/mercury/agent-folders.json`. The `mercury` folder is made on the first write.
- **Shape**: `{"version": 1, "folders": [{"id": "<guid>", "name": "Projects", "members": ["<agent id or profile name>", …]}]}`.
  A folder is identified by its `id` (a guid made once, never regenerated) everywhere: members, drag targets, menus, the open/closed
  state each computer keeps in `layout.json` (`FolderOpen`, key `<machine>/<folder id>`), the target of "New agent here". The name is a
  label: two folders may share one, and a rename touches nothing else. Order of `folders` and of `members` is the display order.
- **Members** are the agent's permanent id (`<profile home>/mercury/agent-id.json`, `docs/collab-groups.md` § Agent ids), so a
  renamed profile stays in its folder; an agent with no id file gets one when it is first put in a folder (written only if absent),
  and falls back to its profile name only when that write is refused. A member whose agent isn't on the machine is hidden, kept in
  the file, and shown again if the agent returns. An agent in two folders shows in the first. Mercury's own rename and delete paths
  also update a member filed by name, and drop a deleted agent.
- **Unknown fields** (other top-level keys, other keys on a folder) are kept on every write. A file that isn't JSON, isn't an object
  or has a newer `version` is never rewritten: the machine shows no folders and offers no New folder.
- **Concurrency**: no compare-and-swap exists, so a change is read, applied as ONE operation (create, rename, delete, move, reorder)
  and written only if `stat`'s stamp is still the one read; if it moved, the file is read again and the same operation re-applied
  (4 tries, then "changed on another computer, try again"). A change that alters nothing writes nothing.
- **Refresh**: independent of the group-store pass (which can run long on a slow machine): once at startup, when a machine
  connects or reconnects (only that machine, after ~300 ms of quiet), every 2 minutes, and right after Mercury's own writes. Requests
  made while a read runs merge into ONE follow-up read. Machines are read in parallel, each with its own 15 s timeout, and each
  shows (and raises a change) as soon as its own read finishes. A machine that times out keeps what it showed; one that is offline,
  or answers the file routes with an error (an older Hermes), shows no folders.
- **Display cache**: each machine's last good read (its folders file text and its agents' homes and ids, keyed by machine id) is
  kept in `agent-folders-cache.json` in Mercury's data folder (atomic write) and loaded at start so folders paint at once. A live
  read replaces the entry; a live read that finds no file or an unreadable one drops it. A cached machine that is not yet online
  keeps showing the cache until a live read. The cache is never the source of truth: every change is a live read-modify-write.
