# Hermes chat protocol for a desktop client (from source)

Scope: what a native client needs for (1) a side panel of this device's profiles and each profile's stored
sessions, (2) opening a session in a tab with its transcript, (3) streaming replies, (4) sending a prompt.

All paths are relative to the `hermes-agent` repo. Line numbers are from the checkout this was written against
and will drift. Types marked `?` are optional. `T | null` means the key is present and may be null.
The generated contract is `apps/shared/src/gateway-contract.openrpc.json`: `x-canonical-methods` (62 methods),
`x-notifications` (event types), `components.schemas`. The authoritative Python models are in
`tui_gateway/contracts/` (`canonical_sessions.py`, `canonical_stored_reads.py`, `canonical.py`).

Legend: **[contract]** is in the OpenRPC canonical surface. **[electron]** is what the reference client does.
**[inferred]** is derived from handler code and not stated in any spec.

---

## 0. Transport recap (already known; only what the rest depends on)

* WS frames are JSON-RPC 2.0. Events are notifications `{"method":"event","params":{type, session_id?, payload, seq?, replay_epoch?, authority_epoch?, execution_generation?, admission_id?}}`
  (`apps/shared/src/gateway-events.ts:57-82`).
* First frame after connect is the `gateway.ready` event. Payload `GatewayReadyPayload`:
  `{skin, change_events: bool, replay_epoch: string, heartbeat?, session_authority?, skin_etag?, skin_profile?, profile_skins?, resumed_handshake?}`.
  `change_events:true` means the server broadcasts `sessions.changed` and the client may slow its polling.
* Keepalive: the client sends `gateway.ping`. Interval 15 s, dead after 45 s of silence (`apps/shared/src/json-rpc-channel.ts:244-245`).
* Connect timeout 15 s (`apps/shared/src/json-rpc-gateway.ts:85`).
* `prompt.submit` timeout is 30 min (`apps/desktop/src/api/client.ts:53`).
* Profile routing on WS: every session RPC accepts `profile?: string|null`. Electron omits it for the launch profile and sets it for siblings
  (`apps/desktop/src/api/canonical-protocol.ts:366-372`). Event frames are re-tagged client-side with `profile` (renderer-only; `gateway-events.ts:76-77`).

---

## A. Profiles ("Agents" list)

### A.1 What Electron calls

Electron has two sources:

1. **REST `GET /api/profiles`** is the roster the sidebar and pickers use. Electron calls it from `apps/desktop/src/api/profiles.ts:12-18` (`getProfiles`). It returns `ProfilesResponse` (`apps/desktop/src/types/hermes.ts:1273-1277`) and populates `$profiles` (`apps/desktop/src/store/profile.ts`).
   * Route: `hermes_cli/web_routers/profiles.py:1005` (`list_profiles_endpoint`), reader `_read_profiles` (about `:977-990`). It is documented as polled on every focus or roster tick; it uses `lazy_skill_count=True`.
   * No query params. Auth is the `X-Hermes-Gateway-Ticket` header (native-http ticket).
2. **RPC `profiles.list`** [contract]. Params `CanonicalProfilesParams {profile?: string|null, include_sessions?: bool}`.
   Result `CanonicalProfilesResult {profiles: CanonicalProfileRow[], bot_mode_protocol?: bool, install_id?: string}`.
   Electron uses it for Bot Mode and for avatar lookups (`apps/desktop/src/plugins/hermes-bots/data.ts:349-350,957`; `apps/desktop/src/components/assistant-ui/thread/user-message.tsx:163`).

For Mercury's side panel, `profiles.list {include_sessions:false}` over the already-open WS needs no second credential and gives the same identity fields plus `has_avatar` and `ui_meta`. REST `/api/profiles` additionally gives `has_env`, `gateway_running`, `bot_title`, `description_auto`, `distribution_*`, `has_alias`, and `unfinished_deletes`.

### A.2 REST row (`_profile_to_dict`, `hermes_cli/web_routers/profiles.py:91-109`)

```jsonc
// GET /api/profiles
{
  "profiles": [{
    "name": "default",              // identity; "default" is the root profile
    "path": "<profile home>",       // absolute path on the owner's machine: do not display or persist
    "is_default": true,
    "model": "string|null",
    "provider": "string|null",
    "has_env": true,
    "skill_count": 12,              // lazy count
    "gateway_running": false,
    "description": "",              // "" when unset
    "description_auto": false,
    "display_name": "",             // profile.yaml display_name; "" when unset
    "bot_title": "",                // ui_meta['hermes-bots'].title
    "ui_meta": {},                  // free-form dict; see A.4
    "distribution_name": null, "distribution_version": null, "distribution_source": null,
    "has_alias": false
  }],
  "unfinished_deletes": [{"name": "x", "path": "…", "message": "…"}]   // optional, absent on older backends
}
```

### A.3 RPC row (`CanonicalProfileRow` in the OpenRPC schemas)

```
name: string (required)            path: string (required)
is_default?: bool                  model?: string|null     provider?: string|null
description?: string               display_name?: string   skill_count?: int
previous_names?: string[]          // old names after `hermes profile rename`
has_avatar?: bool                  // avatar bytes via profiles.get_asset
ui_meta?: object|null              ui_meta_revisions?: {section: int}   // per-section CAS revisions
last_session?: ProfileCanonicalSession|null
canonical_session?: ProfileCanonicalSession|null   // the profile's "Bot Chat" row
worker_session?: ProfileWorkerSession|null         // {id, source?, title?, last_active?}
// ProfileCanonicalSession: {id, resolved_id, root_title?, title?, preview?, started_at?, last_active?, message_count?, live_message_count?|null}
```

The `profiles.list` description in the contract: "Roster of profiles with previews so a client paints without N follow-up calls."

### A.4 Name, avatar, colour: where Electron gets each

| UI element | Source | Cite |
|---|---|---|
| Label | `bot_meta.title` (client-local, per connection) → server `bot_title` → `display_name` → profile name, with `default` shown as "Hermes" | `apps/desktop/src/app/chat/sidebar/use-simplified-agents.ts:50-66,182,208`; `apps/desktop/src/store/profile.ts:67-84` |
| Avatar image | `profiles.get_asset {name, asset:"avatar"}` → `{found: bool, mime?: string|null, size?: int|null, data?: string|null}`. `data` is a raster data URL (`data:image/(png\|jpeg\|webp\|gif);base64,…`). Only fetched when the row has `has_avatar: true`. | `apps/desktop/src/plugins/hermes-bots/profile-ops.ts:181-240`; `user-message.tsx:155-190`; `apps/desktop/src/store/portal-agent-avatar.ts:12-14` |
| Avatar shape | `ui_meta["hermes-bots"].shape` = `"orb:<0..255>"` or `"orb:<n>:inv"`, an index into a bundled 16×16 sprite sheet | `portal-agent-avatar.ts:30-60` |
| Colour | `ui_meta["hermes-bots"].color` (a CSS colour string); also a client-local rail colour (`profileColor`) | `apps/desktop/src/plugins/hermes-bots/types.ts:68-96` (`BotMeta`) |

`ui_meta["hermes-bots"]` is `BotMeta`: `{sectionId?, sectionName?, color?, custom?, description?, groups?, hidden?, image?, imageKind?: "photo"|"shape", group?, pinned?, screenAutoOpen?, shape?, title?, created?}`.
`image` is a data URL that is stripped before `profiles.configure` and travels via `profiles.set_asset`.
`hidden: true` means the user hid that agent from the roster. `pinned` and `sectionId` drive ordering and grouping.

A profile with no `ui_meta` and `has_avatar:false` has no stored colour or avatar. Electron falls back to a deterministic palette or orb (default agent = orb index 30).

### A.5 Sibling profiles

