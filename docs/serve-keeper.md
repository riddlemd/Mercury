# The serve keeper

Mercury reaches a machine through `hermes serve` (the dashboard REST API plus the `tui_gateway` WebSocket). Hermes supervises the
gateway (launchd `ai.hermes.gateway` on macOS, a systemd unit on Linux, a scheduled task on Windows) but nothing supervises serve:
`hermes serve --status`/`--stop` and `hermes update` find it by scanning the process table, and there is no service or PID file for it
(`hermes_cli/subcommands/dashboard.py:61-63`). After a reboot or a crash, serve stays down and Mercury shows the machine offline until
someone starts it by hand.

The Mercury plugin fixes that from inside the gateway, which does come back: when Settings › Machines › **Keep Mercury's connection
running** is on for a machine, the plugin keeps exactly one `hermes serve` running there with the address Mercury dials. No helper app, no
extra install: it ships in the plugin (`plugins/mercury/serve_keeper.py`, plugin 0.7.0; move detection 0.7.4).

## How it works

- **Where it runs.** `register()` starts one background thread, and only in the gateway process (`… gateway run` in its argv). `hermes
  serve`, CLI chats and tests load plugins too; they never start it. The thread never blocks the gateway's start or its turns, and a
  failing pass is logged and retried.
- **Idle unless asked.** While `mercury/serve.json` is absent or `enabled` is false it only looks at that file's stamp every 15 s. Mercury
  switching it on takes effect within seconds, with no gateway restart (once the gateway runs plugin 0.7.0).
- **One keeper per machine.** The multiplexed gateway loads the plugin once per profile, and a machine may run more than one gateway
  process. The keeper acts only while it holds `mercury/serve-keeper.lock` (flock / msvcrt, owned by the open file, so a second copy in
  the same process is refused too).
- **A serve it didn't start.** Each time it would start serve it first lists running backends the way Hermes itself does (`hermes_cli/dashboard_procs.py`
  `_scan_dashboard_processes` + `_parse_dashboard_runtime`: the process table plus Hermes's spawn ledger, the path `--status`, `--stop` and
  `hermes update` use; the plugin's own `ps`/PowerShell matcher only when those can't load). Any serve or dashboard it didn't start (a
  launchd job, a person) is recorded as `external` and left alone: Hermes allows one serve per user per machine
  (`gateway/host_rendezvous.py:1-16`), and a second one would only attach to it (exit 0) or be refused (exit 78,
  `hermes_cli/main_dashboard.py:1068-1139`). Desktop's `--port 0` backends never own the machine and are ignored. When the external serve
  goes away, the keeper waits 30 s (a launchd KeepAlive job may bring it back) and then starts its own.
- **Starting serve.** `hermes -p default serve --host <host> --port <port> --skip-build`, built with Hermes's public
  `hermes_cli.chat_launch.hermes_command` (the launcher this install runs; `python -m hermes_cli.main` only if that can't load).
  `-p default` pins the machine-level server (one serve multiplexes every profile; a named-profile launch re-execs into it,
  `hermes_cli/main_dashboard.py:1179-1249`). Output goes to `logs/mercury-serve.log` in the root home. It is started detached:
  its own session on macOS and Linux, and on Windows a new process group with a hidden console outside the gateway's job object (retried
  inside the job when Task Scheduler refuses breakaway), the same flags Hermes uses (`hermes_cli/_subprocess_compat.py:193-224, 326-343`).
- **Its environment.** The gateway's own markers are removed before serve sees them (`HERMES_SUPERVISED_CHILD`, `XPC_SERVICE_NAME`,
  `INVOCATION_ID`, `NOTIFY_SOCKET` and the rest of `hermes_cli/gateway_runtime_start.py` `SUPERVISOR_MARKER_ENV`, plus profile pins and
  Desktop stamps), so serve never believes launchd or systemd started it. `HERMES_HOME` is the root home.
