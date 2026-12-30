# Agents (Hermes desktop "agent settings") — screens, actions, backend calls

Read from the Hermes source, not from a running gateway. All paths are relative to the `hermes-agent`
repo; `D/` = `apps/desktop/src/`. Line numbers are from the checkout this was read from and will drift.
English strings are the redesign ("Agents") wording, `D/i18n/redesign/en.ts` (profiles block at :575) laid over
the classic `D/i18n/en.ts` (profiles block at :2993-3148); the classic wording says "profile" where the
redesign says "agent".

## 0. Model

- An **agent is a Hermes profile**. Identity is the profile name: `^[a-z0-9][a-z0-9_-]{0,63}$`
  (`apps/shared/src/profile-id.ts:7`, `hermes_constants.py:468`). The default profile's id is always `default`;
  the UI shows it as "Hermes" or its `display_name` (`D/store/profile.ts:69-84`).
- An agent belongs to **one gateway ("machine")**. The desktop's owner key is `{connectionId, profile}`; `'local'`
  or `null` = this computer, anything else = a registry connection id (`D/app/agent-settings/data.ts:9-18`,
  `landing.ts:14`). Every read, write and cache key of an agent page carries both halves
  (`overview-queries.ts:42-49`).
- Per-agent state lives in the profile dir: `config.yaml`, `SOUL.md`, `profile.yaml` (`display_name`, `description`,
  `ui_meta`, `_ui_meta_revisions`), `assets/avatar.{png,jpg,webp}`, `.env`, `skills/`.
- Two transports:
  1. **Dashboard REST** (`/api/...`). In Electron every call goes over IPC `hermes:api` (`electron/main.ts:15281`) and
     the main process picks the backend. A local profile is served by the primary dashboard with `?profile=<name>`
     (or the name in the path/body) (`electron/main.ts:15201`); a registry machine gets the same request via
     `connectionId`. Mercury has no IPC layer, so it should call the dashboard directly with
     `X-Hermes-Session-Token` (see `gateway-protocol.md`) and add `?profile=` itself. `/api/profiles*` routes name the
     target in path/body and take no `profile` param.
  2. **Gateway WebSocket JSON-RPC** (`/api/ws`), used for Bot Mode metadata, avatars and the bot create flow
     (`profiles.*`) and for plugins (`plugins.manage`).

## 1. Screens