* WS: add `profile:"<name>"` to the RPC params (host-scoped ticket). `profiles.list` itself takes `profile` as a filter.
* REST: `GET /api/profiles/...` collection routes are a closed set (`apps/desktop/electron/profile-routes.ts:7-14`, mirrored in `hermes_cli/dashboard_auth/native_http.py:118-130`):
  `active` (GET, POST), `import` (POST), `projects/tree` (GET), `sessions` (GET), `sessions/pull-requests` (POST), `sessions/sidebar` (GET).
  Any other path under `/api/profiles/` is a per-profile route whose last segment is a profile name, so a profile can be named `sessions`.
  A mismatch between ticket scope and requested profile answers `403 profile_scope_mismatch` (`native_http.py:53-111`).

---

## B. Stored sessions per profile (side panel)

There are two viable routes. Electron uses REST; the WS equivalent exists on the canonical surface.

### B.1 REST: `GET /api/profiles/sessions/sidebar` (what Electron polls)

Client: `listSidebarSessions`, `apps/desktop/src/api/sessions.ts:361-432`. Server: `get_profiles_sessions_sidebar`, `hermes_cli/web_routers/profiles.py:811-830` over `_sidebar_sessions_payload` (`:667-808`).

Query params (`profiles.py:668-670,812-815`):

| param | default | notes |
|---|---|---|
| `recents_profile` | `all` | scopes the **whole** payload (recents, cron and messaging). A concrete profile name never shows other profiles' threads. |
| `recents_limit` | 20 | server clamps to 1..500 |
| `recents_exclude` | none | comma-separated `source`s to drop from recents |
| `cron_limit` | 50 | |
| `messaging_limit` | 100 | |
| `messaging_exclude` | none | comma-separated |

Fixed server semantics: `min_message_count=1` (empty chats are hidden), archived excluded, ordered by `last_active` descending, pinned rows back-filled past the limit (`profiles.py:700-708`, `_pinned_window` `:201-208`, `_recency` `:211`). Rows from every profile are merged and sorted by recency. There is no offset or cursor on this route; "load more" is done by raising `recents_limit`, with `profiles_truncated[profile]` telling you whether a profile filled its window.

Conditional GET: the handler stamps an ETag and answers `304` when no profile DB fingerprint moved (`profiles.py:822-830`; `_conditional_list_response` in `hermes_cli/web_routers/sessions.py`). The payload is single-flight cached on the DB fingerprints (`profiles.py:386-456`), so polling is cheap when idle.

Response (`SidebarSessionsResponse`, `sessions.ts:216-267`; built at `profiles.py:793-808`):

```jsonc
{
  "recents":   { "sessions": [SessionInfo...],
                 "profiles_truncated": {"default": true},          // window came back full => more exist
                 "profiles_usage": {"default": {"cost_usd": 1.2, "tokens": 12345, "sessions": 87}} },
  "cron":      { "sessions": [SessionInfo...] },
  "messaging": { "sessions": [SessionInfo...], "total": 42 },
  "errors":    [{"profile": "x", "error": "…"}],                   // per-profile read failures
  "storage":   {"x": "corrupt"},                                   // damaged state.db
  "profiles_failed": {"x": {"failed": true, "retry": true, "error": "…"}}   // only when a sibling still returned rows
}
```

A total failure replaces the slices with "failed load" slices: no `sessions` key plus `failed:true, retry:true`. Do not render that as "No sessions yet" (`profiles.py:778-790`, `sessions.ts:224-228`).
Which sources go in which slice, what Mercury asks for, and how the panel groups them: `docs/chat-sources-protocol.md`.
Older backends 404 this route; Electron then falls back to three `GET /api/profiles/sessions?limit&offset&min_messages&archived&order&profile&source&exclude_sources` calls (`sessions.ts:180-209,296-342`, remembered per connection `:288`).

### B.2 Row shape: `SessionInfo` (`apps/desktop/src/types/hermes.ts:657-780`; stamped by `_tag_rows`, `profiles.py:187-198`)

```jsonc
{
  "id": "20260101_abc123",           // stored session id; for a compressed chain, the continuation TIP
  "title": "string|null",            // null => fall back to preview
  "title_source": "derived|llm|user|null",
  "preview": "string|null",          // first user prompt, shortened
  "source": "string|null",           // "tui","gui","desktop","cli","cron","telegram",...
  "model": "string|null",
  "started_at": 1767000000.0,        // unix seconds (float)
  "last_active": 1767000100.0,       // unix seconds; the sort key
  "ended_at": null,                  // number|null
  "message_count": 12,
  "tool_call_count": 3,
  "input_tokens": 0, "output_tokens": 0,
  "actual_cost_usd": 0.0, "estimated_cost_usd": 0.0,        // optional
  "is_active": true,                 // server heuristic: ended_at==null && last_active within 300 s. NOT a precise running flag.
  "archived": false, "pinned": false,
  "hidden": false,                   // hidden rows never reach sidebar pages
  "unread": false,                   // optional; derived read watermark
  "profile": "default", "is_default_profile": true,         // stamped by the aggregator
  "cwd": "string|null", "git_branch": "string|null", "git_repo_root": "string|null",
  "project_id": "string|null",       // null=infer from folder, ""=explicitly detached, else explicit id
  "parent_session_id": "string|null", "_branched_from": "…", "_reset_from": "…",
  "_lineage_root_id": "string|null", "_lineage_ids": ["…"], "continuation_kind": "compression",
  "is_internal_child": false,        // delegate_task child; normally absent from lists
  "handoff_platform": "string|null", "handoff_state": "…", "handoff_error": "…",
  "scheduler_owned": false, "cron_execution_id": "string|null",    // cron rows only
  "fork_after_row_id": 0, "fork_message_count": 0, "first_branch_message": "…",
  "connection_id": "…"               // client-stamped by Electron for non-primary gateways; never on the wire from one backend
}
```

Notes for the panel:

