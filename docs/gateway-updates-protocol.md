# Gateway updates: version check and update (protocol)

Mercury checks each machine's Hermes version when the machine connects and lets the person update it, with the gateway's own
`/api/hermes/update*` routes (the ones Hermes desktop uses for a remote). Read from Hermes source
(`hermes_cli/web_routers/actions.py`, `update_wait.py`) and Hermes desktop (`apps/desktop/src`); live-verified with GETs only.
Rules in `Mercury.Core/Updates/`, UI in `MachineVersionRow.razor` (Settings > Machines), the Hermes item of the Updates window (`UpdateSectionView.razor`, sharing `HermesUpdateFlow.razor`) and the machine mark in `ChatsPanel.razor`.

## Routes (all via `IRestClient`: this device `NativeHttpClient`, a remote `RemoteHttpClient`)

| Route | Used for | Hermes source |
|---|---|---|
| `GET /api/hermes/update/check[?force=true]` | version + behind? | `actions.py:581` (`_build_update_check_payload` :498) |
| `GET /api/hermes/update/active-work` | what would hold the update's pause | `actions.py:261`, `update_wait.collect_update_active_work` |
| `POST /api/hermes/update` | start (check, finalize, spawn; serialized) | `actions.py:311` |
| `GET /api/actions/hermes-update/status?lines=200&action_id=` | progress, wait state, receipt | `actions.py:715` (`get_action_status`) |
| `POST /api/hermes/update/cancel {action_id}` | cancel before files change | `actions.py:403` |
| `GET /api/hermes/update/receipt` | last run's full receipt + `summary` (404: none yet) | `actions.py:895` |
| `POST /api/hermes/update/channel {channel}` | `stable` / `canary` / `main`; answers a fresh forced check | `actions.py:597` |
| `GET /api/status` | `version` (public), fallback for a Hermes too old to have the routes | `web_routers/status.py:624` |

Auth: none of these are in `PUBLIC_API_PATHS` (`dashboard_auth/public_paths.py`), so they take the ordinary credential: a
remote's `X-Hermes-Session-Token`, this device's one-use ticket. Every update route takes the plain `native-http` grant
(`NativeHttpClient.Purpose`: only `/api/profiles` create/rename/delete need others); the ticket is minted for the default
profile home. A missing route answers 404 (FastAPI `{"detail":"Not Found"}`).

## Answers

