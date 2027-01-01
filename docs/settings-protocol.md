# Settings and agent pages — what they read and write

Mercury's Settings page (rail gear, ⌘,) follows KHost's App Settings layout: areas down the left, the shown area's
panels as cards on the right, a search across every row. Each agent's own page (Agents › an agent) uses the same
layout and components (`SettingsLayout.razor`, `SettingsSearchBox.razor`, `ItemStatus.razor`, one
`SettingsPageState` per page) with that agent's areas. Agent-scoped settings live only on the agent's page: the app's
Settings page keeps Mercury's own settings, the machines and the versions, plus a pointer row (Agents › Agent
settings) that opens the Agents page; searching an agent setting there (e.g. "compression") finds that row.

Content and wording come from the reference client (`apps/desktop/src/app/settings/`, field copy in `constants.ts`,
sessions copy in `i18n/en.ts`, agent-page copy in `app/agent-settings/overview-copy.ts`). Read from source; line
numbers drift. `D/` = `apps/desktop/src/`.

## App Settings: areas and their backing

| Area | Row | Backing | Write |
|---|---|---|---|
| Interface | Show the chats panel | `ShellLayout.ChatsCollapsed` (layout.json, this Mac) | immediate |
| | Panel width | `ShellLayout.ChatsWidth` (220–560) | on blur/Enter |
| | Hand-picked order | `ShellLayout.Orders` | Reset |
| | Footer gauges (5) | `ShellLayout.Footer` (`FooterItems`) | immediate; Default footer resets to null |
| Appearance | Light or dark | follows macOS (`prefers-color-scheme` in `theme.css`) | read-only fact |
| Agents | Agent settings | — | Open Agents (navigates) |
| Machines | Saved connections | `GatewayPool.Hosts` state | read-only list |
| About | Mercury / Riftway / .NET / Hermes | assembly versions; Hermes from `GET /api/status` `version` per machine | read-only facts |

## Window position (this computer only)

The main window opens the way it was when you closed it: same place, same size, same display, and maximized if it was
maximized. It is kept in `window-state.json` beside `layout.json`, never synced to other machines. It is a file of its own
because a `layout.json` write redraws the page (a window drag must not), and because that file's reader drops fields it
doesn't know; `window-state.json` keeps unknown fields when it is rewritten.

- **When it saves:** about half a second after you stop moving or resizing, after maximize, un-maximize and full-screen
  changes, and straight away on close or quit, so quitting right after a drag still keeps it.
- **What it keeps:** the window's normal bounds (where it returns to when un-maximized) and the maximized flag. A window that
  is minimized when you quit saves nothing, so it reopens as it was last seen, never minimized. Unlike Hermes desktop, full screen
  is restored too (`fullScreen` in the file). A maximized or full-screen window opens over its display's whole work area
  (`WindowPlacement.Fill`), not at its saved size: on macOS the saved "normal" size of a maximized window can be
  near-maximized (Riftway gap), and macOS maximize is a zoom toggle, so Mercury doesn't call it there.
- **Off-screen safety** (`WindowPlacer`, same rule as Hermes desktop): the saved place is trusted only if at least 48 px of
  the window sits over some display's usable area on both axes (the display with the most overlap wins); it is then pulled
  fully onto that display and shrunk if bigger. Otherwise (a display was unplugged) the window is centred on the main display.
  It is never smaller than 720 x 480. With nothing saved, or a file that can't be read, it opens 1400 x 900 centred.
  All numbers are device-independent pixels (points on a Mac), as Riftway reports them, so a Retina display counts at half
  its pixel size and a display left of or above the main one has negative coordinates.
- **Not saved:** headless and self-check runs neither read nor write it (they keep the fixed 1400 x 900 size). Chats opened in
  their own window keep a fixed 960 x 820, as Hermes desktop's chat windows do.
- **Trying it without touching your layout:** `Mercury --window-probe <open|maximize|set:X,Y,W,H> --data-dir <folder>` opens a
  real window on a throwaway folder, does that one thing, prints the bounds and quits straight away. Run it twice on one
  folder to see the restore. `MERCURY_DATA_DIR` moves the whole data folder the same way.

## Agent page: areas and their backing

Every request names the agent in `?profile=`; on this device the ticket is minted for that agent's home (the page
comes from the directory, which listed the machine's agents first). A remote goes through its own gateway and token.
Each area reads what its rows need the first time it shows (picked, or found by a search).