* **Running/working state**: the REST row only has the coarse `is_active` heuristic. Precise live state comes from the WS (see B.4).
* **Compaction**: `continuation_kind: "compression"` marks a row that is the continuation tip of a chain automatic
  context compression rotated (not a fresh chat, not a branch; `types/hermes.ts` documents it "so the sidebar can label
  the lineage"; set in `persistence/sqlite/conversation/_store/session_list.py`). Mercury draws the footer meter's
  layers glyph on such rows ("Continued after compaction"). The reference client's source declares the field but its
  row component draws no glyph for it in the checkout read.
* **Subagent count**: no field on the row. Subagent run rows are listed only when the profile sets `sessions.show_subagents` (`profiles.py:701-702,740`); the live count is `Usage.active_subagents` on `session.usage` / `session.stats` and in `subagent.*` events.
* **Archived/hidden**: archived and hidden are excluded by this route. Archived are fetched separately (`archived=only|include` on `/api/profiles/sessions`, `apps/desktop/src/store/sidebar-archive.ts`).
* Title for display: `title || preview || "New chat"`. Rows with `source` in `{acp, kanban, oneshot, subagent, tool}` are not sidebar chats in Electron (`apps/desktop/src/store/session-delta-patch.ts:49-52`); Mercury lists all but `subagent` in source groups (`docs/chat-sources-protocol.md` §1).

### B.3 WS alternative: `session.list {scope:"stored"}` [contract]

Params `CanonicalListParams` (`tui_gateway/contracts/canonical_sessions.py:187-203`; enforcement `gateway/session_controls.py:685-730`):

```
profile?: string|null
scope?: "live"|"stored"       // default "live"
limit?: int                   // 1..200, default 200
include_hidden?: bool         // default false (hidden or archived are skipped)
picker?: bool                 // adds picker fields (below); off by default because it costs more
workspace?: string|null       // only conversations of that folder
query?: string|null           // stored only; 1..200 chars; matches title or id substring
cursor?: string|null          // stored only; the previous page's next_cursor, bound to workspace+query+include_hidden
title?: string|null           // live-only title lookup; cannot combine with scope/workspace/picker
```

Result `{sessions: CanonicalSessionListRow[], scope: "stored"|"live", next_cursor?: string|null}`.
Row:

```
session_id: string   id: string   // id = lineage root; session_id/resolved_id = current tip
title: string        source: string|null     started_at: number|null     message_count: int
running: bool        // stored scope: ALWAYS false (hard-coded, gateway/session_listing.py `_picker_row`)
model?: string|null  resolved_id?: string|null   root_title?: string|null
// only with picker:true:
preview?: string|null   last_reply?: string|null   cwd?: string|null   git_branch?: string|null
workspace?: string|null last_active_at?: number|null   pinned?: bool|null
```

Behaviour (`gateway/session_listing.py:104-175`): ordered by last active descending; internal sources and `api_server` are excluded; only rows this transport may resume are offered; `next_cursor` is null once exhausted (a last page may be empty). It does not include `archived`, `unread`, per-row `profile` or `last_active` unless `picker:true`.
There is no cross-profile aggregate over WS: call once per profile with `profile`.
Electron does not use the stored scope for its sidebar (it uses REST B.1), so it is the less-exercised path.

### B.4 Live state

* `session.list {scope:"live"}` [contract] returns running sessions with `running: bool`.
* `session.active_list` is **not** in the canonical method list (70 at Hermes 2973acab88, plus the group controls in `gateway/session_group_controls.py`) but is served on the authority (`gateway/session_active_list.py`). Params `{profile?, current_session_id?}`.
  Result: `{sessions:[{current: bool, id, session_key, last_active, started_at, message_count, model, preview:"", title, source, status:"idle"|"starting"|"waiting"|"working"}]}`.
  `starting` = admitted but the agent has not started; `waiting` = blocked on an approval or clarify; `working` = turn running. A session absent from a well-formed list has ended its turn.
  Electron's busy dots use this: `apps/desktop/src/app/contrib/hooks/use-background-sync.ts:1470-1525`, `apps/desktop/src/store/session-states.ts:362-380`.
  If Mercury wants only contract methods, use `session.list` live scope plus event-derived state instead.
* Per-session `session.info` event: `{running?, turn_started_at?, title?, stored_session_id?, usage?, …}` (`SessionLiveInfo`).

### B.5 Keeping the list current (no full refetch)

Server: a file-signature watcher broadcasts to every connection (`tui_gateway/change_watcher.py:630-661,924,943`). The broadcast floor for `sessions.changed` is 2.0 s with the trailing edge preserved.

Event `sessions.changed`, payload `SessionsChangedPayload`:

```jsonc
{
  "profiles": ["default"],
  "broadcast_id": "<replay_epoch>:<n>",
  "full_refresh": true,                       // set only when ALL entries are full_refresh
  "changes": [{
    "profile": "default",
    "seq": 41,                                // monotonic per profile
    "session_ids": ["…"],                     // changed or new rows
    "deleted_ids": ["…"],
    "full_refresh": false,                    // rows could not be attributed
    "tree_changed": false
  }]
}
// An empty {} payload is the legacy "refresh everything".
```

Electron's handling (`apps/desktop/src/store/live-sync.ts:240-275`, `apps/desktop/src/store/session-delta-patch.ts:600-700`):

1. Per `(connection, profile)` it tracks `seq`. A stale seq is dropped; a gap or restart forces a full refresh; an entry with neither `session_ids` nor `deleted_ids` is a full refresh.
2. For each `session_ids` entry it fetches **`GET /api/sessions/{id}?profile=`** and patches the row in place (`session-delta-patch.ts:619`). `deleted_ids` removes rows.
3. A full refresh re-runs the sidebar route (B.1), trailing-edge coalesced to one per 10 s (`SESSIONS_LIST_TICK_GAP_MS`, `apps/desktop/src/app/contrib/hooks/use-scoped-sessions-change-sync.ts:33`). It is held while the user is in a typing burst (1.5 s quiet window).
4. After a turn ends, the stream hook schedules one refresh 300 ms later (`apps/desktop/src/app/session/hooks/use-message-stream/index.ts:~308-325`) so a fresh title appears.
5. Title changes also arrive live as `session.title {session_id (stored key), title}`.

Polling backstops (`use-background-sync.ts:824-842`):

* with `change_events:true`: live-status snapshot every 30 s, cron every 5 min
* without it (older backend): live status every 1.5 s, messaging every 10 s, cron every 30 s
* sleep/wake or focus return re-reads the open transcript at most once per 5 s (`TRANSCRIPT_RETURN_REFRESH_MIN_GAP_MS`, `:858`)

Other change events a panel may want: `projects.changed {profiles?, profile_seqs?, full_refresh?, broadcast_id?}`, `cron.changed`, `platforms.changed`, `pairing.changed`, `skills.changed`, `groups.changed`.

---

## C. Opening a session in a tab

### C.1 `session.resume` [contract]

Params `CanonicalResumeParams` (`tui_gateway/contracts/canonical_sessions.py:63-79`):

```
profile?: string|null
session_id?: string          // the STORED id from the sidebar (empty string default)
title?: string|null          // resolve by title instead (Bot Chat)
latest?: "cli"|"tui"|null    // resolve "most recent" for a surface
workspace?: string|null      // with latest
source?: string|null         // Electron sends "desktop"
editor?: object|null
api_key?: string|null        // re-supplies a launch-only key a restart revoked
defer_history?: bool         // Electron: true on a normal open
omit_messages?: bool         // true => messages=[] and messages_omitted=true; the client pages the transcript
cols?: int|null              // Electron sends 96
display_projection?: bool    // also return display_messages (the TUI's projection)
```

Electron's cold open (`apps/desktop/src/app/session/hooks/use-session-actions/resume-owner.ts:128-142`):

```json
{"session_id":"<stored id>","cols":96,"source":"desktop","defer_history":true,"omit_messages":true,"profile":"<sibling profile, only if not the launch profile>"}
```

Watch windows send `lazy:true`, which the canonical adapter rewrites to `omit_messages:false` (`canonical-protocol.ts:428-435`). `session.activate` (warm re-attach) is sent as `session.resume` (`canonical-protocol.ts:333-336`).

Result `CanonicalSnapshot` (`canonical_sessions.py:157-185`). `session.create` returns the same shape.

```jsonc
{
  "session_id": "string",            // the id to use for prompt.submit / interrupt / detach
  "stored_session_id": "string",     // durable id; may be a compression tip
  "messages": [TranscriptMessage],   // [] when omit_messages
  "messages_omitted": true,          // bool|null
  "display_messages": null,          // only with display_projection
  "message_count": 12,
  "running": false,                  // a turn is in flight
  "authority_epoch": 3,              // int; stamps events
  "replay_epoch": "abc",             // string; qualifies seq for session.events.since
  "last_sequence": 57,               // int; seq of the last event the snapshot reflects
  "subscription_id": "sub_…",        // pass to session.detach
  "revision": 9,                     // CAS fence for session.mutate
  "execution_generation": 2,         // required by session.interrupt / steer / redirect / approval
  "pending": [CanonicalPendingAdmission],   // queued/started prompts
  "queue_held": false,               // bool|null
  "prompts": [CanonicalPendingPrompt],      // open approval/clarify cards
  "info": CanonicalSnapshotInfo,
  "pending_connection": null, "todo_state": {"todos":[…],"revision":1}, "open_requests": [{id, method, params}]
}
```

`CanonicalSnapshotInfo` (all optional unless noted): `desktop_protocol: "hermes-gateway-v1"` (required), `source, model, provider, lazy, profile_id, profile_name, cwd, branch, project, terminal_backend, edit_approval_policy, reasoning_effort, service_tier, fast, title, archived, started_at, last_active_at, yolo, approval_mode, api_mode, tool_count, usage, tools, skills, mcp_servers, enabled_toolsets, context_length, version, …`.

Fences you must keep per session: `execution_generation` (control verbs), `revision` (mutations), `last_sequence`/`replay_epoch` (replay). Electron stores them from the snapshot (`canonical-protocol.ts:786-798`, `adoptRevision` `:707-714`).
It also replays `snapshot.prompts` as synthetic `approval.request` / `clarify.request` events so a reopened tab shows the pending card (`canonical-protocol.ts:~790-796`).

### C.2 `TranscriptMessage` (what `messages` rows look like)

Producer: `tui_gateway/session_history.py:356-440` (`_history_to_messages`). Schema: OpenRPC `TranscriptMessage` (`additionalProperties: true`). **There is no content-parts array.** A row is flat.

```jsonc
// user / assistant / system row
{"role":"user|assistant|system", "text":"<display text>",
 "timestamp": 1767000000.5,                // float unix s; display-only
 "row_id": 1234,                           // durable messages row id; rewind/reaction target
 "display_kind": "skill_invocation|steer|failed_turn|model_switch|…",   // optional
 "display_metadata": {…},                  // optional; model switch / delegation / reactions / error
 "reasoning": "…", "reasoning_content": "…", "reasoning_details": …, "codex_reasoning_items": …}   // assistant sidecars, only when present

// tool row: a SEPARATE role:"tool" row, not nested in the assistant row
{"role":"tool", "name":"terminal", "tool_call_id":"call_…",
 "context":"<80-char preview of args>", "args":{…full args…}, "labels":[ToolLabel],
 "timestamp": …, "display_metadata": {"tool_result_metadata": …},
 "content": …}      // present ONLY for write_file, patch, skill_manage, clarify; other tool outputs are omitted from this projection
```

Rules: hidden rows (`display_kind:"hidden"`) are dropped; empty rows are dropped unless they carry reasoning sidecars; compaction handoffs become system rows. Images read `[image]` unless `inline_images`.
`ToolLabel = {kind, app, action, emoji, text, name, preview?}`.
Tool *results* for ordinary tools are not in the stored projection, so a reopened tool row has call info but no output until you fetch the full row (`GET /api/sessions/{id}/messages/{row_id}`, Electron's `getSessionMessage`, `sessions.ts:732-750`).

### C.2a Notices, and messages from other agents

Rows the gateway writes in the person's name (`role:"user"`) with a `display_kind` of `async_delegation_complete`, `process_complete`, `internal_notification`, `model_switch`, `auto_continue` or `personality_switch` are *notices*: Mercury draws one quiet line (the gateway's `display_text`, else a plain title for the kind) with the result folded under it. Two things arrive under those kinds that are not notices, and are told apart **by their text**, never by `display_kind` or `display_metadata` (older rows carry only `gateway_input_owner`, no `presentation`, no `submission_id`, no `display_text`):

- **A message from another agent.** `internal_notification` rows whose content starts `Message from 🤖 <Name> (@<handle>): <body>` (the handle may carry a connection, `@handle@machine`, or the sender's reach, `@machine/profile`; the legacy form is `[Message from agent '<Name>'] <body>`; the same pattern in a plain user row is read the same way). Mercury builds it as a message, not a notice, and draws a card: the sender's orb, `Message from <Name>`, a `No reply needed` tag when the body opens with `[no reply needed]` (case-insensitive; the tag is cut from the body), the time, and the body as markdown, open. Only a body past 12 lines folds, behind `Show more`. The chat list shows an untitled chat with such a preview as `Message from <Name>: <first line>`.
  - **The sender's machine** comes from the stamp's reach, else from the body's last `Reply to: <machine>/<profile>` line (the Mercury plugin adds it to `message_agent` calls across machines; the line is taken out of the shown body). `docs/agent-delivery-protocol.md` § The sender's address has both forms.
  - **Same machine:** a last line `Reply to: <handle> (this machine)` (added to local `message_agent`/`agent_message` sends by plugin 0.7.1; matched case-insensitively, whole line only) says the sender is on the machine this chat belongs to. A stamp's own reach wins over it, and the last `Reply to:` line of the body decides between the two forms. Mercury resolves it to the chat's own machine (the host the tab's session lives on), shows `on <that machine's label>` and looks the handle up on that machine only, so clicking opens that machine's agent; the line is taken out of the shown body. When that machine isn't among the connected ones, the card reads as it does without the line.
  - **Machine known:** the card shows `on <Machine>` (muted) beside the name. The machine part is matched, ignoring case, against each connected machine's label, This device's host name and the peer names its group members' reach uses; a match shows that machine's label and the agent with that handle on that machine only (orb, colour; clicking opens its Bot Chat there). No match shows the raw machine part, with a letter orb and no click.
  - **Machine unknown, and the handle is on more than one connected machine:** `machine unknown` (muted, italic), a letter orb in a stable colour, no click action, and a tooltip saying why (the message doesn't say which machine sent it). Mercury never picks the first match.
  - **Machine unknown, handle on one machine (or none):** as before: the agent by handle across every machine's roster, else a letter orb; clicking opens its Bot Chat.
- **An answer to a message we sent with `message_agent`.** It comes back as a `process_complete` (or `internal_notification`) row: `[IMPORTANT: Background process proc_… completed … Command: …dm_delivery.py --run-delivery … -p <profile>  Output: {"outcome":"@<handle> answered.","reply":"<text>","status":"settled","delivery_id":"…"} ]`. The replying agent is the handle in the `outcome` line, else the `-p <profile>` of the runner's command (a `default` profile or no name reads as "your teammate"). When the answer's `delivery_id` (else its process id) matches a `message_agent` call in the transcript, it is attached to that call's letter card and the notice is not drawn. An answer no call claims, whose notice holds nothing else, is drawn as the same card titled `Reply from <Agent>`. A failed or empty answer, or a notice that also carries other processes, stays the quiet line.

All other notices (subagent or process finished, model or personality switch) are unchanged.

### C.3 Transcript, in two ways

**Electron path (REST).** It fires `GET /api/sessions/{id}/messages` **concurrently** with `session.resume` and paints the REST page as soon as it lands (`apps/desktop/src/app/session/hooks/use-session-actions/index.ts:1900-1980`; comment at `:1960-1966`).

* Request: `GET /api/sessions/{id}/messages?profile=&limit=&order=latest|oldest&before_cursor=&include_compacted=&tool_preview_chars=` (`sessions.ts:673-726`; server `hermes_cli/web_routers/sessions.py:975-1016`).
* Default page is the latest 120 rows (`LATEST_SESSION_MESSAGES_LIMIT`, `sessions.ts:766`); server max 500. `tool_preview_chars=2048` bounds long tool outputs (`TOOL_OUTPUT_PREVIEW_CHARS`, `:757`).
* Response: `{profile?, session_id, messages: SessionMessage[], pagination?: {has_more?, limit, next_cursor?, offset, order?, returned}}` (`hermes.ts:886-904`).
* `SessionMessage` here is the raw DB wire row, not the WS projection (`hermes.ts:808-877`). Fields: `role: assistant|system|tool|user`, `content`, `display_content?`, `tool_calls?`, `tool_name?`, `tool_call_id?`, `reasoning?/reasoning_content?`, `id` or `row_id`, `timestamp`, `content_truncated?`, `compacted?`.
* Older rows: `before_cursor=<pagination.next_cursor>` with `order=latest` (`sessions.ts:1053-1075`).
* Only trust the page as the tail when `pagination.order === "latest"` (older backends ignore `order`).

**WS path [contract]: `session.transcript`.** This is the better fit for Mercury, because it needs no second credential or route. It reads without attaching, builds no agent and writes nothing (`gateway/session_stored_reads.py:1-30`).

```
params StoredTranscriptParams:  profile?, session_id (required), subagent_id?, cursor?: string|null, limit?: int = 100 (max 500), order?: "oldest"|"latest" = "oldest", inline_images?: bool = false
result StoredTranscriptResult:  {session_id, rows: StoredTranscriptRow[] (always oldest-first inside a page), next_cursor: string|null, reset: bool,
                                 subagent_id?, available?, running?, child_session_id?}
StoredTranscriptRow = TranscriptMessage + {row_kind: "message"|"compaction", compacted_messages?: int|null, truncated?: bool|null}
```

* `order:"latest"` first page is the newest rows; each `next_cursor` goes older; `next_cursor` is null after the oldest page.
* `order:"oldest"` is a forward poll: the cursor is never null while available; an empty page means caught up; pass the cursor back to get appended rows.
* `reset:true` means the rows restart from the first page and replace what you hold (compaction, rotation, rewind, edit).
* Page limits: 500 rows, about 2 MiB of JSON (`session_stored_reads.py:42-44`). A row too large for a page keeps only its head (`truncated:true`).
* It runs concurrently with other RPCs on the same socket (`tui_gateway/ws.py:106`).
* Whether its tool rows carry results matches the resume projection **[inferred]**; verify against a live session.

Recommended Mercury open (WS only): `session.resume {session_id, profile?, omit_messages:true, defer_history:true, source:"desktop"}` for the snapshot, then `session.transcript {order:"latest", limit:120}` for rows. Page older with the cursor. Compare `rows` with the live stream using `row_id` / `persisted_turn`, not text.

### C.4 Detach / close

* Contract: `session.detach {session_id, subscription_id, end_reason?: string|null}` → `{session_id, subscription_id, detached: bool}`. A stale subscription id answers `detached:false` (`tui_gateway/contracts/canonical.py:413-433`).
* **Electron never calls `session.detach`.** No non-test source references it. It keeps resumed sessions warm in `sessionStateByRuntimeId` and re-attaches with `session.resume` (`use-session-actions/index.ts:1332-1420`). The only close-like call is legacy `session.close {session_id}`, used when deleting a chat or discarding an unused draft (`index.ts:635,1018,3063`).
* Server behaviour (`gateway/session_authority.py:502-531`, `gateway/session_viewer_close.py:71-88`):
  * `detach` without `end_reason` removes only this subscription. The session stays live on the owner (and a socket drop arms an orphan-close grace timer).
  * `detach` with `end_reason` and **no remaining subscribers** closes the viewer session: it interrupts that session's background delegations (`viewer_close:<reason>`), refuses new ones, and ends an idle local session's row with that reason. `end_reason` is snake_case (`cli_close`, `tui_close`, `tui_shutdown` are the existing values).
  * The call is a no-op for stored-history mounts (`is_history_mount`).
* Mercury rule: on tab close send `session.detach` with `end_reason` **omitted** if the user may reopen the chat or the agent may still be working. Send `end_reason` only for an explicit "end conversation".
* Attaching again after a detach is a fresh `session.resume`, which returns a new `subscription_id`. Never reuse an old one.

---

## D. Streaming

All events arrive as `method:"event"` notifications scoped by `session_id` (the **runtime** id from the snapshot, not necessarily the stored id). Stored-id events: `session.title`, `session.reclaimed`.

### D.1 Turn events and payloads

(Types from `components.schemas`; handler cites are Electron's.)

| type | payload | notes / reducer effect |
|---|---|---|
| `message.start` | `{turn_id?: string, display_kind?, display_text?, notification_category?, text?}` | Arms busy and awaiting, sets `streamTurnId`, `turnStartedAt`. A re-sent start with the same `turn_id` is ignored (`gateway-event/message-stream.ts:150-258`). |
| `message.delta` | `{text: string\|null, rendered?, verbose?, turn_id?, segment?: int, offset?: int}` | Assistant text chunk. `text:null` = segment boundary. `offset` is a UTF-16 code-unit offset inside `segment` (see D.3). |
| `message.interim` | `{text, already_streamed: bool, turn_id?, segment?}` | Seals the current text as its own bubble (commentary beside tool calls). `message.complete` will not wipe it (`message-stream.ts:289-304`). |
| `reasoning.delta` | `{text, rendered?, verbose?}` | Streamed reasoning chunk, appended to the reasoning part. |
| `reasoning.available` | `{text, …}` | A completed reasoning block (non-streaming providers); **replaces** the reasoning part (`message-stream.ts:340-350`). |
| `thinking.delta` | `{text, …}` | Legacy; mostly spinner text. Electron does NOT put it in the transcript; it only feeds a "provider wait" status line (`:306-316`). |
| `tool.generating` | `{name}` | Model is emitting args. Status only (no id, no args); do not make a row from it (`tools.ts:150-175`). |
| `tool.start` | `{tool_id, name, context?, args?: object, args_text?, preview?, labels?}` | Creates a running tool part keyed by `tool_id`. |
| `tool.progress` | `{tool_id, name, progress: number, total?, percent?: int, message?}` | Annotates a running row; never mutates the transcript (`tools.ts:98-130`). |
| `tool.complete` | `{tool_id, name, args?, duration_s?, result?: any, summary?, result_text?, inline_diff?, todos?, revision?, labels?, image_path?}` | Resolves the part by `tool_id`; routes to the bubble that owns the call even if sealed (#113035 in comments). |
| `tool.output_risk` | `{tool_id, name, risk, findings: string[], redacted: bool}` | Warning decoration. |
| `todo.updated` | `{todos: [], revision}` | Full snapshot. |
| `subagent.start\|progress\|tool\|thinking\|complete` (+ `spawn_requested`) | `SubagentEventPayload {goal, task_count, task_index, subagent_id?, parent_id?, child_session_id?, depth?, model?, status?, summary?, duration_seconds?, tool_name?, text?, …}` | Subagent rows. A terminal `subagent.complete` is accepted even after Stop (`tools.ts:225-262`). |
| `message.complete` | `{text?, usage?, status?: "complete"\|"error"\|"interrupted", reasoning?, warning?, error?, partial?, recoverable?, error_surface?, failure_reason?, rendered?, response_previewed?, response_reused?, response_transformed?, billing?, paused?, persisted_turn?: {row_ids: int[], complete: bool, user_row_id?, final_assistant_row_id?, user_row_ids?, submission_id?}, unsaved?}` | Ends the turn (handler `message-stream.ts:418-533`; reducer `use-message-stream/index.ts:829-960`). |
| `error` | `{message, code?, error_surface?: {layer, code, retryable, provider?, model?, resets_at?, billing_url?, org_id?, usage_limit?}}` | A session-level failure outside a turn (agent init, model switch, compression, resume). A failed **turn** ends with `message.complete {status:"error", error, partial}`. |
| `status.update` | `{kind: "status"\|"lifecycle"\|"compacting"\|"goal"\|"loop"\|"heartbeat"\|"process"\|…, text}` | Transient status line. |
| `session.info` | `SessionLiveInfo {running?, turn_started_at?, model?, provider?, title?, stored_session_id?, usage?, cwd?, branch?, …}` | Busy flag and settings. `running:false` settles a turn whose terminal frame was lost, but only after a 15 s grace from an optimistic submit (`use-message-stream/utils.ts:257`). |
| `session.usage` | `{usage?, input_tokens?, output_tokens?, context_tokens?, context_length?, active_subagents?, …}` | Mid-turn tick; the final value is on `message.complete.usage`. |
| `session.title` | `{session_id (stored), title}` | Auto-title. |
| `approval.request` / `clarify.request` | see snapshot `prompts` | Answer with `approval.respond {session_id, execution_generation, prompt_id, choice}` / `clarify.respond`. `approval.cancelled` = dropped by interrupt (not a refusal). |
| `session.reclaimed` | `{session_id, stored_session_id, reason}` | Backend reaped the live session; re-`session.resume`. |

**Ordering [inferred]:** a normal turn is `message.start` → (`reasoning.delta`* , `message.delta`*, `message.interim`, `tool.generating`, `tool.start`, `tool.progress`*, `tool.complete`)* → `message.complete`; `session.info`/`session.usage`/`session.title` interleave. Nothing in the contract fixes this; rely on `seq` and ids, never on adjacency. `message.start` can be missing (the backend resumed mid-turn or the client attached late); the reducer handles deltas without a start by creating a bubble (`use-message-stream/index.ts:574-593`).

Sequence stamps: every session-scoped event carries `seq` (per-session monotonic, stamped by `tui_gateway/event_replay.py`), `replay_epoch`, `authority_epoch`, `execution_generation`, `admission_id`. Electron fences late frames from a cancelled execution with them (`gateway-event/index.ts:114-159`).

### D.2 How Electron's reducer builds transcript messages

Dispatcher: `apps/desktop/src/app/session/hooks/use-message-stream/gateway-event/index.ts:205-322`. It walks an ordered handler list (`:88-103`) until one consumes the event. Stream handlers are `message-stream.ts` and `tools.ts`. State mutators are in `use-message-stream/index.ts` (`appendAssistantDelta :574`, `appendReasoningDelta :595`, `upsertToolCall :630`, `finalizeInterimAssistantMessage :710`, `completeAssistantMessage :829`).

Model that works:

1. State per runtime session: `messages: ChatMessage[]`, `busy`, `awaitingResponse`, `turnLive`, `streamId`, `streamTurnId`, `interrupted`, `turnStartedAt`, `usage`.
   A `ChatMessage` is `{id, role, parts[], pending?, interim?, error?, completedAt?, durationS?, rowId?, persistedTurn?}`. Part kinds: `text`, `reasoning`, `tool-call` (running → complete).
2. `message.start` → new pending assistant bubble. `message.delta` → append to the last `text` part. `reasoning.delta` → append to the `reasoning` part. `tool.*` → upsert a `tool-call` part by `tool_id` into the bubble that owns it.
3. **Text and tool order**: queued text deltas are flushed before every tool event so a tool part never jumps ahead of the text that preceded it (`index.ts:630-640`, `tools.ts:~179`).
4. `message.interim` → freeze the current bubble (interim = true); later deltas open a new bubble.
5. `message.complete` → flush, then settle the bubble:
   * `status:"error"` → mark the bubble failed with `error` and `error_surface`; keep the streamed text only if `partial:true`.
   * `status:"interrupted"` → terminal state, `paused:true` means a continuation follows.
   * otherwise merge `text` as the final text part (skipped if `response_reused` and the text is already shown).
   * attach `persisted_turn` so the bubble addresses its durable `row_id`s; set `usage`.
6. Batching: deltas are queued and flushed at most every 40 ms, scaling to 3× the last flush cost and capped at 250 ms; hidden window uses 250 ms (`use-message-stream/utils.ts:215-242`, queue `index.ts:354-470`). Flush also on tool events, `message.interim`, `message.complete`, window focus and visibility.

### D.3 De-duplicating replayed frames: segment identity

`message.delta` / `message.interim` carry `{turn_id, segment, offset}` (`apps/desktop/src/app/session/hooks/use-message-stream/segment-identity.ts`, spec header `:1-15`).
Keep a cursor `{turnId, segment, end}` per session. A delta is applied as:

* new turn or higher segment → apply whole, cursor = `{turnId, segment, offset+len}`
* lower segment, or `offset+len <= end` → drop (re-send)
* overlap → apply only `text.slice(end - offset)`
* gap → apply whole

A seal (`message.interim`) for a segment already passed is dropped. Without this, a reconnect replay paints the reply twice (#144609, #128158 in the comments). Unstamped frames just append.
Tool events are de-duplicated differently: `isRedeliveredToolEvent` and `toolEventOwnerMessageId` match on `tool_id` and args (`use-message-stream/index.ts:~672-696`).

### D.4 Replay after reconnect

Client implementation: `apps/shared/src/json-rpc-gateway.ts:223-262,1020-1075`.

* The client remembers the last seen `seq` per session and a per-session `replay_epoch`.
* On reconnect it calls `session.events.since {profile?, session_id, last_sequence?: int, last_seen?: int, replay_epoch?: string|null}` for each (10 s timeout) and parks live frames for those sessions until the reply is applied, so nothing is dispatched twice.
* Result `CanonicalEventsResult` (`canonical_sessions.py:354-380`):

```
{events: [{type, session_id, payload, replay_epoch, seq, authority_epoch?, execution_generation?, admission_id?}],
 latest_seq: int, last_sequence: int, epoch: string, replay_epoch: string,
 truncated: bool, snapshot_required: bool, count: int, open_requests?: OpenRequestEntry[]}
```

* If `snapshot_required:true` (epoch changed, the ring (about 512 frames) truncated, or cursor ahead): drop the watermark and **re-`session.resume`** for a fresh snapshot (Electron emits a synthetic `session.replay_gap`). Legacy `truncated:true` without it also means a gap.
* Replayed events are marked client-side `replayed:true` so side effects (sounds, preview offers, "skill saved") skip them (`tools.ts:~50-60`).
* Fast path: when `gateway.ready.resumed_handshake` is true, the first frame is `client.hello {capabilities?, replay_epoch?, watermarks?: {sid: seq}, session_epochs?, session_profiles?, replay_budget_bytes?}` (`tui_gateway/contracts/canonical_hello.py`, `gateway/session_hello.py`). Its single answer carries `capabilities_result`, `skin_etag`, `per_session_replay[]` (each a `session.events.since` result plus `session_id` and a per-session `error`: `not_found`, `permission_denied`, `profile_mismatch`, `invalid_params`) and the deduped `open_requests`, replacing one `events.since` per session. A window the byte budget cut says `more`; the rest is read with `session.events.since {last_sequence, replay_epoch, max_bytes}` (only when ready advertised `replay_paging`).
* **Mercury's reconnect** (`GatewayChannel.TryHelloAsync`, `ChatHub.Follow`, `ChatSession.CatchUpAsync`): a new connection reads every open chat's cursor (`ChatSession.ReconnectCursor`: runtime id, last applied seq, the snapshot's `replay_epoch`, profile for a sibling; the tab on screen first, at most 256) once ready arrives. With cursors and `resumed_handshake`, the channel sends `client.hello` (capabilities `{server_requests, client}` folded in) instead of the two `client.capabilities` calls; any failure of it (-32601, a refusal, a 10 s timeout, an answer without `per_session_replay`) sends those calls on the same socket and every chat takes the old path. A chat with a complete window (no `error`, not `snapshot_required`, not `truncated`) keeps its transcript on screen: the window's events go through the live, seq-fenced apply, `more` pages are read, then `session.resume` attaches the new socket, and when the snapshot's `last_sequence` is ahead the gap is read the same way. Anything in doubt (a per-session error, a refused page, the resume landing on another runtime or epoch, the ring ending short of the snapshot) falls back to the old path for that chat only: re-read the transcript and adopt the snapshot (reused if the resume already ran). The hello's `open_requests` are routed once like live request frames (`ChatHub.Claim`; a card already shown is not added twice, one nobody claims is left alone, never declined). A caught-up chat's cards follow the snapshot: one it no longer lists goes, except a frame copy when the snapshot leaves `open_requests` out. The connection log marks such a connect `hello`.
* Seq counters are per owner process; after an owner restart the old watermark is invalid. The epoch check above is what catches that.
* `session.resume` itself returns `last_sequence` and `replay_epoch`; events with `seq <= last_sequence` are already reflected in the snapshot. Seed the cursor from the snapshot and ignore older frames.
* The snapshot's `pending` (and every `session.info` `pending`) lists the RUNNING turn's admission too, as `status:"started"` (`gateway/session_queued_controls.py` `pending_rows`, `session_authority.py` `_pending_rows`), while that turn's user row is already in the stored transcript. Mercury paints a queued row's bubble when it sees it go from `queued` to `started`; a re-attach that re-reads the transcript must therefore forget which rows it saw queued (`ChatSession.ResetLiveStateLocked`), or the running turn's message shows twice (the stored row plus a "started" bubble).

### D.5 Bridge tools: `tool_call`, `tool_search`, `tool_describe`

Hermes hides deferred (MCP, plugin, connector and some core) tools behind three bridge tools (`tools/deferral.py`, `tools/calls.py::_dispatch_bridge_tool`). The gateway still reports the bridge's own name, so `tool.start`/`tool.complete` say `tool_call` with `context` = the app name ("Process Manage"); what runs is in `args` and `labels`. Mercury draws the step as the tool(s) it runs (`ToolViews.For`, `BridgeCalls.Expand`).

* **Labels.** `labels` (`tui_gateway/tool_progress.py::_tool_labels` → `tools/tool_labels.py::labels_for_call`) is an array of `{kind: tool|mcp|connector, app, action, emoji, text, name, preview}`, one per inner call in call order, on `tool.start`, `tool.complete` and the stored `role:"tool"` row (`session_history.py::_bridged_tool_labels`). `text` is `"app · action"` (just `app` with no action); `preview` is the call's primary argument, clipped by the gateway (`wait proc_a38aa0808bb 400s`: not the full id). A direct built-in tool carries none; an MCP or connector tool carries its own. Mercury keeps them on `ToolPart.Labels`; a completion's labels replace the start's only when non-empty. `tool_search` and `tool_describe` carry one label each (`Searching tools` / `Reading tool details`), which Mercury does not use (it words those steps from args and result).
* **Args.** `tool_call` takes `{calls:[{name, arguments}]}` (`arguments` may arrive as a JSON string), or the legacy single `{name, arguments}`. Hermes accepts exactly one entry for a local tool and several only when every name is `connectors__<app>__<tool>` (`normalize_tool_call_entries`, `local_batch_error`); `tool_search` takes `{queries:[…], limit?}`, `tool_describe` `{names:[…]}`.
* **Result: one local tool.** The call is re-dispatched as the real tool, so `result` is that tool's own result, unwrapped: a bridged `read_file` result is exactly a direct one. A refusal of the whole call (bad name, schema validation) is `{"error": "…"}` with `hint`/`path`/`constraint`/`parameters`; the step keeps that error.
* **Result: connector batch** (`tools/connectors/dispatch.py`, `gateway/merge.py::assemble_results`): `{results:[{index, name, response | error:{code,message}, account?}], success_count, error_count, total_count}`. Each call gets its row (`ToolView.Steps`) from its entry; a batch refused whole is a plain `{"error"}` shown once on the step.
* **`tool_search` result** `{queries, total_available, results:[{query, matches:[name], available_sources?, hint?}], tools:{name:{…}}}`: shown as "Searched tools", the queries as the target, matched names as output (`query: names` per line when there are several queries). **`tool_describe` result** `{tools:{name:{description, parameters}}, not_found?:[…], errors?:{name:msg}}`: "Loaded tool details", names as the target, only `not_found`/`errors` as output.
* **`process_manage`** (`tools/process_manage_tool.py`, `terminal_backends/process_registry.py`), direct or bridged: args `{action: list|poll|log|wait|kill|write|submit|close|handoff, session_id, timeout, data, offset, limit}`. Results by `status`: `exited` (+`exit_code`, `output`, `command`), `timeout` (+`process_running:true`, `timeout_note`), `interrupted` (+`process_running` when a steer released the wait), `running` (poll: `output_preview`), `killed`, `already_exited`, `not_found` (+`error`), `ok` (stdin writes, `bytes_written`), and `{processes:[{session_id, command, status?, …}]}` for `list`. A wait longer than the configured cap is clamped: `timeout_note` starts "Requested wait of 400s was clamped to configured limit of 180s." (Mercury shows "wait capped at 180 s"; the later "Wait window … is not an error" sentence is not shown).
* **Wording** (`ProcessWording`, shared by the step and the activity strip): wait → "Waiting for / Waited for a background process", poll and log → "Checking / Checked …", kill → "Stopping / Stopped …", write and submit → "Sending / Sent input to …", list → "Listing / Listed background processes". The target is the id cut to 8 characters + `…` (`proc_a38…`); the right-hand meta is the outcome: `finished, exit N`, `still running`, `timed out`, `stopped`, `already finished`, `not found`.
* **Activity strip.** `ActivityWording.ToolPending(payload)` names a bridge by what it runs: the inner tool's usual phrase ("Reading file"), `process_manage`'s wording, else the label's `text`; several calls add ` +N`; `tool_search` → "Searching tools", `tool_describe` → "Loading tool details". A `tool.progress` frame for a bridge with no `args` keeps the label already showing.
* **Run summary and changed files** expand each bridge step into its inner calls first (`BridgeCalls.Expand`), so a bridged `patch`/`write_file` counts like a direct one; a connector batch counts each call.
* The stored `tool` row has `content` only for `write_file`/`patch`/`skill_manage`/`clarify`, so a reopened bridged wait shows its title and id but no outcome or output.

---

## E. Sending

### E.1 `prompt.submit` [contract]

Params `CanonicalSubmitParams` (`canonical_sessions.py:257-290`):

```
session_id: string            // snapshot.session_id (required)
text: string                  // required
profile?: string|null
submission_id?: string|null   // idempotency key; the adapter fills a random UUID if absent (canonical-protocol.ts:220)
input_id?: string|null        // legacy alias of submission_id
queued?: bool = false         // "run after the current turn", never redirects a live turn
attachments?: [{path: string, mime: string}]|null
display_kind?: "hidden"|null  // persisted but never rendered as a bubble
title_preview?: string|null   // titler input for big pastes
interrupted?, finite?, unattended?, hermes_launched?, surface?, voice_context?, voice_turn?, voice_aside?, turn_author?, api_text?, model_override?, clarify_batch?
```

**Minimum for a plain text prompt** (what Electron sends, `use-prompt-actions/submit.ts:1238-1256`, via `submitParams`):

```json
{"session_id":"<runtime id>","text":"hello","submission_id":"<uuid>"}
```

plus `profile` when the session belongs to a sibling profile. Add `queued:true` when sending while busy and you want it queued; Electron also sets this for queue drains. Attachments are `[{path, mime}]` with paths readable by the owner (`submit.ts:1238-1245`); inline bytes go through `image.attach_bytes`.

Result `CanonicalSubmitResult = AdmissionStatus | {voice_stopped: true}`:

```
AdmissionStatus {admission_id: string, ref: {profile_id, session_id}, sequence: int,
                 status: "queued"|"started"|"unknown"|"terminal", outcome: string|null,
                 authority_epoch: int, execution_generation: int|null}
```

The adapter rejects a receipt whose `ref.session_id` differs from the request (`canonical-protocol.ts:698-716`).
The reply streams on the event channel, not in this response. The receipt's `status` is `started` if the turn began, `queued` if it is behind another. Retrying the same `submission_id` is deduplicated by the owner. A lost ack is safe to retry, and a retry with changed text is refused (`submit.ts:1316-1345` handles this).
Related: `prompt.receipt {session_id, admission_id, include_result?}`, `prompt.cancel`, `prompt.replace_queued`, `prompt.steer_queued`, `prompt.resume_queue`, `prompt.resolve_unknown {session_id, admission_id, execution_generation}` (acknowledge a turn lost across an owner restart; never requeues), `prompt.recheck_detached_hold` (same params; `{status: "alive"|"dead"|"unverified"}`).

Lost turns: after an owner restart a turn that was running comes back in `pending` with `status: "unknown"` and its `execution_generation`; the FIFO behind it waits. With detached workers (Linux, `gateway.detached_workers`) it may also carry `detached_hold {first_detected_at, check_deadline_at, remaining_s}`: the owner checks the worker by itself until the deadline, refuses `prompt.resolve_unknown` while held, and refuses `prompt.recheck_detached_hold` before the deadline (`stale_generation`). Mercury shows such a row at the head of the queue strip with a note: Resolve (`prompt.resolve_unknown` at the row's generation) when not held, Check again (`prompt.recheck_detached_hold`) once a hold's checks are over. It never re-sends the text, since the agent may already have acted on it; the next `pending` fanout removes or restarts the row. An owner that answers -32601 to either method gets the note without actions (`ChatSession.ResolveLostAsync`, `RecheckLostAsync`, `QueuedPrompt.Lost`).

Optimistic UI: Electron appends the user bubble and arms `busy` before the receipt, then matches the receipt by `submission_id` (`receipt-user-rows.ts`). When `message.start` arrives, the queued row becomes that turn's prompt.

### E.2 `session.interrupt` [contract]

```
params  CanonicalInterruptParams: {profile?, session_id, execution_generation: int (required), hold_queue?: bool|null}
result  CanonicalSessionHandle:   {ref:{profile_id, session_id}, instance_id, authority_epoch, revision, execution_generation, execution_state: "idle"|"running"|"waiting"|"unknown"|"terminal"}
```

* Electron sends `{session_id}` plus `hold_queue:true` when the user's queue is paused (`use-prompt-actions/stop-turn.ts:166-172`). The adapter fills `execution_generation` from the last snapshot or event (`canonical-protocol.ts:437-441`), and throws "Session execution identity unavailable; reconnect…" if it has none. Mercury must track `execution_generation` per session from snapshots and event frames.
* Stop ends the turn only. Background terminal processes and subagents keep running (`stop-turn.ts:14-22`).
* The turn terminates with `message.complete {status:"interrupted"}` (and possibly `approval.cancelled`). Electron flips the UI to "stopped" immediately and reverts if the RPC fails.
* Related: `session.steer` and `session.redirect` `{session_id, execution_generation, text}` (mid-turn correction; ack `{status: "queued"|"redirected"|"rejected", text, execution_generation, authority_epoch, delivered?}`).

### E.3 Creating a new chat

`session.create` with `CanonicalCreateParams {profile?, request_id?, source?: "cli"|"tui"|"gui"|"acp"|"tool"|"oneshot", cwd?, row_cwd?, project_id?, model?, provider?, title?, hidden?, toolsets?, reasoning?, yolo?, client?: {name, version?, kind?}, …}` returns a `CanonicalSnapshot`. Use `source:"gui"` as already established. `request_id` makes create retry-safe (Electron keeps a map keyed by it, `canonical-protocol.ts:674-676`).

---

## F. Cost and flakiness notes (Electron code that explains slowness, reloads, jumps, duplicate tabs)

1. **Two transcript loads per open.** A cold open runs `GET /messages` (latest 120) and `session.resume` in parallel (`use-session-actions/index.ts:1900-1980`), then re-reads the page after the resume barrier (`rereadPageAfterResumeBarrier`, `:1983`), because a turn that finished between the REST read and the attach can leave a stale tail. A click also fires a hoisted prefetch before the owner lookup (`resume-prefetch.ts:20-50`); a 2 s coalescing cache (`sessions.ts:768-781`) exists because click-time, provisional-paint and resume paths asked for the same page three times.
   → Mercury: one `session.resume {omit_messages:true}` plus one `session.transcript {order:"latest"}`, keyed by `(profile, stored_id)`, in-flight deduped. Do not repeat the transcript read after the snapshot; the `last_sequence` cursor covers the gap.
2. **Warm-cache switch flicker.** Re-selecting a held session paints cached messages, then `session.activate` re-attaches. An unproven cache would show a stale prefix, so Electron arms a "transcript gate" to hide it (`index.ts:1332-1363`, #73646, #117867). Row identity (`row_id`) is the only safe proof; stamp each cached tail with `last_sequence`/`replay_epoch` and compare after the snapshot.
3. **Cold profile build can stall `session.resume` for a long time** (skills, MCP, memory load). Electron paints REST history without waiting (`index.ts:1960-1966`, #90130). With a WS-only client use `omit_messages:true` plus `session.transcript` (which builds no agent) so rows show before the agent is ready.
4. **Duplicate text during/after reconnect.** The same turn can reach the client twice (replay under new seqs, superseded attempt, second socket). Hence the segment cursor (D.3) and the re-sent-`message.start` guard (`message-stream.ts:161-166`). Painting a REST page while a socket redial is pending can double a turn, so Electron drops the page if a replay is pending (`index.ts:1953-1957`). Apply the snapshot, then replay `seq > last_sequence`, in that order, once.
5. **Streaming re-render cost and scroll jumps.** One commit plus a markdown re-parse per token is the cost; the floor is 40 ms, adaptive to 3× measured commit cost, max 250 ms (`utils.ts:215-242`, `index.ts:~410-470`). Flush before tool/interim/complete events or a tool part jumps ahead of text. A late `tool.complete` must go to the bubble that owns the call, not the live one (`index.ts:672-696`), or a second row is seeded under the user's message. Paging older history prepends rows: capture the reader's anchor *immediately before* the prepend commits (`transcript-window.tsx` `expandWindow(beforePrepend)`, `use-transcript-edge-paging.ts`; edge thresholds 48 px).
6. **Late stragglers into the wrong tab.** Unscoped stream events (`thinking.delta`, `status.update`) are dropped when no live turn exists (`gateway-event/index.ts:243-266`, #43142). Always route by `event.session_id`; never by "active tab".
7. **Late frames from a stopped/cancelled execution** are filtered by `authority_epoch` + `execution_generation` (`gateway-event/index.ts:114-148`). Skipping this makes Stop "un-stop".
8. **Duplicate tabs / rows.** Session identity has three layers: stored id, lineage root/tip (compression rotates the stored id while the turn keeps running), and runtime id. Electron keys sidebar rows by the *lineage root* and carries `_lineage_ids` so a persisted tab holding an intermediate id still matches (`hermes.ts:676-690`; `use-background-sync.ts:~830-836` re-polls live status at 1.5 s to catch a rotation). Two sources can also disagree on whether the local machine is `local` or `null`, which produced duplicate "This device" groups (`use-simplified-agents.ts:~196-203`). Key tabs and rows by `(profile, lineage-root-or-stored_id)`, resolve through `resolved_id`/`stored_session_id`, and keep one subscription per tab-key.
9. **Sidebar refresh storms.** `sessions.changed` fires on every state.db append during a stream (server floor 2 s). Electron patches per-id deltas, runs a full list refresh at most every 10 s, defers during typing, and relies on the ETag/304 + single-flight cache server-side. Mercury should do the same: per-id `GET /api/sessions/{id}` (or `session.list` + `query`) on `changes[].session_ids`, full refetch only on `full_refresh`, a seq gap or a reconnect.
10. **No `session.detach` on tab close** (C.4) means abandoned tabs keep their subscription and event traffic. Detach on close (see the `end_reason` caution). Electron's `session.close` on discard is the legacy verb; use `session.detach` on the canonical surface.
11. **Heartbeat/`running:false` races.** A `session.info {running:false}` arriving right after submit is a pre-start report; Electron ignores it for 15 s (`PRE_TURN_LIVE_SETTLE_GRACE_MS`, `utils.ts:257`, #86795). After that, trust it, otherwise the composer latches shut.
12. **Sleep/wake**: re-resume stale runtime ids on "session not found" and retry once (`submit.ts:~1285-1295`, `withSessionNotFoundResume`). A reconnect after sleep must time out (15 s) rather than sit in "connecting".

---

## Quick reference: method/event inventory for this feature

WS methods [contract]: `profiles.list`, `profiles.get_asset` (not in the canonical method list; served by the host handler, `tui_gateway/methods_profiles.py:453`), `session.list`, `session.create`, `session.resume`, `session.transcript`, `session.events.since`, `client.hello`, `session.detach`, `session.info`, `session.stats`, `session.interrupt`, `session.steer`, `session.redirect`, `session.mutate`, `prompt.submit`, `prompt.receipt`, `prompt.cancel`, `approval.respond`, `clarify.respond`.
REST (native-http ticket): `GET /api/profiles`, `GET /api/profiles/sessions/sidebar`, `GET /api/profiles/sessions`, `GET /api/sessions/{id}?profile=`, `GET /api/sessions/{id}/messages`, `GET /api/sessions/{id}/messages/{row_id}`.
Events consumed: `gateway.ready`, `message.start|delta|interim|complete`, `reasoning.delta|available`, `tool.generating|start|progress|complete`, `todo.updated`, `subagent.*`, `status.update`, `error`, `session.info|usage|title|reclaimed`, `approval.request|cancelled`, `clarify.request`, `sessions.changed`, `projects.changed`.

Open items I could not confirm from source alone:

* Exact event order within a turn (D.1 is inferred from handlers).
* Whether `session.transcript` tool rows include results for ordinary tools.
* `profiles.get_asset` is not in the OpenRPC canonical list, but the TS contract lists it (`apps/shared/src/gateway-contract.generated.ts:7186`) and the handler exists. Whether the owner's WS surface serves it for a host-scoped ticket was not exercised.
