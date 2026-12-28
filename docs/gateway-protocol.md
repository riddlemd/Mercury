# Talking to the Hermes gateway

Read from the Hermes source (`tui_gateway/ws.py`, `hermes_cli/gateway_client.py`,
`apps/desktop/electron/local-gateway.ts`, `apps/shared/src/json-rpc-channel.ts`) and the generated
contract `apps/shared/src/gateway-contract.openrpc.json`. Code: `src/Mercury.Core/Gateway/`.

## Local (this machine)

1. `hermes [--profile <name>] gateway ensure --json` starts the gateway owner if none runs and answers
   `{state, reason_code, detail, endpoint}`. `endpoint` = `api_origin` (loopback), `instance_id`,
   `profile_id`, `control_home`, `runtime_protocol` (1), `capabilities` (must hold `session-authority-v1`).
   Attachable: `state == "ready"`, or `draining` with `reason_code == "restart_wait"`.
   It costs a Python start (seconds), so Mercury caches the endpoint and runs ensure again only when the
   cached owner refuses (`EndpointCache`).
2. Mint a one-use ticket on the owner's private control socket: `<control_home or profile_id>/gateway.sock`,
   or the path in `gateway.sock.path` (`.../hermes-gw-<sha256(home)[:16]>/control.sock`). Send one line
   `{"protocol":1,"id":1,"verb":"session-ticket","params":{"profile_id","instance_id","purpose":"interactive","scope":"host"}}`;
   the answer line is `{"ok":true,"protocol":1,"id":1,"result":{"ticket","instance_id","profile_id"}}`.
   Accept it only if `instance_id` and `profile_id` match what was asked. Windows mints over a named pipe
   (not implemented yet).
3. Open `ws://<api_origin>/api/ws` with the subprotocols `hermes-gateway-v1` and `hermes-gateway-ticket.<ticket>`.
   The server echoes only `hermes-gateway-v1`; anything else is a version mismatch.

## Remote (`hermes serve` elsewhere)

Token mode: `ws(s)://<host>/<base>/api/ws?token=<session token>`; REST sends `X-Hermes-Session-Token`.
OAuth-gated servers (`/api/status` → `auth_required`, `auth_flows: ["cookie"]`) use a single-use
`?ticket=` from `POST /api/auth/ws-ticket` (not implemented yet).

## On the socket

- JSON-RPC 2.0, one frame per line (split a message on `\n`).
- First frame: `{"method":"event","params":{"type":"gateway.ready","payload":{heartbeat, replay_epoch, skin, ...}}}`.
- Then `client.capabilities {"server_requests": true}`. Without it the gateway treats a WebSocket client
  as predating server requests and fails every approval/clarify at once. Then
  `client.capabilities {"client": {"name","version","kind":"desktop"}}` (attribution; older gateways refuse it).
- Notifications: `method == "event"`, `params = {type, session_id?, payload}`.
- Server-to-client requests: a frame with both `id` and `method` (other than `event`). Answer with a result
  or `-32601`.
- Heartbeat, when `gateway.ready.heartbeat` is true: `gateway.ping` every 15 s; any frame counts as alive;
  45 s of silence means drop and redial. The socket reader answers it as `{"ok": true}` (the contract's
  `PingResult.pong` is not what arrives).
- Errors: `{"code", "message": <reason>, "data": {"reason", "fields"}}`; `invalid_params` names the fields.

## Method surface

The owner serves the **canonical** methods (`x-canonical-methods`, 62 of them), not the whole legacy list
(`methods`, 271). For example, `session.close` is legacy; the canonical close is
`session.detach {session_id, subscription_id, end_reason}`. `session.list` there lists **live** sessions
(`scope: "live"`); stored history comes from the REST API. `session.create` refuses `close_on_disconnect`
for this client.

### Idle context estimate (`session.context_breakdown`)

- Owner dispatch: `gateway/session_tui_ops.py` → `gateway/session_tui_reads.py context_breakdown`. Params
  `{session_id}`. A read-only chars/4 estimate of the session's prompt, tools and transcript: no model call, no cache
  impact. Answer: `{categories[], context_used, context_max, context_percent, context_estimated, estimated_total}`.