- **The token.** Serve reads `HERMES_DASHBOARD_SESSION_TOKEN=file:<path>` itself (`hermes_cli/web_server_session_token.py:16-38`, the form
  Hermes's Nix module uses), and a provisioned token is what lets serve listen on a network address (`hermes_cli/config_defaults.py:1008`,
  `session_token_auth`). So the keeper hands serve the token file's **path**. It never reads, logs or stores the token; it only checks that
  the file exists, is a regular file and is not empty, and makes it owner-only (0600) on macOS and Linux when others could read it.
- **Waiting for the address.** With `wait_for_address` it starts serve only once `host` is an address of this machine (a socket can bind
  it; a name must resolve to one), checking every 5 s for up to 10 min, then gives up. This covers a VPN address that appears after login.
- **Watching it.** Serve's exit is noticed within 5 s and it is started again after 5 s, doubling to 5 min. An exit within 60 s of its
  start counts as a quick failure; after 6 in a row the keeper gives up. A longer run resets the count.
- **Giving up** stops the keeper until the settings change (Mercury rewrites `serve.json` when the switch is turned off and on) or the
  gateway starts again. A broken `serve.json`, a missing or empty token file and an address that never appears also give up at once, with the
  reason.
- **Serve it ran before.** A serve on the keeper's own host and port that the keeper started earlier (this run, or per the status file
  of the gateway's last run) is adopted and watched, not duplicated: `hermes update` stops serves and starts them again by their argv, and a
  gateway restart on macOS leaves the detached serve running.
- **Switching off** sets `enabled` false. The keeper stops restarting serve and leaves the running one up: stopping it would cut the
  connection Mercury uses to switch it back on.
- **After a move to the gateway's Webapp** (plugin 0.7.4) the keeper starts no serve; see the section below.

### Each case

| Case | What the keeper does |
|---|---|
| `serve.json` absent, or `enabled: false` | Nothing (a stamp check every 15 s). |
| A serve it didn't start runs | `external`: left alone; starts its own 30 s after that one is gone. |
| No serve runs | Starts one (after the address appears, when asked to wait): `managed`. |
| Its serve crashes | Logs the exit code, `restarting` after 5 s, 10 s, 20 s … 5 min. |
| 6 quick failures, the address never appears, no token file | `gave-up` with the reason; Mercury shows a warning. |
| Gateway restart, macOS | The detached serve keeps running; the new keeper adopts it. |
| Gateway restart, Linux | systemd stops every process of the unit (`KillMode=mixed`, `hermes_cli/gateway_systemd_unit_text.py:80`), serve included; the new keeper starts it again. |
| Gateway restart, Windows | Serve survives when the task's job allowed breakaway; otherwise it stops with the task and the new keeper starts it again. |
| `hermes update` | Update stops serve and starts it again by argv, detached, with the environment of the process that ran the update (`hermes_cli/dashboard_procs.py:771-829`, `hermes_cli/main_dashboard.py:508-557`); it then restarts the gateway, and the keeper adopts that serve (or starts one if none came back). |
| Reboot | The gateway's service starts at login/boot, the plugin loads, the keeper starts serve. |
| `hermes gateway migrate --backends` moved its port to the gateway's Webapp | `moved-to-webapp`: starts nothing, no restart, no give-up (plugin 0.7.4). |
| Such a move is running (apply or restore) | `moving-to-webapp`: waits, then carries on as usual if the move was rolled back or restored. |

An update started from Mercury runs through serve, and the update action keeps serve's environment (`hermes_cli/web_server_gateway.py:429`),
so the serve it starts again still carries the token file's path. An update a person runs in a terminal passes that terminal's environment
instead: the restarted serve then has a fresh token and Mercury is refused until it is restarted (switch the keeper off and on, or restart
the gateway).

## The settings file: `mercury/serve.json`

In the machine's root Hermes home (beside `agent-folders.json`), written by Mercury through the dashboard file API.