| Area | Panel | Row | Backing | Write |
|---|---|---|---|---|
| Who it is | Name & color | Name | `PATCH /api/profiles/<name> {new_name}` (registry ticket); the default agent's display name | on blur/Enter |
| | | Color | `profiles.configure` `ui_meta['hermes-bots'].color` (revision-checked); the 8 presets, a native colour picker and a hex box (`#rgb` or `#rrggbb`, stored as lower-case `#rrggbb`; anything else is refused on the row) | immediate |
| | | Letter | `profiles.configure` `ui_meta['hermes-bots'].glyph` (revision-checked, other keys kept): the letter or emoji on the agent's orb, at most 2 characters (one emoji counts as 1), kept as typed; blank removes the key and the orb shows the first letter of its name. Mercury-only key: the reference client ignores it and keeps it | on blur/Enter |
| | Instructions | SOUL.md | `GET/PUT /api/profiles/<name>/soul` | explicit Save / Discard; leaving with a draft asks |
| | Conversation style | Personality | `display.personality` | on blur/Enter |
| | | Voice | `tts.provider` | immediate |
| How it thinks | AI model | Default Model | `POST /api/model/set {scope:"main"}`; `confirm_required` → warning + Confirm | immediate |
| | Long chats | Auto-Compression / Threshold / Protected | `compression.enabled` / `.threshold` / `.protect_last_n` | immediate / on blur |
| | | Compression model | `POST /api/model/set {scope:"auxiliary", task:"compression", provider, model, base_url?}`; Auto = `provider:"auto", model:""` | immediate |
| | Subagents | Subagent Model | `delegation.model` + `delegation.provider` together; Inherit clears both; leaving a direct endpoint also clears `delegation.base_url/api_key/api_mode` (`applyDelegationRoute`) | immediate |
| | | Parallel / Timeout / Effort | `delegation.max_concurrent_children` / `.child_timeout_seconds` / `.reasoning_effort` | on blur / immediate |
| | | Model routes | the Advanced Delegation plugin's "Model routes" (`delegation.backends.model_map`): `GET /api/delegation/routing?profile=` (`configured` backend, `blocked_reason`, `backends[]` with `available`, `model_map {options[], default}`); mode switch = `PUT /api/delegation/backend {backend:"model_map"\|"default"}` (the machine refuses `model_map` while no enabled plugin provides it); the list = one `PUT /api/delegation/backends/model_map {options[], default}` replacing the whole block (see below) | immediate, whole list |
| | Memory | Memory / USER.md | `memory.memory_enabled` / `memory.user_profile_enabled` | immediate |
| | AI providers & keys | Accounts | `GET /api/providers/oauth`; Sign in = `POST …/<id>/start` → open `auth_url`/`verification_url` (+ show `user_code`; `pkce` takes a pasted code via `POST …/submit`) → poll `GET …/poll/<session>` until not `pending`; Cancel = `DELETE …/oauth/sessions/<session>`; Sign out = `DELETE …/oauth/<id>` (only when `disconnectable`) | per action |
| | | API keys | `GET /api/env` (name → `is_set`, `redacted_value`, category, provider label; never the value); Set/Replace = `PUT /api/env {key, value}`; Remove = `DELETE /api/env {key}` (asks); Add a key = `PUT` with a new name | per action |
| | Usage | Chats | the session catalog's count | read-only fact |
| What it can use | Connected apps | MCP servers | `GET /api/mcp/servers`; on/off `PUT …/<name>/enabled {enabled}`; Remove `DELETE …/<name>` (asks); Add `POST /api/mcp/servers {name, url}` or `{name, command, args}` | per action |
| | Skills | Skills | `GET /api/skills`; `PUT /api/skills/toggle {name, enabled}` | immediate per switch |
| | Actions | Actions | `GET /api/tools/toolsets`; `PUT /api/tools/toolsets/<name> {enabled}`; Set up: `GET …/<name>/config` (providers, their keys), `PUT …/<name>/provider {provider}`, `PUT …/<name>/env {env}` (blank keeps a key) | immediate / Save keys |
| | Plugins | Plugins | `plugins.manage {action:"list"/"toggle"}` (socket); `restart_required` notes "applies when the agent's gateway restarts" | immediate per switch |
| | Website logins | Use my browser's sign-ins | `browser.use_real_profile` | immediate |
| | | Login sources | `vault.sources`; `vault.source.set {name, enabled}`; `vault.unlock {name, password}`; `vault.lock {name}` (socket, profile-scoped) | per action |
| | | Saved logins | `vault.list`; `vault.add {kind:"login", label, origin, secret:{identifier_type, identifier, password}}` (origin needs a scheme: a bare host gets `https://`); `vault.remove {id}` (asks) | per action |
| How it works on its own | Chat apps | Chat apps | `GET /api/messaging/platforms` (each app's `env_vars`: prompt, required, `is_set`, secret, preview); `PUT /api/messaging/platforms/<id> {enabled}` / `{env}` / `{clear_env}` | immediate switch / Save / Clear |
| | Routines | Routines | `GET /api/cron/jobs`; `POST …/<id>/pause|resume|trigger` | per action |
| | Ask before acting | Ask before acting | `approvals.mode` | immediate |
| | Chat history | Auto-archive stale chats | `sessions.auto_archive` + `sessions.auto_archive_days` | immediate |
| | | Archived chats | `GET /api/sessions?archived=only&order=recent&profile=` (100 a page, up to 500); Unarchive = `session.mutate sidebar {archived:false}`; Delete = `session.mutate delete` (asks) | per action |
| Advanced | Workspace | Working folder | `terminal.cwd` (blank writes `.`) | on blur/Enter |
| | Agent | Agent folder / Duplicate | the directory's `path` (Copy) / the create dialog with `clone_from` | per action |
| | Danger | Delete agent | `DELETE /api/profiles/<name>` (registry ticket; asks; not for the default agent) | per action |

Secrets (keys, chat-app tokens, master passwords, login passwords) are typed into Mercury's own fields
(`type=password`, `autocomplete=new-password`), sent once to the agent's machine, and never read back or kept: lists
show only `is_set` and the gateway's preview.

## Config reads and writes (same as the reference client)

- Read: `GET /api/config?profile=<p>` returns the whole merged record (defaults filled, `model` flattened to a string,
  `model_context_length` added; `hermes_cli/web_server_config.py:_normalize_config_for_web`). It holds secrets:
  `AgentsClient.GetConfigAsync` reads the named fields (`AgentParse.Settings` + `HermesSettings.Parse`) and drops the record.
- Write: `PUT /api/config?profile=<p>` body `{config: <sparse patch>}` (`D/api/config.ts:saveHermesConfig`). The
  server deep-merges the patch over the file (`hermes_cli/web_routers/config_env.py:update_config`), so send only the
  changed keys: echoing a cached record would overwrite keys another surface changed. Removing a key needs `unset`
  (`string[][]`); a value never removes one. A package-managed install answers 409.
- Auto-archive writes both keys together, as `D/app/settings/auto-archive.ts` does: Never sends
  `{sessions:{auto_archive:false, auto_archive_days:<kept>}}`, a period sends `true` + the days. The select offers
  1, 3, 7, 14, 30, 90 days plus a configured value outside them (`AUTO_ARCHIVE_PERIODS`). A configured days value that
  isn't a positive number reads as 3 (Electron's reader). The gateway runs the sweep at most daily; pinned chats are
  exempt; archive only hides.
