# Peer links (`hermes peer`) and the dashboard routes that set them

How a bot on one machine reaches a bot on another with `message_agent`, what a link needs on each side, and which
existing dashboard routes Mercury uses to read and write it. Read from Hermes source (`hermes-agent`, Dec 2026); file:line
cites are into that tree. No Hermes patch is involved.

## 1. Who reads `bot_peers` and the peer key

A `message_agent` target `<peer>/<agent>` (or a bare registered peer name) takes the peer route:

- `tools/message_agent_tool.py:171-174`: `root = _hermes_root(home)`, `peers = _peers(root)`. `_hermes_root` strips a
  `profiles/<name>` suffix (`bots/roster_probe.py:66-68`, `hermes_constants.py:145-148`), so for ANY profile bot the list
  of peer names comes from the **machine root** `config.yaml` (`bots/roster_probe.py:224-233`, read straight from
  `root / "config.yaml"` on every call: no cache, no restart).
- `bots/dm_delivery.py:140-145`: a target whose peer isn't in that list is refused ("No registered peer named …").
- `bots/dm_delivery.py:163-173`: delivery runs `hermes -p <_profile_name(root)> peer dm <peer>/<agent>`. `root` has no
  `profiles/` parent, so `_profile_name(root)` is `default` (`bots/roster_probe.py:71-72`, `hermes_constants.py:151-155`).
  The comment says why: the CLI must read the same registry the roster read.
- `hermes_cli/main.py:433-500`: `-p default` sets `HERMES_HOME` to the root; `main.py:547-552` loads that home's `.env`
  (overriding inherited values). In the CLI, `_load_peers()` is `load_config()["bot_peers"]` (`hermes_cli/subcommands/peer.py:45-50`)
  and the key is `get_secret("HERMES_PEER_<NAME>_KEY")` with an `os.environ` fallback (`peer.py:41-42`, `61-71`).

**Answer (1a):** for every bot on a machine, default or named profile, the link is the ROOT profile's
`config.yaml` → `bot_peers.<name>` and the ROOT `.env` → `HERMES_PEER_<NAME>_KEY` (`<NAME>` = name upper-cased, `-` → `_`).
Per-profile copies of either are never read on this path. Both are read fresh per delivery (a new process each time), so
**the sending gateway needs no restart**.

Peer names: `^[a-z0-9][a-z0-9_-]{0,63}$` (`peer.py:26`, `dm_delivery.py:51`). Mercury uses the peer part of the members'
`reach` (`laptop/scribe` → `laptop`), else the machine label lower-cased.

## 2. What the link points at

### The remote's api_server (chosen)

`hermes peer` speaks to `bot_peers.<name>.url` with `Authorization: Bearer <HERMES_PEER_<NAME>_KEY>`
(`peer.py:74-84`). A target with a profile goes to `<url>/p/<profile>/…` (`peer.py:108-113`); `<peer>/hermes` is first
checked with `GET <base>/health` (`peer.py:134-155`). A DM is `GET <base>/api/sessions?title=Bot Chat&include_hidden=1`
then `POST <base>/api/sessions/<id>/chat` (`peer.py:158-174`, `409-415`).

The far end is the gateway's `api_server` platform:

- Binds `127.0.0.1:8642` by default (`gateway/platforms/api_server.py:171-186`): `DEFAULT_HOST = "127.0.0.1"`,
  `listen_address()` takes `platforms.api_server.extra.host|port` from config.yaml, else `API_SERVER_HOST` /
  `API_SERVER_PORT` from the env. **Loopback by default: another machine can't reach it.**
- Starts only with a usable `API_SERVER_KEY` (≥16 chars, not a placeholder): `gateway/config_env.py:121-129` enables the
  platform from the env key and copies `API_SERVER_HOST`/`PORT`; `api_server.py:3786-3815` refuses to start without one.
  The key is read once when the adapter is built (`api_server.py:1027`): **a new root key, host or port needs a gateway
  restart.**
- Listener settings `API_SERVER_ENABLED/HOST/PORT/CORS_ORIGINS` are process-global; `API_SERVER_KEY` is a per-profile
  credential (`hermes_cli/profile_env.py:40-45`).