`check`: `install_method` (`git|docker|nix|apt|desktop-app|managed-runtime|unknown`), `current_version` (`get_version_info().derived_version`:
`1.0.4` or `1.0.4+<distance>.g<sha>`), `behind` (`0` current, `-1` behind by an unknown count, `null` the check could not run),
`update_available`, `can_apply` (git installs only), `channel_selectable`, `channel`, `branch`, `source_version` (the release an
update installs, only when the check ran), `rollback_to` (build newer than the channel's release), `held`, `commits[]`,
`update_command` (`""` = no command exists, the outer launcher owns updates), `message`.

`active-work`: `{active_work:[{kind: chat|managed|session|cron|delegation|process, title, profile, session_id, waiting_for_user, …}], count}`.
It covers every profile on that gateway (a cron job marked restart-safe is left out).

`POST /api/hermes/update`: `{ok:true, pid, name, action_id}`; `already_running:true` + the running `action_id` when one runs; `{escalate:true, force:true, action_id}` stops a
waiting update's pause (`actions.py:326`, answers `{ok, already_running, forced, action_id}`; 409 `No running update to force-stop` / `Update is no longer waiting for active work`);
`{ok:false, error, message, update_command}` when refused (commit build, managed externally, docker/nix/apt: nothing started);
409 for a stale `action_id`.

`status` while it runs: `running`, `exit_code`, `action_id`, `lines[]` (the updater's log tail), `waiting_for_idle`, `can_cancel`,
`cancelling`, `cancelled`, `wait_remaining_s`, `active_work[]`, `receipt` (summary). After the gateway restarts the route answers again
with the durable result: `exit_code`, the marker line `=== hermes-update completed <action_id> ===`, or `receipt` (`outcome`
`running|success|partial|failed|refused`, `started_at`, `finished_at`, `action_id`, `post_version`, `followups[]`, `user_action`).

`receipt` route: `{receipt, summary}`. The full `receipt` has `steps[{name, ok, detail}]`, `post_update.version`, `outcome`, `started_at`, `finished_at`, `action_id`; the `summary` is the compact form (also on `status.receipt`) without steps.
A run can end `exit_code: 0` with outcome `partial`: committed and restarted, but a step was not ok (e.g. `local_changes_stash`, detail `parked: <ref> (<why>)`, an untracked file set aside).

The updater's log announces the gateway drain before the restart: `→ default: draining (up to 1885s)...` (`hermes_cli/gateway_supervised_restart.py:88`); the gateway is away for as long as the drain takes, then restarts the gateway and dashboard.

`cancel`: `{ok, cancelled, pending_exit}`; 409 `no longer be cancelled safely` once files are being changed, 409 `No running update`.

## What Mercury does

1. **When**: on launch and whenever a machine (re)connects. `ChatsService` builds a new `HermesUpdateClient` for each connection;
   `MachineUpdate.Observe()` (called on `ChatsService.Changed`) checks once per new client. No timer, nothing while an update runs
   (the restart is the reconnect); the update re-reads the version itself when it ends.
2. **Version state** (`MachineVersionStatus.From`, after Hermes desktop's `machineVersionFrom`): `Idle → Checking → UpToDate | Available | Failed | TooOld | Manual`.
   Behind = `update_available` or `behind > 0`, and `can_apply`, and the check ran, and not `rollback_to`/`held`. `can_apply: false` = `Manual`
   (version + the gateway's message and command, no Update button). `behind: null` with `can_apply` = `Failed` ("couldn’t reach the update source").
   A thrown check is `Failed` (its reason) except a 404/405, which is `TooOld`.
3. **Too old** (`HermesRequirement`): the update routes missing (404), or `current_version` below the minimum for a feature.
   The one feature so far is `updating from Mercury`, minimum `1.0.0`: the wait/cancel routes (`active-work`, `cancel`, the status wait fields)
   first shipped in v1.0.0 (Hermes commit "expose structured backend update active-work wait, cancel, and force endpoints", first in tag v1.0.0).
   The date-numbered releases before it (`2026.8.27`) count as older than every 1.x. A version that names no release (tagless checkout) is not judged.
   Text: `Hermes on <machine> is too old for <feature>; update to ≥ <version>`, on the machine's row and as the dot's tooltip. Too old offers no
   Update button; the row shows the command to run on that machine.
4. **Mark, line and window**: one mark at the end of the machine header in the chats panel (`Mercury.Core/Updates/UpdatesModel.cs`): a blue up arrow =
   update available (tooltip `Hermes update available: <current> → <latest>`, or `→ N newer commits` when the gateway names no release), a spinner = updating or waiting (tooltip:
   `Updating Hermes…`, `Hermes restarting to load the update…`, or Hermes desktop's `Update waiting on 3 active tasks`), a circled ! = needs you (red: too old, a failed update, or an update that still owes steps);
   click opens the Updates window at that machine. The header no longer carries state text for an update (Connecting…/Offline stay), and the panel's Updates row counts the machines. The window's Hermes item
   shows the move (`Hermes v0.11.2 → v0.12.0`), the channel and commits behind, and **Update Hermes** (the item is the confirm: `MachineUpdate.UpdateAsync`); while it runs it draws the wait (each unit,
   countdown, **Update now** with its own force confirm, **Cancel update**), the progress, and the result with its owed steps, all from `HermesUpdateFlow.razor`, the same flow Settings > Machines draws.
5. **Update** (`MachineUpdate.ConfirmAsync`), after the inline confirm card ("Update <machine>?"):
   1. **Start at once**: `POST /api/hermes/update`. Mercury never waits for `active-work` to reach zero itself (a gateway serving always-busy agents never does: the update then
      never started and left no trace). Hermes's own update waits for idle. `ok:false` shows the gateway's message and, when it has one, the command to run by hand. `already_running` follows the running one.
   2. `Updating`: poll `status` with the `action_id` every 1.5 s (6 min; the clock restarts while `waiting_for_idle`). The last log line is the progress. While `waiting_for_idle` the row shows
      `Waiting for N running tasks…`, `Waiting window: 2m left` (`formatWaitDuration`), Hermes's `Live work is never interrupted…`, each unit of `active_work` (title, else its kind: Active chat / Scheduled task / Subagent /
      Background command / Active task; `Needs your answer` when `waiting_for_user`), and two buttons: **Update now** (asks `Stop active work and update now?` / `This interrupts N running tasks…` with
      `Keep waiting` / `Stop & update now`, then `POST /api/hermes/update {escalate:true, force:true, action_id}`; `Stopping active work…` until the wait ends; a 409 means it stopped waiting by itself) and
      **Cancel update** (`POST …/cancel {action_id}`, while `can_cancel`; 409 shows "already started applying and can no longer be cancelled" and the update carries on). The machine menu has the same two rows
      (`Update now (stop waiting)`, `Cancel update`; the first opens Settings at the confirm card).
   3. `Reconnecting`: when `status` stops answering (the gateway restarts), `Hermes restarting to load the update…`, not an error. Window: 4 min, or, once the log announced `draining (up to Ns)`,
      N s + 1 min (the action window grows the same way while the status still answers). `GatewayService.KeepConnected` brings the socket back by itself.
   4. Result, in order: cancelled (`cancelled`, `cancelling` seen, or our press) → `Cancelled`; `exit_code == 0`, or the completed marker, or a finished `success` receipt of THIS
      `action_id` → `Done` (`Updated to v<post_version>`; this run's `followups`/`user_action` as owed steps). **`exit_code == 0` with outcome `partial`** is `Done` too, reading
      `Updated to v<post_version>, with warnings` plus the receipt's steps that were not ok as sentences (`A local change was set aside: <why>, stash <ref>.`; Mercury reads the full receipt for them);
      a non-zero exit or this run's `partial`/`failed`/`refused` receipt without an exit code → `Failed` (`Hermes update failed.` + owed steps); another `action_id` answering → `Failed`.
      A receipt of another run proves nothing. After any end the version is read again (`check?force=true`).
   5. **Giving up is not failing.** When the follow's window ends with the machine unreachable (a remote that drained for 12 min), Mercury reads `GET …/receipt` and a forced `check` before it says anything:
      this run's finished receipt (its `action_id`, or none on it and `started_at` after ours) → `success` = done, `partial` with a `post_update.version` different from the one before = done with warnings,
      `failed`/`refused`/`partial` without a new version = `Failed` with the receipt's steps; no receipt but a `check` that is current on a different version than before = done. Only when none of that is readable does it
      show `Hermes didn’t come back online. The update may not have completed — check the machine.` (`Unconfirmed`, with "Mercury will check the result once the machine is back"). That state is re-resolved the same way
      on the next `check` (a (re)connect, the machine menu's `Check for updates`) and cleared when the receipt or the version shows the update happened; Dismiss drops it for good. A refused start or a non-zero exit is never overturned.
   6. **Log**: `update.log` beside `chat-trace.log` (`Mercury.Core/Updates/UpdateLog.cs`; one line per `confirm from=<version>`, `start ok=… action=…`, `flow <phase>` (`Updating waiting count=3 kinds=chat,delegation`, `Failed unconfirmed reason=…`,
      `Done version=… warnings`), `drain up_to=…s`, `ended exit=… outcome=…`, `gave_up`, `resolve receipt=… proves=…`, `receipt outcome=… steps_not_ok=<names>`, `escalate …`, `cancel …`; machine id, counts and kinds only: no unit titles,
      no step details, no tokens). Headless runs write nothing.
6. **Channel** (`channel_selectable` only): Stable releases / Canary / Every commit as Hermes desktop's `update-channel-row.tsx`; choosing Stable first asks
   ("Switch to stable releases?").

## This device

Hermes desktop updates "this device" with the desktop app (a bundled runtime or its own `hermes update` hand-off); Mercury isn't that app, so this Mac's
gateway is updated through the same routes as a remote, as the gateway itself allows: `can_apply` and `POST /api/hermes/update` refuse (and give the
reason/command) for a commit build, a managed container or a package install. Caveat: this gateway serves every agent on this Mac, so an update waits for
all of their running work (the count includes other agents' chats, subagents and background commands, not only Mercury's) and then restarts it.

## Copied from Hermes desktop

`apps/desktop/src/app/settings/machine-version-copy.ts` (`Checking version…`, `Version unknown`, `Up to date`, `Update available`, `Update available (v1 → v2)`, `Update`,
`Updating…`, `Update <machine>?`, confirm text), `machine-version.tsx` (badge/line rules), `store/machine-versions.ts` (`machineVersionFrom`: what counts as behind),
`i18n/en_update_wait.ts` (waiting/cancel wording), `i18n/en.ts` `updates.applyStatus` (restarting, failed, no return, owed steps), `i18n/en_update_channel.ts` and
`app/settings/update-channel-row.tsx` (channels), `store/updates.ts` `followBackendUpdate` / `receiptProvesOutcome` (the follow loop and receipt rules).
Also copied: `app/backend-update-wait-panel.tsx` (unit titles / kind labels), `store/backend-update-wait.ts` (`formatWaitDuration`, `pillHint`, `pillTooltip`), `store/updates.ts` `forceBackendUpdate` (escalate body) and `i18n/en_update_wait.ts` (`forceConfirm*`, `keepWaiting`, `forcing`, `waitingCountdown`), `store/updates.ts` `owedMessage`.

Not copied: Update all, the preflight list before starting (Mercury starts at once, as Hermes desktop does), Hermes Cloud rules, the About overlay's changelog.

## Verified and not

Verified live (GET only): `check`, `active-work`, `status`, `receipt` and `/api/status` on this Mac (`LiveUpdateTests`, `MERCURY_LIVE_GATEWAY=1`).
Verified with fakes: the whole flow (`UpdateFlowTests`, `UpdateWaitAndReceiptTests`: a never-idle gateway, a 12-minute drain with a `partial` receipt, a follow that gave up, escalate/keep waiting). Never run against a real gateway: `POST /api/hermes/update`, `…/cancel`, `…/channel`; remote
machines' answers; the real shapes of `status` during a restart (taken from the source and Hermes desktop's handling); the receipt's `steps[]` shape (from `update_receipt.py`, a made-up fixture in tests).