```json
{ "version": 1, "enabled": true, "host": "10.0.0.5", "port": 9119, "wait_for_address": true, "token_file": "mercury/serve.token" }
```

- `host`, `port`: what serve binds. Mercury takes them from the address it dials the machine at. Only a plain `http://host:port` address
  is serve itself; a machine reached over https, with a path, or through access-proxy headers has something in front of serve, and the row
  is not offered there.
- `wait_for_address`: true unless the host is loopback or the wildcard.
- `token_file` (optional): a path inside the Hermes home; the keeper refuses one outside it. Hermes keeps no persistent token file for
  serve (its `host-serve.token` is a copy of the running serve's token, rewritten each start), so Mercury writes
  `mercury/serve.token` with the token it dials the machine with, just before `serve.json`. Without a token file, serve keeps whatever
  sign-in the machine has configured.
- Never a raw token in this file.

## The status file: `mercury/serve-status.json`

Written by the keeper (atomically) when its state changes; Mercury reads it on its two-minute machine check and when Settings › Machines
opens.

```json
{ "version": 1, "state": "managed", "keeper_pid": 4242, "serve_pid": 5151, "host": "10.0.0.5", "port": 9119,
  "last_exit": null, "last_error": null, "next_try_in": null, "updated_at": "2026-12-31T10:00:00Z" }
```

`state`: `managed` (its serve, or one it adopted, runs), `restarting` (`next_try_in` seconds), `waiting` (for the address), `external`
(`serve_pid` is a serve it didn't start), `gave-up` (`last_error` says why), `off` (switched off while its serve runs), and from plugin 0.7.4
`moved-to-webapp` / `moving-to-webapp` with `note` saying which address the gateway's Webapp holds (`note` is null in every other state).
Every change also writes one line to `logs/mercury-serve.log` tagged `[mercury keeper]`: started, exited with code, restarting in, waiting,
external, adopted, gave up, moved. No token or token contents in either.

## After a move to the gateway's Webapp

Hermes deprecated `hermes serve` for hosting chats (Hermes 0bcab1caa6); the supported backend is the gateway's Webapp listener.
`hermes gateway migrate --backends` (or `POST /api/gateway/migrate/backends/apply`) stops the old serve or dashboard and has the Webapp
take over its address, so clients keep the same URL (`hermes_cli/web_routers/backend_migration.py`, `hermes_cli/gateway_migrate_backends_apply.py`).
A keeper left on would then start `hermes serve --port <old port>` on an address the gateway holds: serve attaches to the host owner or is
refused (exit 78, `hermes_cli/main_dashboard.py` `_attach_to_host_backend`), and the keeper used to count each as a quick failure until it
gave up. So from this step on:

- **The plugin (0.7.4)** reads Hermes's own record of the move, `backend_migration.json`, in the root home and in each `profiles/<name>`
  home (a named profile's move writes its own), before it would start serve. A record whose `old_address` (or `dial.old_port`) has the
  keeper's port and whose `state` is `done` means the Webapp holds the port: state `moved-to-webapp`, nothing started, any earlier give-up and
  failure count cleared, checked again every 15 s. A record in `running` (an apply stops the old serve, a restore starts it again) makes it
  wait (`moving-to-webapp`) so it never races Hermes; a `running` record older than an hour is a dead run Hermes rolls back on its next try
  and is ignored. `restored`, `rolled_back` or `failed` let the keeper carry on as before. Only the port is compared: Hermes runs one backend
  per machine, so with the Webapp on the port, serve on any address there would only attach or be refused. The keeper's own serve exiting
  because a move stopped it is logged and not restarted. This is a local signal Hermes writes for every move, so no exit-78 guess is needed.
- **Mercury** reads `GET /api/gateway/migrate/backends/status` on its two-minute machine check (cheap: the record plus the log tail; a
  Hermes without the route answers 404 and is not asked again by that reader). It does not call `/plan`: that route is a process-table and
  service scan (cached 300 s server-side) that tells what *could* be moved, which this step doesn't need. The keeper isn't needed when the
  status says `done` for the keeper's port (or no keeper address is known), when Mercury dials a remote at the keeper's very address and
  `served_by` is `webapp` or `gateway` (the gateway's own listener answered there), or when the keeper itself reports `moved-to-webapp`.
- **Settings › Machines** then shows *Keep Mercury's connection running* as "Not needed" with the reason ("Studio's gateway now serves
  10.0.0.5:9119 itself …") and no switch. If the keeper is still on, the row reads "On · not needed" and offers a one-click **Turn off**
  (the usual `enabled: false` write); Mercury never changes the setting by itself. Turning the keeper on there is refused with the reason,
  and a keeper that gave up on such a machine (an older plugin) raises no warning.
- Not done in this step: retargeting Mercury at the Webapp listener, and any apply or restore from Mercury. Whether a session-token client
  keeps working against the Webapp after a move is unverified.

## In Mercury

- **Settings › Machines**, one row per connected machine: *Keep Mercury's connection running*, a switch and a line with the keeper's state
  (Off; On · running; restarting in N s; waiting for the address; managed by something else, with the other serve's pid; gave up: reason).
- **This device** gets the row only when other computers reach it over the network: Hermes's record of the machine's serve
  (`host-serve.json` in its per-user lock folder, `gateway/host_rendezvous.py`) names an address other than loopback. The settings then use
  that address, and the token file gets the running serve's token from Hermes's owner-only `host-serve.token`, used only when its SHA-256
  matches the record's fingerprint. Once set up, the row stays so it can be turned off.
- **Warning**: a keeper that gave up puts an amber mark on the machine's header in the chats panel, titled "Mercury stopped
  restarting its connection", with the reason under details and the way to retry.
- Code: `Mercury.Core/Gateway/Health/ServeKeeper.cs` (file shapes, address mapping, status line), `GatewayHealthService` (read, offer,
  write), `MachineServeRow.razor`.

## Safety rules

- The keeper never stops or kills a serve, its own included; it only starts one when none runs.
- It never reads the token. Serve reads it from the file.
- Nothing is written outside the Hermes home: `mercury/serve-status.json`, `mercury/serve-keeper.lock`, `logs/mercury-serve.log`.
- Mercury's self-check runs the switch against an in-memory machine; tests use fakes for processes, clocks and addresses. The one real
  spawn check ran `hermes serve` in a throwaway home on a random loopback port with its own lock folder.

## What stays manual

- A serve someone set up by hand (a launchd job, a script) keeps running as `external`. To hand over to the keeper, retire that job on
  the machine (e.g. `launchctl bootout` of its plist); the keeper starts its own 30 s later. Keep the same token: put it in
  `mercury/serve.token`, or switch the keeper off and on from a Mercury that dials with it.
- The gateway itself must run as a service (`hermes gateway install`): the keeper lives in it.

## Limits and what is unverified

- Run for real on macOS only, in a throwaway home: start, the token from the file (a request with it 200, without it 401), the token
  file tightened to 0600, a crash and the restart after 5 s, no token in the log or status. Not run inside a live gateway, across a real
  gateway restart, a real `hermes update` or a reboot.
- Windows and Linux: spawning, the lock, the fallback process scan and the address check are written for them and unit-tested with fakes
  only.
- The process scan and argv parser are Hermes-private names (`_scan_dashboard_processes`, `_parse_dashboard_runtime`); if they move, the
  plugin falls back to its own matcher.
- A machine whose gateway runs an older plugin ignores `serve.json`; the row then reads "On · waiting for the machine to pick it up".
- The move detection (plugin and Mercury) is unit-tested against Hermes's record and route shapes only; no real `migrate --backends` was run.
  A plugin older than 0.7.4 on a moved machine still retries until it gives up; Mercury hides that warning and offers Turn off.