- The reference client (`app/shell/hooks/use-context-breakdown.ts`, `use-statusbar-items.tsx`) fetches it whenever the
  footer gauge shows and no turn runs: on opening a chat, after each turn, after a compaction (or reclaim). The
  breakdown's figures replace the gauge's while idle, marked `~` when `context_estimated`; an agentless breakdown
  (`context_max: 0` with categories) leaves the chat's own reading; a zeroed one (no max, no categories) or a failure
  is retried after 1, 4 and 12 s, then the estimate is dropped. A breakdown measured before a compaction is never shown.
- Live: a resumed chat that has not spoken in this gateway process answers its estimate (a headless capture of a
  finished chat showed `~34%`, `~339.3k/1M`); a brand-new hidden session with no prompt yet answered a zeroed breakdown,
  so nothing shows until its first turn reports usage (the reference client shows nothing there either).
- Mercury: `ChatSession.RefreshContextEstimateAsync` + `SessionMeter.WithEstimate`; `ChatSession.Meter` lays the
  estimate over the context figures while no turn runs.

## Gateway health (the ⚠ on a machine's header)

Code: `src/Mercury.Core/Gateway/Health/` (facts, rules, wording), `GatewayHealthService` (reads each connected machine when it connects and
every 2 minutes, GETs only) and `MachineHealthMark.razor` (the mark and its popover, the same `ProblemPopover` as an agent's problem mark).

What is read, and where Hermes produces it:

| Fact | Route / file | Hermes source |
|---|---|---|
| gateway running, exit reason, each platform's `state` / `error_code` / `error_message` / `needs_attention`, `gateway_busy`, `active_agents` | `GET /api/status` | `hermes_cli/web_routers/status.py` `get_status` |
| service supervisor: the default profile's installed service (`services[].kind`: launchd, systemd, windows, s6) | `GET /api/gateway/migrate/plan` | `hermes_cli/gateway_migrate.py` `_installed_services`, `build_migration_plan` |
| the sessions-only stand-in | `gateway.pid` in the Hermes home, `argv` contains `--sessions-only` (file API) | `gateway/run_sessions_only.py` `running_gateway_is_sessions_only` |
| job scheduler heartbeat | `GET /api/cron/jobs` (all profiles), each job's `scheduler_heartbeat_age_s` | `hermes_cli/web_server_cron.py` `_annotate_cron_job` |

No route reports the running gateway's own supervisor or `sessions_only`: `launch_supervisor` and `sessions_only` are answered only by the
gateway's local control socket (`gateway/control_socket.py` `build_identify_payload`). "A service is installed" stands in for the first
(`hermes gateway restart` restarts through an installed service, `hermes_cli/gateway.py` `_cmd_restart`), the pid record's argv for the second.
A route that fails leaves its fact unknown: an unknown supervisor never warns and never allows a restart.

Rules (`GatewayHealthRules`), worst first:

1. **Red** the gateway is the sessions-only stand-in, or isn't running while platforms or enabled jobs are configured.
2. **Red / amber** a platform is `fatal`, `disconnected`, `paused`, or `retrying` with an error (`parked` at start-up is `fatal`). Red when no platform is
   connected, else amber. Named in plain words; the API server's failure says Collab Groups can't link.
3. **Red** the job scheduler stopped: the stalest profile with enabled repeating jobs has a heartbeat older than max(5 min, 3 × its shortest interval).
   A cron-expression job counts as hourly; a one-time job doesn't count.
4. **Amber** no service supervisor ("won't come back by itself after a restart", `hermes gateway install`). "Remind me later" hides it 24 h
   (`ShellLayout.SnoozedGatewayWarnings`); Mercury still won't restart that gateway.
5. **Amber** a Mercury plugin update is installed and its gateway restart is still owed (`docs/mercury-plugin.md`).

A stand-in or stopped gateway explains its own missing platforms and scheduler, so those aren't listed again. The popover's **Restart gateway**
(only with a service) is the plugin update's `SafeGatewayRestart`: it waits for running chats, then for a gateway with a new
`gateway_pid` (else it shows the machine's start command, see `docs/mercury-plugin.md`). The warning clears on the next read after the
condition does.