| Screen | Route | File |
|---|---|---|
| Agents directory | `/profiles` | `D/app/agent-settings/directory.tsx` (`AgentDirectory` :373) |
| Agent page (Overview) | `/settings?agentProfile=<name>&connection=<id>` | `entry.tsx:23-48` → `index.tsx` → `overview.tsx` |
| Choice sheets over the Overview (Name & color, Conversation style, AI model, Ask before acting) | same URL + `panel=settings&tab=agent:name\|config:chat\|config:model\|config:safety` | `agent-page-route.ts:12,34-39`, `overview-sheets.tsx` |
| Instructions page | `…&tab=agent:instructions` | `index.tsx:333`, `settings-general.tsx:224` |
| Collection pages: Skills, Actions (toolsets), Plugins, Memory, Website logins | `…&tab=config:memory\|capabilities…` | `collection-page.tsx:77-92`, `agent-page-route.ts:15,41-47` |
| Legacy full editor sections (providers, messaging/chat apps, workspace, limits, voice…) | `?full=1` or deep links | `settings-routes.ts:24-43`, `settings-editor.tsx` |
| Routines | `/cron` (an agent's routines are not on its page) | `agent-page-route.ts:140-141` |
| Connected apps | Connections page | `agent-page-route.ts:22,67-69` |
| Dialogs: New/Duplicate agent, Rename, Delete, Leave-without-saving | — | `agent-dialogs.tsx`, `D/app/profiles/*.tsx`, `instructions-dialog.tsx` |

Classic shell has no agent page: it keeps the old Profiles view (`D/app/profiles/index.tsx`) and an `agent:*` tab
redirects to `/profiles` (`entry.tsx:30-34`).

## 2. Agent directory

Header: title "Agents"; description "Every agent on this device and the machines you connect. Open one to see and
change its settings." (`D/app/overlays/page-frame-copy.ts:17-18`). Header actions (`directory.tsx:382-394`):
**Add section** (only when Bot Mode is loaded; dialog "Add section", field "Section name", button "Create section"),
**Import agent from file…**, **Create agent** (`directory-copy.ts:20-21`).

Per agent (`directory.tsx:191-243`, `use-simplified-agents.ts:26-34`): an orb (avatar/colour, 50px), the label,
and a subtitle = the machine label, prefixed "Default · " for the default agent; clicking opens the agent page.
No model, status or description is shown in the directory. Sidebar variant (`AgentRows` :131): caption "N agents",
orb + label + "Default" chip.

**Loading** (not one call; three merged sources, `use-simplified-agents.ts:155-251`):
1. `$profiles` for this window's gateway: `GET /api/profiles`, up to 3 attempts with 500/1000 ms backoff, stale
   responses dropped on gateway switch (`D/store/profile.ts:160-223`, `D/api/profiles.ts:12-18`).
2. `$fleetRoster`: the Electron IPC `hermes:agents:roster` (`D/store/fleet-roster.ts:165-215`,
   `electron/main.ts:14186`) which runs `GET /api/profiles` (8 s timeout, `main.ts:14117`) against every registered
   connection and returns `{agents: [{connectionId, connectionKind, connectionLabel, profile, targetProfile?, handle,
   profileMetadata?: {display_name, title, description}, reachable?}], primaryConnectionId, sources: [{connectionId,
   label, kind, reachable, error?, needsSignIn?, installId?}]}` (`D/global.d.ts:1504-1538`). `title` is the profile's
   `bot_title`; `display_name` its `display_name` (`electron/connection-registry.ts:742-767`).
3. Bot Mode metadata (`$botMeta`, title/colour/avatar) from WS `profiles.list` (`D/plugins/hermes-bots/data.ts:349,957`).

**Label** = Bot Mode title (local copy wins) → roster `profileMetadata.title` → `display_name` → profile name,
with `default` shown as "Hermes" (`use-simplified-agents.ts:50-66`).

**Ordering** (`use-simplified-agents.ts:253-264`): machine order (user-defined, `$portalMachineOrder`), then the
user's per-machine agent order (`$portalAgentOrderByMachine`), then label, then id.

**Sections / hidden**: when Bot Mode is loaded the grid is split into Bot Mode sections ("Unassigned" for the rest;
agents move by drag or right-click Move to section; stored via `ui_meta['hermes-bots'].sectionId/sectionName`,
`D/plugins/hermes-bots/types.ts:63-75`). A "Your agents" section header and an "All agents" card ("AI accounts &
keys — Shared by all your agents. Managed in Settings.", link "Open in Settings") frame it (`directory.tsx:441-466`).
Search field appears from 9 agents (`directory.tsx:46`) and matches `label + gateway`. The directory does **not**
filter hidden agents: "hide" only affects the chat sidebar (§4).

**Empty/failed**: an empty roster triggers `refreshProfiles()` + forced roster refresh; if still empty the panel
shows "Failed to load agents" + Retry (`directory.tsx:53-107`). Unfinished deletes show a notice built from
`unfinished_deletes[]` (`{name, path, message}`) of `GET /api/profiles` (`app/profiles/unfinished-deletes.tsx`,
`hermes_cli/web_routers/profiles.py:988-1002`).

### `GET /api/profiles` (REST, all installed profiles on that gateway)
Response `{profiles: ProfileRow[], unfinished_deletes: [{name, path, message}]}` (`profiles.py:1005-1007,985-1002`).
`ProfileRow` (`profiles.py:91-109`): `name, path, is_default, model, provider, has_env, skill_count, gateway_running,
description, description_auto, display_name, bot_title, ui_meta, distribution_name/version/source, has_alias`.
Desktop type uses the subset `display_name, bot_title, has_env, is_default, model, name, path, provider, skill_count`
(`D/types/hermes.ts:1192-1205`). `GET /api/status` `gateway_shared_with` says which profiles that gateway actually
serves (`D/api/profiles.ts:24-30`).

### WS `profiles.list` (Bot roster; richer, different semantics)
Params `{profile?, include_sessions?: bool}` (contract `ProfilesListParams`, `additionalProperties:false`). Result
`{profiles: [{name, path, is_default, model, provider, description, display_name, skill_count, has_avatar,
ui_meta?, ui_meta_revisions, last_session?, worker_session?, canonical_session?}], bot_mode_protocol: true,
install_id}`. On the authority-backed socket it is answered by `gateway/session_group_controls.py:505-582`: this
connection's own profile first, then siblings and every other profile dir "as metadata only" (model/provider empty).
So the REST list is the authoritative per-profile model/provider/skill_count source; WS carries `ui_meta` and
`has_avatar`.

## 3. Create agent (New / Duplicate)

Dialog `D/app/profiles/create-profile-dialog.tsx` (opened by `NewAgentButton`, shortcut action `agents.new`
`D/lib/keybinds/actions.ts:215`; Duplicate = same dialog, title "Duplicate agent", `clone_from` preset to that agent).
Wording: title "New agent"; description "Each agent has its own instructions, settings, skills, and chats."; fields:
- **Name** (placeholder `my-agent`; input is run through `slug()` = lowercase, runs of non `[a-z0-9]` → `-`, leading
  `-` stripped, so `_` cannot be typed, `D/lib/sanitize.ts:17-21`). Hint: "Lowercase letters, digits, hyphens, and
  underscores. Must start with a letter or digit." Invalid → "Invalid name. <hint>"; empty → "Name is required."
  Client check `PROFILE_ID_ARG_RE` (`create-profile-dialog.tsx:28-30`).
- **Clone from** select: "None (blank)" (value null) + every profile of that machine (from `GET /api/profiles` for the
  target machine); default selection `default`. Hint: "Copies settings, skills, and SOUL.md instructions from the
  selected agent."
- **SOUL.md** (optional) textarea; placeholder "Instructions for this agent.\nLeave blank to keep the cloned|empty default."
- Buttons Cancel / "Create agent" → "Creating..." → "Agent created"; closes 800 ms later.

Call (`create-profile-dialog.tsx:94-108`, `D/api/profiles.ts:36-47`):
`POST /api/profiles` body `{name, clone_from: string|null, soul?: string}`, timeout 300 s (seeds bundled skills,
plugin preflight). Response `{ok, name, path, model_set, model_error, mcp_written, skills_disabled, hub_installs[],
soul_set, warnings[]}` (`profiles.py:1010-1054`). If `soul` was typed and `soul_set` is false (older backend) the
client follows with `PUT /api/profiles/{name}/soul`. Other body fields the server accepts (`web_models.py:520-541`):
`clone_all, clone_channels, clone_from_default (legacy), no_skills, description, provider, model, mcp_servers[],
keep_skills[], mirror_credentials, share_auth, hub_skills[]`. Server rules: name validated by `validate_profile_name`
(`hermes_cli/profiles.py:400-414`; reserved: `hermes default test tmp root sudo`, line 281; alias collisions with
hermes subcommands/memory providers, :524-540). Errors come back as HTTP 4xx/5xx text shown in a red box; the dialog
uses `errorPageText(err)` or "Failed to create agent".
After success: refresh `GET /api/profiles` (if the machine is this window's), force roster refresh, invalidate the
owner's `agent-settings/profiles` query (`agent-dialogs.tsx:49-61`).

**Bot Mode variant** (when Bot Mode is loaded and the target is this window's machine, `agent-dialogs.tsx:120-146`):
`D/plugins/hermes-bots/create-dialog.tsx` creates with WS `profiles.create` `{name, description, clone_from|null, no_skills,
share_auth, soul, model?, provider?}` (:888-918; `clone_from` forced to `default` for a remote target), then optionally
`profiles.configure` (capabilities) and `profiles.set_asset`. WS result `{ok, name, path, soul_written, model_set,
mirrored, warnings, receipt?}`; refusals are error 4062 with `data.type/message_parts`, empty name 4061, other 5062
(`tui_gateway/methods_profiles.py:296-347`).

Export/Import (directory header + overview ⋯ menu; `D/store/profile-share.ts`):
`POST /api/profiles/{name}/export` body `{extra_files: {"desktop.json": …}, output}` → `{archive, ok}`;
`POST /api/profiles/import` body `{archive, name|null}` → `{ok, name, path, desktop}` (`D/api/profiles.ts:131-155`,
`profiles.py:1313-1377`). Menu labels "Export agent…", "Import agent…". Paths are on the gateway host's filesystem.

## 4. Agent page (Overview)

Header (`overview.tsx:224-293`): breadcrumb "Agents / <name>"; title is a dropdown to switch to another agent on the
same machine (`overview.tsx:257-279`); badge = machine label with a connected/disconnected state; "DEFAULT" role text
"Default agent" when it is the default; button **Chat with agent** (`copy.ts:10`; hidden while offline); **⋯ menu**
(§5). Offline machine: banner "<machine> is offline. Its settings will show again once it reconnects." + Retry; rows
become label-only (`overview-copy.ts:105`). A row whose read failed shows "Couldn't load" + Retry.

The page's `ProfileInfo` is looked up in the window's `$profiles` only (`index.tsx:187-188`), so for an agent on
another machine `profile` is undefined and Duplicate/Rename/Export/Copy path/Delete are disabled.

Loads on entry (`overview.tsx:94-101`, `overview-queries.ts:25-38`), all pinned to `{connectionId, profile}`:

| Data | Call |
|---|---|
| Config (model, personality, tts, approvals, memory flags, terminal.cwd) | `GET /api/config?profile=<p>` (`D/api/config.ts:161-168`) |
| Skills list `[{name, description, category, enabled, provenance, locked, usage}]` | `GET /api/skills?profile=` |
| Toolsets `[{name, enabled, configured, …}]` | `GET /api/tools/toolsets?profile=` |
| Routines | `GET /api/cron/jobs?profile=` (`data.ts:20-22`) |
| Chat apps (messaging platforms: `{platforms:[{id,name,configured,enabled,state,…}]}`) | `GET /api/messaging/platforms?profile=` (`data.ts:24-29`) |
| Instructions | `GET /api/profiles/{name}/soul` |
| Plugin count | WS `plugins.manage {action:'list', profile?}` → `{plugins:[…]}` (`D/store/agent-plugins.ts:195-199`) |
| Connected apps count | `useConnectorsCount` (connectors RPC/REST; not traced) |
| Token usage (when known) | in-memory `$sessionProfilesUsage` |
| Screen (Bot Mode only) | Bot Mode plugin (`useAgentScreen`) |

Sections and rows (`overview.tsx:296-432`, English from `overview-copy.ts`):
- **Needs your attention** (only when something's wrong): "AI providers & keys — No AI provider is set up. Add one to
  start chatting." [Fix]; "<app> is disconnected." ; "<routine> failed on its last run." [Failed].
- **Who it is**: *Name & color* (value = label; opens sheet), *Instructions* (page), *Conversation style*
  (`display.personality`, "Default" if empty), *Voice* (`tts.provider`).
- **How it thinks**: *AI model* (`model.default` or `model`), *Memory* ("What it remembers between chats"), *Usage*
  ("N tokens"), *AI providers & keys* ("Shared by all your agents").
- **What it can use**: *Connected apps* ("Apps it can read and act in, like Google Docs"), *Skills* ("N of M on"),
  *Actions* (toolsets, "N of M on", plus "<x> needs setup"), *Plugins* ("Extra features from Hermes Market"; "None"),
  *Website logins* ("Sites it can sign in to in the built-in browser"), *This computer* switch (only for an agent on
  another machine: execution on this computer, `window.hermesDesktop.userDevice`, Electron-local).
- **How it works on its own**: *Chat apps* (connected platform names or "Not set up"), *Routines* ("N routines · M
  failing"), *Ask before acting* (`approvals.mode`).
- **Screen** (Bot Mode only): live thumbnail or Start button.
- **Advanced** (interface mode advanced): *Workspace* (`terminal.cwd`, "Not set" for `.`), *Runtime & limits*.

### Saving
- **Config fields** (conversation style, ask-before-acting, memory switches, anything on the config pages):
  optimistic cache write, then `PUT /api/config?profile=<p>` body `{config: <whole record>}` (+ `unset: string[][]`
  when removing keys); on failure the previous record is restored (`use-config-field-save.ts:21-52`,
  `D/api/config.ts:199-222`, `config_env.py:177`). Keys: `display.personality`, `approvals.mode` (`manual|smart|off`,
  default `smart`), `memory.memory_enabled`, `memory.user_profile_enabled`. Sheet error banner: "Couldn't save. Your
  change was reverted." + "Try again" (`overview-copy.ts:67-68`).
- **AI model** sheet (`overview-sheets.tsx:541-640`): options from `GET /api/model/options?explicit_only=1[&profile=]`
  (`{providers:[{slug,name,models[],api_url?}]}`; each option = model, description = provider name); pick →
  `POST /api/model/set?profile=` body `{scope:'main', provider, model, base_url?}`; response `{ok, confirm_required?,
  confirm_message?}`. On `confirm_required` the desktop shows a warning "Model Selection Warning — Confirm only if you
  accept this trade-off." [Confirm] and re-posts with `confirm_expensive_model:true`; declining → "Model change
  cancelled — you declined the data-training tier warning." (`D/store/model-assignment.ts`, `D/api/models.ts:129`).
  Empty list: "No models are available yet." Sub-links "Advanced delegation" / model auxiliary.
  Bot-mode editor does the same through WS `profiles.configure {name, model, provider, confirm_expensive_model}`
  (`methods_profiles.py:584-606`).
- **Skills** collection: switch per skill `PUT /api/skills/toggle` `{name, enabled, profile?}` → `{ok,name,enabled}`;
  lock `PUT /api/skills/lock {name, locked}`; bulk "Turn all on/off" with Undo toast "Turned N on/off".
- **Actions** collection: `PUT /api/tools/toolsets/{name}` `{enabled, profile?}`; per-toolset config under
  `/api/tools/toolsets/{name}/{config,models,model,provider,post-setup}`.
- **Plugins** collection: WS `plugins.manage` actions `list|toggle {key, enable}|install|inspect|install_desktop|
  remove_desktop|…` with `profile` scope (`agent-plugins.ts:195-640`); toggle reply `{ok, restart_required,
  activation.missing_dependencies}`.
- **Memory** collection: two switches (`memory.memory_enabled` "Memory", `memory.user_profile_enabled` "USER.md")
  through the config path above; "More settings" opens the full memory config.
- **Website logins**: vault + real-browser panels (`collection-page.tsx:891-909`); not traced further.
- **Routines**: `POST /api/cron/jobs?profile=` (create), `PUT /api/cron/jobs/{id}?profile=` body `{updates}` (`data.ts:31-44`).
- **Chat apps**: `/api/messaging/*` family (`D/api/messaging.ts`), save `…/platforms/{id}`, test `…/{id}/test`.

## 5. Per-agent actions

All in the ⋯ menu (`overview-actions.tsx:67-138`, labels `overview-actions-copy.ts`) unless noted.

| Action | UI text | Backend |
|---|---|---|
| Duplicate | "Duplicate agent" | create dialog with `clone_from=<this agent>`; `POST /api/profiles` (§3). Disabled if profile unknown ("Unavailable") |
| Set as default | "Set as default agent"; disabled+check "Default agent" when already default; note "Setting a default agent is unavailable for this machine in this app." Toast: "<name> is now the default" / "Used when Hermes opens and for new chats. Existing chats stay with their agents." Failure: "Could not set the default agent" | **No backend call.** Electron IPC `hermes:profile:default:set` with `{connectionId, profile}` (`D/store/default-profile.ts:80-95`, `electron/preload.ts:356`, `electron/desktop-profile.ts:123`); a per-install preference, 5 s timeout. There is no "unset" (`default-agent.ts:54-55`). Backend's sticky CLI default `POST /api/profiles/active {name}` exists but the agent page does not use it |
| Hide / Show | "Hide from chat list" / "Show in chat list"; help: "Removes this agent from your chat list only. Its chats stay in search, and it keeps working." | **No backend call.** Local persisted list `hermes.desktop.hiddenSidebarAgents.v1` of agent keys (`D/store/agent-sidebar-preferences.ts:19,143-149`; copy `D/app/chat/sidebar/hidden-agent-copy.ts:5-16`). `BotMeta.hidden` exists in `ui_meta['hermes-bots']` (`plugins/hermes-bots/types.ts:83`) but this action does not write it |
| Open in new window | "Open agent in new window" | Electron window opener with `{connectionId, profile}` |
| Export | "Export agent…" | `POST /api/profiles/{name}/export` (§3) |
| Import | "Import agent…" | `POST /api/profiles/import` (§3) |
| Copy folder path | "Copy agent folder path" | clipboard of `ProfileInfo.path` |
| Delete | menu "Delete agent…" (hidden for default); dialog title "Delete <name>?"; text "This deletes the agent and its folder, with its chats, memory and skills. This can’t be undone."; confirm "Delete agent" → "Deleting..." → "Agent deleted"; failure "Failed to delete agent" | `DELETE /api/profiles/{name}` → `{ok, path}` (or `{ok, path, identity_settled:false, settlement_pending:true, retry_command}`; `profiles.py:1151-1169`). Client refuses `default` ("The default profile cannot be deleted.", `D/api/profiles.ts:83-104`); server too (`hermes_cli/profiles.py:1704`). Local retire of live sockets first, then navigates to `/profiles` (`agent-dialogs.tsx:105-113`, `delete-profile-dialog.tsx`). Classic wording: "Delete profile?", "This will delete <name> and remove its <path> directory. This cannot be undone." |
| Rename | in *Name & color* sheet, button "Rename"; dialog "Rename agent", field "New name", description "Renaming updates the agent’s directory and any wrapper scripts in <bin dir>."; success "Agent renamed"; failure "Failed to rename agent" | `PATCH /api/profiles/{name}` body `{new_name}` → `{ok, name, path}` (`profiles.py:1132-1148`; stops the gateway, renames the dir, regenerates wrapper). Name rules same as create. Client then follows the agent (page URL, tiles, sidebar prefs, projects, device prefs) |
| Rename default agent | dialog "Name this agent", label "Display name", "Sets a display name shown across the app. The internal ID stays \"default\"." | same `PATCH` with `new_name` = free text (Unicode ok, no slug); server returns `{ok, name:'default', display_name, path}` and stores `display_name` only (`profiles.py:1141-1148`, `hermes_cli/profiles.py:2206-2218`) |
| Recolor | *Name & color* sheet: 8 swatches (`PORTAL_AGENT_MASKS`, `D/lib/portal-profile-color.ts:107`) | local store, then WS `profiles.configure` writing `ui_meta['hermes-bots'].color` (+`custom:true`); see below |
| Mercury extension: custom colour, letter | Mercury adds a native colour picker and hex box beside the 8 swatches (any `#rgb`/`#rrggbb`, stored lower-case `#rrggbb` through the same write), and a *Letter* row | `ui_meta['hermes-bots'].glyph` (string, ≤2 text elements, absent = first letter of the name) through the same merge writer; the reference client keeps unknown keys |
| Artwork / orb | "Choose artwork" (256 orbs, `PORTAL_AVATAR_COUNT=256`), mask invert | `ui_meta['hermes-bots'].shape = "<index>…"`, `imageKind:'shape'` |
| Photo upload | "Upload photo" (png/jpeg/webp/gif, resized to 256 px, `settings-general.tsx:350,419-497`); "Remove photo"; pet picker | WS `profiles.set_asset {name, asset:'avatar', data:<data URL>}` / `{…, clear:true}` |
| Retitle (Bot title) | Bot Mode editor only | WS `profiles.configure {name, ui_meta:{'hermes-bots':{…, title}}, ui_meta_expected_revisions}` via the generic merge writer `plugins/hermes-bots/data.ts:385-412` (title is a `hermes-bots` meta key; not traced to its UI field). REST rename never changes the title |

### Appearance write (colour/shape/photo) — `D/store/portal-agent-avatar-sync.ts`
1. update local mirror immediately;
2. read the row: WS `profiles.list {include_sessions:false}` (:123);
3. merge into `ui_meta['hermes-bots']`, **dropping** `chat/image/pet` (they ride assets), keeping `title/groups/
   pinned/screenAutoOpen/…`; fields written: `color`, `shape`, `imageKind` (`photo|shape`), `custom:true` (:291-326);
4. `profiles.configure {name, ui_meta:{'hermes-bots':{…}}, ui_meta_expected_revisions:{'hermes-bots': n}}`; if
   `result.applied.ui_meta_conflicts` re-read and retry, 3 attempts (:328-367). Server merge is per top-level key,
   `null` deletes, 64 KB cap, per-key CAS revisions kept in `profile.yaml:_ui_meta_revisions`
   (`methods_profiles.py:497-548`);
5. photo changes: `profiles.set_asset` (data URL ≤2,000,000 bytes decoded; PNG/JPEG/WebP sniffed; errors 4067-4070) or
   `clear:true` (:371-408; `methods_profiles.py:415-450`). Read back: `profiles.get_asset {name, asset:'avatar'}` →
   `{found, mime, size, data}` (`methods_profiles.py:453-466`); list rows carry `has_avatar`.
6. Failure text: "The agent appearance could not be saved." (sheet shows "Couldn't save. Your change was reverted.").
The local colour mirror is only used for `local` agents; remote agents read colour from their roster `ui_meta`.

`profiles.configure` (`methods_profiles.py:387-412`) params: `name`, `ui_meta`, `ui_meta_expected_revisions`, `soul`,
`description`, `model`+`provider` (+`confirm_expensive_model`), `disabled_skills[]`, `enabled_toolsets[]`,
`enabled_mcp_servers[]`; result `{ok, applied:{ui_meta?, ui_meta_conflicts?, ui_meta_revisions?, soul?, description?,
model?, …}, confirm_required?, confirm_message?}`; sections are independent. `profiles.describe {name}` →
`{name, description, soul, model:{provider,default}, skills:[{name,enabled}], toolsets, toolsets_pinned,
mcp_servers:[{name,enabled,transport}]}` (:350-384) is the Bot Mode editor snapshot.

REST twins the agent page does not call but the backend offers: `PUT /api/profiles/{name}/description`,
`PUT /api/profiles/{name}/model {provider, model}`, `POST /api/profiles/{name}/describe-auto {overwrite}`,
`GET /api/profiles/{name}/setup-command`, `POST /api/profiles/{name}/open-terminal`, `GET /api/profiles/{name}/
desktop-overlay`, `GET/POST /api/profiles/active` (`profiles.py:1057-1128,1209-1277,1379`).

## 6. Instructions (SOUL.md)

Page "Instructions" (description "The system prompt and persona for this agent. Every new chat starts from it.",
`overview-copy.ts:90`; editor sub-title "SOUL.md", hint "Plain text or Markdown. Changes apply to new chats.",
footer "SOUL.md · Characters: N", button "Save"; classic "Save SOUL.md").
- **Read**: `GET /api/profiles/{name}/soul` → `{content, exists}` (`profiles.py:1172-1184`; UTF-8 BOM stripped; missing
  file = `{content:"", exists:false}`). If `exists===false` a note shows "This agent has no SOUL.md yet. Add
  instructions below and save to create it. Personality presets in config.yaml are managed separately." Load failure
  "Failed to load SOUL.md" + Retry (`settings-general.tsx:224-275`).
- **Write**: `PUT /api/profiles/{name}/soul` body `{content}` → `{ok:true}` (`profiles.py:1187-1206`; atomic write,
  mode preserved, create mode 0644; 500 "Could not write SOUL.md: …"). Whole-document replace. After saving the client
  refetches; error text shown inline (role=alert) or "Failed to save SOUL.md". Also settable with WS
  `profiles.configure {name, soul}` (`methods_profiles.py:393`) and in the create call (`soul`).
- **Draft** is held above the page (`AgentInstructionsDraftContext`, `entry.tsx:60-68`): `text` is `null` when equal to
  the saved content (typing back to the saved text clears "dirty"); `revision` bumps on each edit so a save only clears
  the draft if nothing changed meanwhile (`settings-general.tsx:237-251,285-292`).
- **Leave guard** (`index.tsx:204-270`, `instructions-guard.ts`): while dirty, any in-app navigation
  (`history.pushState/replaceState`) and Back (`popstate`) is intercepted and the URL restored, then a dialog opens
  (`instructions-dialog.tsx`): title "Leave without saving?", text "Your changes to Instructions will be lost.", buttons
  **Keep editing** (autofocused, Esc) and **Discard changes** (destructive; clears the draft and replays the blocked
  navigation). Breadcrumb clicks use the same dialog. In a browser tab a native `beforeunload` prompt is added; Electron
  shows none.

## 7. Which machine an agent belongs to

- The agent key everywhere is `[connectionId, profile]` (`use-simplified-agents.ts:177,202`; `agentKey` :77). The same
  profile name on two machines is two agents; the UI disambiguates with "<name> · <machine>" once agents span machines
  (`sessionAgentLabeler` :98-107).
- Machine label = registry connection label, else roster `sources[].label`, else the local title; a label that is only the
  host address reads as the local host title (`useMachineLabel` :123-153). Machine online state: this window's machine =
  gateway socket state; others = roster `sources[].reachable` (`overview.tsx:762-780`). "Connect on demand" and sign-in
  waits do not count as offline.
- REST routing: no `connectionId` (or `'local'`) → this computer's dashboard/profile pool; a registry id → that
  connection's dashboard (`D/api/client.ts:1145-1198`). WS routing: `requestGatewayForAgent(connectionId, profile, method,
  params)` / `requestGatewayForProfile(profile, …)` (`portal-agent-avatar-sync.ts:101-114`).
- A registered gateway lists *all* its installed profiles in `GET /api/profiles`; which it actually serves is
  `GET /api/status → gateway_shared_with` (`D/api/profiles.ts:20-30`). Roster row `reachable:false` = listed, not served.
  `targetProfile` = the name the remote backend uses when the desktop name differs (`agentBackendProfile`,
  `fleet-roster.ts:20-`).
- Creating an agent targets the owner's machine (`new-agent-button.tsx:27-33`); the "+" on a machine in the chat sidebar
  opens the same dialog for that machine. Default-agent can be set for any machine except where the app is a browser-served
  origin and the machine is not local (`default-agent.ts:62-65`).
- Legacy per-profile "Connect to a remote host" (profile remote override, `t.profiles.remoteOverride.*`) is a separate
  Electron-side feature, not part of the agent page.

## 8. Gateway verification (static grep, nothing run)

`apps/shared/src/gateway-contract.openrpc.json` lists these agent-related methods: `profiles.list`, `profiles.create`,
`profiles.describe`, `profiles.configure`, `profiles.set_asset`, `profiles.get_asset`, and `agents.list`.
`x-canonical-methods` (62 names) contains none of them; they are legacy/sidecar methods. `agents.list` is a *background
process summary* for `/agents`, **not** an agent directory.

| Method | Registered at | Dispatch on the authority-backed `/api/ws` |
|---|---|---|
| `profiles.list` | `tui_gateway/methods_profiles.py:271` | **Served by the authority**, not the legacy body: `gateway/session_controls.py:451` → `session_group_controls.py:63,505` (params restricted to `include_sessions` bool + `profile`; else `invalid_params`) |
| `profiles.create` | `methods_profiles.py:296` | legacy fallback (`gateway/` registers no `profiles.create`; `tui_gateway/ws_legacy_fallback.py:33-48`) |
| `profiles.describe` | `methods_profiles.py:350` | legacy fallback |
| `profiles.configure` | `methods_profiles.py:387` | legacy fallback |
| `profiles.set_asset` / `get_asset` | `methods_profiles.py:415,453` | legacy fallback |

All six are registered through `tui_gateway/server.py:1965,1984` and marked long handlers (`server.py:197-198`). Legacy
fallback is allowed only for connections holding the full interactive grant (`ws_legacy_fallback.py` `legacy_fallback_allowed`),
and a profile-bound ticket scopes the handler to that profile's home. No contract method for agents is listed but
undispatched; the inverse also holds: nothing in the agent page uses a method outside that table plus
`plugins.manage` and `config`-style REST. I did not call a live gateway, so runtime behaviour (e.g. the exact
`-32601` for a gateway lacking the legacy fallback) is unconfirmed.

REST routers: all `/api/profiles*` handlers are in `hermes_cli/web_routers/profiles.py` (list :1005, create :1010,
active :1057/:1078, setup-command :1089, open-terminal :1110, rename :1132, delete :1151, soul :1172/:1187, description
:1209, model :1223, describe-auto :1239, export :1313/:1331, import :1350, desktop-overlay :1379); request models in
`hermes_cli/web_models.py:520-566`. `GET /api/config` is `config_env.py:82`; `PUT /api/config` `:177`; skills
`skills.py:366,441`; toolsets `tools.py:235,285`; `model/options` `models.py:175`; `model/set` `models.py:415`;
messaging `messaging.py:990`; cron `cron.py:798,813`.

## 9. Gaps / notes for a client

- No single "agent card" call: a client needs `GET /api/profiles` (name/model/provider/skill_count/display_name/
  bot_title/ui_meta) and, for avatar, WS `profiles.list` (`has_avatar`) + `profiles.get_asset`.
- Hide, default agent, per-agent ordering, section order and machine order are **client-local** (not stored on any gateway);
  Bot Mode section membership and colour/shape/photo/title are gateway-stored in `ui_meta['hermes-bots']`.
- "Conversation style" values come from `enumOptionsFor('display.personality', …)` over the config record (personality
  names defined in config); "Ask before acting" options are `manual`, `smart`, `off` (labels from `t.shell.approvalMode`).
- Strings not copied above (voice, providers, workspace, limits pages, connected apps) are in `D/app/agent-settings/
  settings-copy.ts`, `settings-layout-copy.ts`, `overview-copy.ts`.

## 10. Anthropic sign-in cleanup (agent problem popover)

`hermes auth add anthropic` always appends a credential-pool row (upstream issue NousResearch/hermes-agent#133328, part 3), and
both Hermes's hints and Mercury's "Sign-in expired" card tell people to run it, so each re-sign-in stacks another copy of the
same account; Hermes then polls Anthropic usage once per row and gets rate limited. The terminal command stays (the dashboard
can't sign in to Anthropic itself); Mercury cleans up afterwards. Rules: `Mercury.Core/Sessions/SignInPool.cs`.

| Call | Use |
|---|---|
| `GET /api/credentials/pool?profile=<p>` | `{providers:[{provider, entries:[{index (1-based), id, label, auth_type, source, priority, last_status, request_count, …}]}]}` for that agent's own pool. Read on every problem scan (`AgentsClient.CredentialPoolAsync`). |
| `DELETE /api/credentials/pool/{provider}/{index}?profile=<p>` | Removes one row by its 1-based index (sticky). Indexes shift after each removal (`AgentsClient.RemoveCredentialAsync`). |

- Only Hermes-made logins are ever touched: `auth_type: oauth` with source `manual:hermes_pkce` or `hermes_pkce`. `claude_code`
  rows are seeded from Claude Code's keychain and come back by themselves; API keys are the person's choice.
- **Stale**: such a row with `last_status: dead` (Hermes's terminal failure). `exhausted` is a rate-limit cooldown that clears
  itself and is not stale. Offered as "Remove old sign-in" on the "Sign-in expired" / "Not signed in" card, only when the agent's
  own sign-in problem is about Anthropic.
- **Unused copies**: with 2+ live (not dead) Hermes logins, the one with the most `request_count` is kept (tie: lowest `priority`,
  then first listed); the others are copies only if `request_count` is 0. Offered as a separate amber card, "N Anthropic
  sign-ins on <agent>", whose body lists each row (label, id, "never used"); "Remove unused copies" acts at once. Hermes can't
  tell whether two sign-ins are the same account, so a used row is never offered.
- Removing: list the pool, find each target **by `id`** (never a stale index) among the rows that still qualify, delete it, list
  again, repeat. A copy used since the card was drawn is skipped. A failure stops the run, is logged (action name and exception)
  and shown under the card's text; success triggers a rescan so the card disappears by itself.

## Agent folders in the chats panel (Mercury)

Mercury's own: inside each machine in the chats panel, agents can be filed in one level of folders (not nested; an agent is in at
most one; the rest sit below them as before). Folders are stored on the machine so every Mercury shows the same
(`docs/group-store-protocol.md` § Agent folders). Row: chevron, folder icon, name (uppercase); closed, up to four faces and an amber
dot when an agent inside has a problem mark or a chat waiting on the person; then the agent count, or the working pill (agents
mid-turn). Hovering swaps the count for a + that opens New agent for that machine; the new agent lands in the folder (by id) when
the create finishes (a folder deleted meanwhile leaves it loose). Machine menu: New folder (named "New folder", name box selected:
Enter or leaving saves, Escape and a blank name keep it). Folder menu: New agent here, Rename, Delete folder (agents move out,
never deleted). Dragging a card onto a folder row files it; dragging it from a folder below the folders takes it out;
folders and a folder's cards reorder like other lists (`data-sort`, lists `folders:<machine>` and `folder:<machine>/<folder id>`
saved on the machine). A search lists agents flat and ignores folders. Open/closed is per computer (`ShellLayout.FolderOpen`).
