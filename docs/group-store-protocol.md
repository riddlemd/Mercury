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