- Defaults when a key is missing (`hermes_cli/config_defaults.py`): `compression.enabled` true, `threshold` 0.50
  (windows under 512K are floored at 0.75 unless set above it), `protect_last_n` 20, `delegation.max_concurrent_children`
  10, `child_timeout_seconds` 0 (no cap; floor 30), `reasoning_effort` "" (inherit), `sessions.auto_archive` false,
  `auto_archive_days` 3.
- Subagent efforts offered: `""`, minimal, low, medium, high, xhigh, max, ultra (`ENUM_OPTIONS['delegation.reasoning_effort']`
  over `REASONING_EFFORTS` in `apps/shared/src/reasoning-effort.ts`).
- Auxiliary routes: `GET /api/model/auxiliary?profile=` → `{main:{model,provider}, tasks:[{task, provider, model,
  base_url, reasoning_effort?, …}]}`; a task whose provider is empty, `auto` or `main`, or has no model, follows the
  main route ("Auto"). Setting one is `POST /api/model/set {scope:"auxiliary", task, provider, model}` plus the
  provider's catalog `api_url` as `base_url` when it has one (`model-settings.tsx:endpointForProvider`), or the route
  binds to the main model's endpoint (`hermes_cli/web_server_config.py:_apply_aux_assignment_sync`).
- Version: `GET /api/status` (public liveness probe, `hermes_cli/web_routers/status.py:get_status`) carries `version`
  and `release_date`; no profile needed.

## Model routes (agent page → How it thinks → Subagents)

Source: `hermes_cli/web_routers/delegation.py` (the routes), the plugin's `model_map.py` (what each key means), Hermes
desktop's `app/settings/delegation/*` (behaviour copied: validation, default rules, the key preview round trip).

- Each option is `{name, description, provider?, model, reasoning_effort?, base_url?, api_key?, …}`. Name, description and model
  are required, plus a provider or a `base_url`; names unique; effort one of `VALID_REASONING_EFFORTS`. Mercury also refuses a
  name with spaces (Hermes desktop does). Checked on screen first, then again by the machine (its reason shows on the row).
