# Settings page — what it reads and writes

Mercury's Settings page (rail gear, ⌘,) follows KHost's App Settings layout: areas down the left, the shown area's
panels as cards on the right, a search across every row. Content and wording come from the reference client's
settings (`apps/desktop/src/app/settings/`, field copy in `constants.ts`, sessions copy in `i18n/en.ts`). Read from
source; line numbers drift. `D/` = `apps/desktop/src/`.

## Areas and their backing

| Area | Row | Backing | Write |
|---|---|---|---|
| Interface | Show the chats panel | `ShellLayout.ChatsCollapsed` (layout.json, this Mac) | immediate |
| | Panel width | `ShellLayout.ChatsWidth` (220–560) | on blur/Enter |
| | Hand-picked order | `ShellLayout.Orders` | Reset |
| | Footer gauges (5) | `ShellLayout.Footer` (`FooterItems`) | immediate; Default footer resets to null |
| Appearance | Light or dark | follows macOS (`prefers-color-scheme` in `theme.css`) | read-only |
| | Coloured chats | `ShellLayout.SessionColors` | Clear… (asks) |
| Sessions (agent) | Auto-archive stale chats | `sessions.auto_archive` + `sessions.auto_archive_days` | immediate |
| | Archived chats | — | read-only: Set up in Hermes desktop |
| Model (agent) | Default Model | `POST /api/model/set {scope:"main", provider, model}` | immediate; `confirm_required` shows the warning + Confirm |
| | Auto-Compression | `compression.enabled` | immediate |
| | Compression Threshold | `compression.threshold` (ratio; shown as %) | on blur/Enter |
| | Protected Recent Messages | `compression.protect_last_n` | on blur/Enter |
| | Compression model | `GET /api/model/auxiliary` task `compression` | read-only: Set up in Hermes desktop |
| | Subagent Model | `delegation.model` / `delegation.provider` | read-only: Set up in Hermes desktop |
| | Parallel Subagents | `delegation.max_concurrent_children` | on blur/Enter |
| | Subagent Timeout | `delegation.child_timeout_seconds` (0 or ≥ 30) | on blur/Enter |
| | Subagent Reasoning Effort | `delegation.reasoning_effort` (`""` inherits) | immediate |
| Machines | Saved connections | `GatewayPool.Hosts` state | read-only |
| About | Mercury / Riftway / .NET / Hermes | assembly versions; Hermes from `GET /api/status` `version` per machine | read-only |

Agent areas edit the agent chosen in "Settings for" (machine + profile). Every request names it in `?profile=`; on
this device the ticket is minted for that agent's home, so the page lists the machine's agents (`GET /api/profiles`)
before it reads any of them. A remote goes through its own gateway and token.

## Config reads and writes (same as the reference client)

- Read: `GET /api/config?profile=<p>` returns the whole merged record (defaults filled, `model` flattened to a string,
  `model_context_length` added; `hermes_cli/web_server_config.py:_normalize_config_for_web`). It holds secrets:
  `HermesSettings.Parse` reads the named fields and drops the record.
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
  base_url, reasoning_effort?, …}]}`; a task whose provider is empty, `auto` or `main` follows the main route ("Auto").
  Setting one is `POST /api/model/set {scope:"auxiliary", task, provider, model}` — not wired in Mercury yet.
- Version: `GET /api/status` (public liveness probe, `hermes_cli/web_routers/status.py:get_status`) carries `version`
  and `release_date`; no profile needed.

## Behaviour

- Each control saves at once (`SettingsPageState.RunAsync`): the row shows "Saving…", then "Saved" for 2 s; a refusal
  shows "Couldn't save: <reason>" on the row and the control goes back (re-keyed so the DOM drops the typed value).
  A later write on the same row owns the row's status; an earlier one finishing late changes nothing.
- Text/number fields commit on blur or Enter; Escape in one restores the saved value. Escape in the search clears it;
  Escape elsewhere closes the page. ⌘F focuses the search.
- Search matches every typed word against the row's label, note, keywords, panel title and area title; areas with no
  match dim in the rail.

## Live-verified

A throwaway `[LiveFact]` created a blank `mprobe-<id>` agent (`POST /api/profiles {name, clone_from:null}`), wrote
every agent-scope field above through `PUT /api/config` (archive on/7 days, compression off, threshold 0.62, protect
12, children 3, timeout 45, effort low), read each back through `GET /api/config`, set Never (days kept at 7), read
`/api/status` and `/api/model/auxiliary`, then deleted the agent. The default model write is the same call the Agents
page already uses; it was not re-run on the probe agent.
