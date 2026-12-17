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