- Order is the order the agent is told the routes in; the convention is cheapest first, so the editor moves a route up
  (cheaper) or down (stronger). `default` is the route a subagent runs on when the agent names none; it always exists while
  routes do (adding the first route, or removing the default, makes the first route the default).
- The save replaces the whole block: every edit sends the full list and `default`; the answer is what the machine stored and
  replaces what is on screen unless a newer edit is already queued behind it. Writes go one after another in the order made.
  A refused write reads the routing again instead of restoring a snapshot.
- **Keys are never shown or sent from Mercury.** `GET` returns `api_key` as a `«redacted:…»` preview; Mercury shows only "key
  set" and sends the route back with that preview, which the machine reads as "keep the stored key" (a renamed route also
  sends `original_name`). Every key the page doesn't edit (`service_tier`, `fallback_providers`, `daybreak`, …) rides along
  untouched. Verified live: a route's key preview was identical after rename, reorder and default changes.
- Mode switch: on = `delegation.backend: model_map`. Disabled while `backends[model_map].available` is false (plugin missing or
  off for that agent), with the plugin's reason or a pointer to Plugins. While on, `delegation.model`/`provider` aren't used.
- Not built: drag to reorder (up/down buttons only), the per-route service tier and Daybreak controls (their keys are kept).

## Creating an agent: what takes the time

`POST /api/profiles` answers only when the machine has finished (`profile_provision.provision_profile`): a clone copies the
source's config, skills and SOUL (about 7 s on a remote, measured); a blank agent also seeds the bundled skills and installs the
default plugins (`profile_provision.py`, up to `PROFILE_CREATE_ENSURE_TIMEOUT` = 120 s; 20–88 s measured on the same remote). That
wait is server side and has no phases to report, so Mercury shows what the machine is doing for that kind of create plus the
elapsed time, and the create runs in `AgentCreation` (Core) independent of the dialog: the dialog can be hidden or the wait
stopped (the request is abandoned; the machine may still finish, and the list is read again), the pending agent shows as a card
in its machine's list, and only a person still waiting in the dialog is taken to the new agent. After the answer the machine's agent
list is read once (the chats panel's reload runs beside it, unawaited); the old 800 ms "Agent created" pause is gone.

## Behaviour

- Each control saves at once (`SettingsPageState.RunAsync` via `SettingsSaves.SaveAsync`): the row (or list item)
  shows "Saving…", then "Saved" for 2 s; a refusal shows "Couldn't save: <reason>" and the control goes back (re-keyed
  so the DOM drops the typed value). A later write on the same row owns the row's status; an earlier one finishing
  late changes nothing. Instructions alone saves with its card's Save (Discard drops the draft); leaving the agent,
  the page or the app section with a draft asks first (`AgentsPageState.TryLeave/Go`).
- Text/number fields commit on blur or Enter; Escape in one restores the saved value. Escape in a search clears it;
  Escape elsewhere closes the Settings page (never the agent page). ⌘F focuses the page's search.
- Search matches every typed word against the row's label, note, keywords, panel title and area title; areas with no
  match dim in the rail. On an agent page it searches that agent's rows only.
- Narrow windows (container query on the page, ≤ 680 px): the rail becomes a row of areas above the cards and the
  agent header's search takes its own line.

## Live-verified

A throwaway `[LiveFact]` created a blank `mprobe-<id>` agent (`POST /api/profiles {name, clone_from:null}`), wrote and
read back: personality, voice, memory off, approvals manual, `browser.use_real_profile` on then off, `terminal.cwd`,
a subagent route then Inherit (with the endpoint keys cleared), the compression model pinned to a catalog model then
Auto, an API key set (listed as set, preview only) then removed, an MCP server added, switched off and removed, the
`web` toolset's provider picked and a key saved through its setup, a chat app's required key saved then cleared
(with `enabled:false`), a vault login added (and absent from the default agent's vault) then removed, the OAuth
provider list and the empty archive read; then deleted the agent (its folder gone). An earlier probe wrote archive,
compression and subagent numbers the same way. Not run live: an OAuth sign-in (needs a person in the browser),
unlocking a password manager (needs its master password), and unarchive/delete of an archived chat (the same
`session.mutate` calls the chats panel already uses).

Model routes, same way on a throwaway blank agent (this device and a remote): three routes added, one given a throwaway key,
then rename + move + make default (the key preview unchanged, the key still "set"), removing the default (the first route
became it), a duplicate name refused on screen, a missing model and an unknown effort refused by the machine with their
reasons (routes unchanged), `PUT /api/delegation/backend` `default` accepted and `model_map` refused with "not installed: no
enabled plugin provides it"; then the agent deleted. Not run live: turning routes **on** with the plugin available (only the
user's own agent has it installed, and no real agent's config may be written here); that path is covered by unit tests only.