- A `/p/<profile>/` request is checked against **that profile's own** `API_SERVER_KEY` (`api_server.py:1359-1399`,
  `_expected_api_key` / `_check_auth`: "named profiles fail closed rather than inherit the owner's key"). The profile scope
  is entered per request (`api_server.py:1471-1489`, `1499-1512`), so a profile key written to its `.env` is seen without a
  restart (by reading; not verified live). A prefix naming no served profile is a 404 `{"code":"profile_unknown"}`
  (`gateway/platforms/api_server_profile_prefix.py:56-83`).
- `GET /health` needs no key (`api_server.py:2213-2215`; `/health/detailed` does).

Since the sender holds ONE key per peer, every member profile on the target that is addressed `<peer>/<profile>` must hold
the same `API_SERVER_KEY` as the target's root (or the root alone serves `<peer>/default`).

### The dashboard's `/api/peer/…` route with a peer pass (not usable here)

`hermes_cli/web_routers/peer.py:1-12, 43-61, 278-361`: forwards a fixed table of api_server paths to the local api_server
with its key, for a bearer that is a **peer pass**. `hermes_cli/dashboard_auth/peer_pass.py:27-42, 61-80`: the pass is
verified by a dashboard-auth provider with `supports_peer_pass`; with none registered the route answers 404. The only such
provider is Nous Portal (`plugins/dashboard_auth/nous/__init__.py:57, 152-160`): the pass is a Portal-minted RS256 JWT for
that agent instance, living as long as its `exp` (Portal's access-token lifetime), not mintable by Hermes or Mercury.
`hermes peer` could in principle carry one (it sends any string as the bearer to `<url>/…`), but it would need refreshing
in `.env` before every expiry. Self-hosted machines on a tailnet with session-token dashboards have no pass provider, so
**this path does not exist for them**.

**Answer (1b) — chosen mechanism:** `bot_peers.<name>.url = http://<target address>:<api port>` (the target's api_server,
no `/api/peer`), key = the target's root `API_SERVER_KEY`. One-time settings on each target:

| On the target | Why | How (existing route) | Restart |
|---|---|---|---|
| `API_SERVER_KEY` in the root `.env` (if missing: Mercury generates 32 random bytes, hex) | the api_server won't start without it | `PUT /api/env` | yes |
| `API_SERVER_HOST=<bind>` in the root `.env` (when unset or loopback): the target's tailnet address (default) or `0.0.0.0` | default bind is loopback | `PUT /api/env` | yes |
| each member profile's `API_SERVER_KEY` = the root's (when that profile has none) | `/p/<profile>/` checks the profile's own key | `PUT /api/env?profile=<p>` | no |
| restart the gateway | picks up the root key and bind | `POST /api/gateway/restart` (`hermes_cli/web_routers/actions.py:174-180`, `hermes gateway restart --interrupt`: running turns are interrupted) | — |

**Bind mode** (Settings › Collab Groups › Peer links): *Tailscale only* (default) writes the machine's own tailnet
address, which is the host of its URL in Mercury's machine registry when that is in 100.64.0.0/10 (a hostname is
resolved to a tailnet address); if it isn't one, the machine is *blocked* with the reason and nothing is written for it.
*All networks* writes `0.0.0.0`. The step carries the value (`PeerStep.Value`). *Restart automatically* off leaves a
box in the confirm to leave the restart out (the change then applies at the gateway's next restart).

An `API_SERVER_HOST` that names a specific address (a tailnet IP) is kept: Mercury uses that address in the peer URL.
`0.0.0.0` listens on every interface; the strong key is the only gate, as Hermes requires for any bind.

The target's address: its `API_SERVER_HOST` when that is a specific address; else the host of Mercury's own connection URL
for that machine (a remote) or this Mac's tailnet IPv4 (100.64.0.0/10) for This device. Port: `API_SERVER_PORT`, else
`platforms.api_server.extra.port`, else 8642.

## 3. The dashboard routes and their auth

| Route | Use | Notes |
|---|---|---|
| `GET /api/config?profile=default` | `bot_peers`, `platforms.api_server.extra.port` | `hermes_cli/web_routers/config_env.py:82-92`; returns `load_config()` minus `_`-keys, so `bot_peers` is there. |
| `PUT /api/config` `{config:{bot_peers:{<name>:{url,note}}}, profile:"default"}` | add / repoint a peer | `config_env.py:177-222`: deep-merges the body over the file. `unset` admits only `personalities` entries (`hermes_cli/web_models.py:14-33`), so it **can't remove** a peer. 409 on a package-managed config. |
| `GET` / `PUT /api/config/raw` | remove a peer (unlink) | `hermes_cli/web_routers/analytics.py:33-76`: whole-file text; PUT parses it and saves it as the whole document. 409 when the config backend has no file. |
| `GET /api/env?profile=<p>` | which keys are set | `config_env.py:325-391`: per key `is_set` plus a `redacted_value` preview. Mercury reads `is_set` only and never keeps the preview. |
| `PUT /api/env` `{key,value,profile}` | write a key | `config_env.py:394-416` → `save_provider_env_credential` (`hermes_cli/credential_lifecycle.py:166-192`): writes `.env`; on rotation also rewrites config.yaml copies of the old value. |
| `DELETE /api/env` `{key,profile}` | drop a peer key | `config_env.py:1289-1304`; 404 when absent. |
| `POST /api/env/reveal` `{key,profile}` | read a value (the target's key; its host/port) | `config_env.py:1307-1331`: `_require_token` + **5 reveals per 30 s per dashboard**, audited. |
| `POST /api/gateway/restart` | apply root key / bind | `actions.py:174-180`. |

Auth: `_require_token` (`hermes_cli/web_server.py:340-365`) passes a verified native principal (local) or a session.
- **This device:** `NativeHttpClient` mints a one-use `native-http` ticket per request for the profile home the route
  names (`src/Mercury.Core/Gateway/NativeHttpClient.cs:74-85`); Hermes redeems `native-http` for every route except
  profile create/rename/delete (`hermes_cli/dashboard_auth/native_http.py:165-182`) and checks the `?profile=` against the
  ticket's home (`_check_profile_scope`). All routes above, reveal included, are covered: send `?profile=<p>` with that
  profile's home.
- **Remotes:** `RemoteHttpClient` sends `X-Hermes-Session-Token`; the gated middleware turns it into a session
  (`hermes_cli/dashboard_auth/middleware.py:355-361`), which satisfies `_require_token`; loopback-gate dashboards accept
  it directly (`web_server.py:307-320`). Profile in `?profile=`.

**Restarts (1c):** the sender: none (§1). The target: a new root `API_SERVER_KEY`, `API_SERVER_HOST` or port needs a
gateway restart; a member profile's key does not (per-request scope).

## 4. Mercury's flow

`src/Mercury.Core/Peers/`:

- `PeerStateReader` reads each group machine through `IPeerMachineApi` (`DashboardPeerApi` over the machine's
  `IRestClient`): `bot_peers` from `GET /api/config`, `is_set` for `HERMES_PEER_*_KEY`, `API_SERVER_KEY`, `API_SERVER_HOST`
  in the root `.env` and `API_SERVER_KEY` in each member profile's `.env`, the non-secret `API_SERVER_HOST`/`PORT`
  values by reveal (only when set), and `GET <address>/health` (no key).
- `PeerPlanner` (pure) turns that into one status per direction (Linked, Missing, Wrong URL, Key missing, Key rejected,
  Not ready, Offline) with plain reasons, and the ordered writes that link every pair both ways.
- `PeerLinkExecutor` applies the plan step by step with progress: reveals (or generates) each target's key once, keeps it
  in memory only, writes, restarts where needed (waits for `/health`), then re-reads every machine and re-plans to verify.
  A reveal answered 429 waits and retries. Unlink edits `bot_peers` out of the raw config text (`PeerConfigText`) and
  deletes the key. Test reads the sender's stored key and does `hermes peer`'s own read, `GET <url>/p/<profile>/api/sessions?title=Bot Chat&include_hidden=1&limit=1`,
  from this Mac: 200 = works, 401 = key rejected, 404 `profile_unknown` = not served. It never sends a message.

Secrets: values exist only inside one executor run or test; records holding one override `ToString()`; nothing is logged
but step names, machines and outcomes.
