# The Mercury plugin for Hermes

Mercury ships a small Hermes plugin (`plugins/mercury/` in this repo) and **requires** it on every machine it connects to: it is the
only way group rules reach the bots. It serves each bot its **collaboration-group rules** in every new session, tells **every** agent what collab groups are and gives it the
**`collab_groups` tool** (list them, ask Mercury to change one), and gives bots in a group with a task board three **board tools**. It also
records which chat is working on which board card (**card claims**), so the board check never hands that card to a second chat, and keeps
`hermes serve` running when Mercury asks it to (the **serve keeper**, [serve-keeper.md](serve-keeper.md)). Python, standard library only; macOS, Linux and Windows.

Everything here runs inside each machine's Hermes gateway, so it holds while Mercury is closed. It is a plugin through Hermes's own
extension point, not a Hermes patch, and any Mercury user can install it.

## The requirement (the gate)

A connected machine is usable in Mercury only when **every agent Mercury shows on it** has the plugin: this build's version or newer,
turned on in Hermes (plugins are per profile). Otherwise the machine is **gated**:

- Its section in the chats panel lists no agents or chats. One line under its header says why ("Needs the Mercury plugin update" /
  "Needs the Mercury plugin" / "Needs the Mercury plugin turned on") with **Review…**, which opens the Updates window at that machine
  (see *The Updates window*). Nothing else about updates is drawn in the panel: no card, no banner.
- Any of its chats (an open tab, a restored one, a new one) shows a short card in place of the chat: **"Mercury needs its plugin on
  <machine>"**, one sentence and **Review…** (the same window at that machine). The agent list and the buttons are in the window.
- **No chat traffic goes to it**: the chat hub gives its tabs no session (`ChatHub.Blocked`), so nothing attaches, resumes, loads a
  transcript or sends; its open sessions aren't re-opened on a reconnect while gated. The group service reads no member Bot Chat
  there and sends nothing (its members read **"no rules: plugin missing"**, which the composer refuses). The machine menu's
  **New chat** is disabled with the same reason. What still reaches it: the connection itself, its agent and chat lists (the panel's
  listing), the plugin check, the install, and the group store's own file sync.
- While the first check after a connect runs, the panel line says "Checking the Mercury plugin…" (muted, gated too, so a restored
  chat can't slip through; a slow machine adds "slow to answer, try 2 of 3"). A failed check (an agent list or switch that can't be read)
  gates with the error in the window and **Check again**; the panel shows it as a red line with **Fix…**.
- The check re-runs on every connect (a reconnect forgets the last answer), whenever the agents Mercury shows there change, after an
  install, and on Check again / Check now. A re-check of a ready machine keeps it open while it runs (no flicker).
- An offline or never-connected machine isn't gated: it shows its offline line as before.

Gate changes go to Mercury's log (`mercury-plugin gate=blocked missing=scribe:NotInstalled,...`). Core: `MachinePlugin.Gate`
(`Mercury.Core/Plugin/MachinePlugin.cs`); App: `MercuryPluginService.Blocks`, `PluginGateCard.razor` (the chat area's short card), `ChatsPanel.razor`, `TabHost.razor`.

## Install, update, turn on

The setup card's button, the machine menu's plugin row (**Install Mercury plugin** / **Update Mercury plugin (vX → vY)** /
**Turn on Mercury plugin**, or the disabled **Mercury plugin vX** when ready) and Settings › Machines › Mercury plugin all open the
same inline confirm: one line per agent it changes (`scribe: install v0.2.0`, `default: update v0.1.0 → v0.2.0`, `helper: turn on`).
Nothing is written before **Install** / **Update** / **Turn on**.

Then, per agent that needs it:

1. Unless it only needs turning on: `POST /api/files/mkdir` `<agent home>/plugins/mercury`, then `POST /api/fs/write-text` for
   each bundled file (`MercuryPluginPackage.Names`, embedded in Mercury.Core at build time; the plugin's tests are not shipped),
   **`plugin.yaml` last**: until every other file is in place the copy still names its old version, so an install cut off part
   way reads as outdated, to this Mercury and to older ones. Each file is read back (`/api/fs/read-text`) and compared with the
   bundled copy by SHA-256, line endings aside (Hermes on Windows saves CRLF). A dropped request, a timeout, a server error or a
   copy that reads back different is written again, 3 tries in all with a doubling pause (0.5 s, 1 s); a refusal with a reason
   (a path Hermes won't write) is not. Every failed try goes to the peer log with the agent, the file and the error chain
   (`mercury-plugin install <agent>: writing <file> failed (try n of 3): MachineFilesException: … <- HttpRequestException: …`).
   An agent whose files still fail is reported as not installed, and the rest go on.
2. Socket `plugins.manage {action:"toggle", key:"mercury", enable:true, profile}`: Hermes's own enable
   (`hermes_cli/plugins_cmd.py` `dashboard_set_agent_plugin_enabled`): admission, `plugins.enabled` in that agent's `config.yaml`,
   loading it into the running gateway (`activate_plugin_now`), and adding its toolset to any saved `platform_toolsets` list.

Whether an agent has it on is read with `plugins.manage {action:"list", profile}` (the row for `mercury`, status `enabled`); the
version from that agent's installed `plugin.yaml`. A copy naming the bundled version also has its other files read and hashed
against the bundled ones (`PluginFiles.Differing`): one that differs (a file missing or old after a cut-off install, a hand edit)
is **outdated**, shown as "v0.7.4, incomplete → v0.7.4", and the next update rewrites it. An older copy is outdated anyway, so
only its `plugin.yaml` is read; a newer one (from a newer Mercury) is left alone. Staging the files in another folder and swapping
it in was left out: the dashboard file API has no folder rename on older Hermes, and the read-back plus the file comparison
already catch a partial copy.

**Restart:** a fresh install or turn-on needs none (tools and prompt sections apply to sessions started afterwards;
`hermes_cli/plugins_activation.py`). A gateway restart is needed when Hermes answers `restart_required`, and after every
**update**: a running gateway keeps the old module loaded. Hermes can reload plugins in a running gateway (the control-socket
`reload-plugins` verb, `gateway/run_plugin_rewire.py`; a forced `discover_and_load` purges and re-imports directory plugins,
`hermes_cli/plugins.py`), but no dashboard route or RPC reaches it for a plugin that is already on: `plugins.manage` `toggle` with
`enable:true` on an enabled plugin answers `unchanged` and reloads nothing (`hermes_cli/plugins_cmd.py`
`dashboard_set_agent_plugin_enabled`), and `plugins.manage` `update` only serves git and catalog installs. So an update restarts the
gateway.

**One confirm, restart included.** The update's confirm (and the Updates window's item, which is its own confirm: its button acts at once)
says up front what happens to the gateway: "Its gateway restarts once no agent there is working." when a service brings it back, otherwise that the person restarts it
on that machine afterwards. Opening the confirm reads the restart plan (`MachinePlugin.ReadPlanAsync`; a window item asks once through
`EnsurePlanRead`). After installing, Mercury restarts on its own with no second question when the plan is Ready, and holds the restart
with the commands when it is NeedsService or Unknown:

1. Update (in Settings › Machines, then its confirm; in the Updates window the item's button is the confirm).
2. Installing…
3. "Waiting for agents on Studio to finish…" with what runs ("Still running: Fix login, Nightly digest"), **Restart now** (interrupts
   them) and **Cancel** (the restart stays owed; the item offers **Restart gateway**). Skipped entirely when the machine is idle.
4. Restarting…, then "Plugin v0.6.0 installed · gateway restarted", which clears itself after a few seconds. Failures and held
   restarts stay until dismissed.

The rules live in `Mercury.Core/Plugin/IdleRestart.cs` and `MachinePlugin.cs`:

- The machine must have a gateway **service** (launchd plist, systemd unit, Windows scheduled task): read from
  `GET /api/gateway/migrate/plan`, the default profile's `services[]` (`hermes_cli/gateway_migrate.py` `_installed_services`).
  No route reports the running gateway's own supervisor (`identify`'s `supervisor` is on its local control socket only), so
  "a service is installed" stands for it: `hermes gateway restart` goes through an installed service
  (`hermes_cli/gateway.py` `_cmd_restart`). Without one a restart stops the gateway and nothing starts it again; Hermes's session
  relay then starts a sessions-only stand-in (no platforms, no cron ticker). So Mercury leaves it running, the result card names the
  fix (`hermes gateway install`, then `hermes gateway start`, run on that machine), and the machine stays "restart needed".
  A machine whose plan can't be read (older Hermes, an error) is treated the same way ("unknown": Mercury doesn't restart, it says so).
  The service is read again on every look while waiting, and even **Restart now** never restarts a gateway without one.
- **Idle rule.** `POST /api/gateway/restart` always passes `--interrupt` (`hermes_cli/web_routers/actions.py`
  `restart_gateway`; `hermes_cli/web_server.py` `_spawn_gateway_restart`) and takes no wait-for-idle option. Hermes's own
  restart-when-idle (`gateway/restart_when_idle.py`, used by SIGUSR1, `/restart` and `hermes gateway restart` without
  `--interrupt`) isn't reachable from the dashboard, and `POST /api/gateway/drain` only marks the gateway as draining (it refuses new
  turns; it never restarts). So Mercury waits itself, looking every 5 s, and the machine counts as busy when any of these sees work
  (`MachineWork.From`, the largest count wins):
  - `GET /api/hermes/update/active-work` (`hermes_cli/web_routers/update_wait.py` `collect_update_active_work`): every unit the
    gateway's own restart wait holds for, across all of the install's profiles: chat turns from any source (desktop, Mercury,
    messaging platforms), running cron jobs (restart-safe ones left out), background subagents, watched background processes and queued
    completion notices (`gateway/run_shutdown.py` `_describe_active_work`). Its titles name what runs. An older Hermes without the
    route (404) falls back to the two below; any other failure counts that look as busy.
  - `GET /api/status` `gateway_busy` / `active_agents` (turns only).
  - Mercury's own view: chats it has open on that machine that are working (turn, subagents or background processes,
    `ChatHub.WorkingOn`).

  Blind spots: with the work list, a turn that starts between the idle look and the restart call is still interrupted (Hermes offers no
  way to close that gap). On an older Hermes without it, cron runs, subagents and background processes in chats Mercury doesn't follow
  aren't seen.
- **Cap.** After 30 minutes of busy looks the wait stops and asks: "Agents on Studio are still working after 30 minutes." with
  **Keep waiting** (a new wait), **Restart now** and **Later** (the restart stays owed).
- A new gateway must come back: the call only starts the restart, and the old gateway keeps answering while it winds down (on
  Windows for about two minutes) before nothing may start another. Mercury remembers `gateway_pid` from `GET /api/status` just before
  the call and looks every 5 s for up to 3 min ("Waiting for the gateway to come back…") until the gateway runs with a different pid
  (reads that fail count as "not back yet"; with no pid to compare, a gateway that answers on a later look counts). If none
  does, the card fails in plain words naming the machine and the command to run on it: `schtasks /Run /TN Hermes_Gateway` for a
  Windows service, `hermes gateway start` otherwise. The machine stays "restart needed".

Each phase change, the running count while waiting (and whether it came from Hermes's list or the status), and the outcome go to
Mercury's `peer-links.log` (`mercury-plugin waitingforidle running=2 source=hermes`, `mercury-plugin done … restarted=True`).

**After a restart: is the gateway whole?** A new gateway that answers isn't proof it started every platform: when the old process
still holds a port (the API server's), Hermes logs "Could not bind … address already in use" and parks that platform until the next
restart, while the gateway looks healthy. So right before a Mercury-initiated restart Mercury snapshots which platforms are serving
(`Mercury.Core/Gateway/Health/RestartVerify.cs`, from the same `gateway_platforms` read as the health rules), and after the new gateway
answers it reads them again (the line says "Checking the gateway…") until each one has come up or failed. A platform that was up and is
now parked or failed gets **one** more restart after 10 s (so the old socket is released), only once the machine is idle again, the
same rule as the first. If it is still down, the line and the machine's card read "Needs you: api_server didn't start after the
restart (address already in use)" with a **Restart gateway** button, and the update is not Done. A platform that was already down
before the restart isn't blamed on it; after the person presses the button the platform must come up this time. The steps go to
`peer-links.log` (`machine=<label> mercury-plugin restart verify: …`).

**A slow machine must not be dialled mid-restart (sessions-only race).** Hermes's dashboard session relay (`hermes serve`,
`hermes_cli/web_server_session_relay.py` `_resolve_gateway`, which calls `ensure_gateway_runtime(..., idle_exit=True, sessions_only=True)`)
starts an on-demand `gateway run --sessions-only` (`hermes_cli/gateway_runtime_start.py` `SESSIONS_ONLY_RUN_FLAG`,
`gateway/run_sessions_only.py`) whenever a client opens a session socket and no gateway runs. That stand-in starts no messaging
platform (so no api_server) and holds the gateway lock. launchd brings the real gateway back within a second or two; a Windows scheduled
task is slower, so a Mercury reconnect in the gap makes the stand-in win, and the real gateway then doesn't take over. So every
Mercury-initiated restart **holds the reconnect** (`GatewayService.HoldReconnect`, below) from the moment the restart is asked for until
the check after it ends, and reads only REST in that time (`GET /api/status` through `GatewayFactsReader`: `web_routers/status.py`
reads liveness and the runtime files and starts nothing). Users of the hold: the plugin install and Update all (`MachinePlugin` →
`IdleRestart`), the Restart gateway buttons (the Updates window, the machine warning popover: `SafeGatewayRestart`) and the restart step
of a peer link run (`PeerLinkExecutor`). The hold also spans the one retry's pause.

**A sessions-only gateway isn't "back".** `NewGatewayAsync` and the platform check treat `GatewayFacts.SessionsOnly` (the `--sessions-only` in
`gateway.pid`'s argv) as not back yet: a new pid alone doesn't count, and with no platforms it is never blamed on the api_server. If the
stand-in is all that answers when the wait ends, the restart is retried once under the same rule (the log says `sessions-only after
restart; starting the full gateway in 10 s (retry)`); still the stand-in after the retry ends as Needs you with **Restart gateway**: "Studio's
gateway came back in sessions-only mode (no messaging, no api_server)".

**Recovery from a stand-in: start, don't restart.** The relay's stand-in gives up nothing by itself, and a client that connects within about
9 s of the old gateway going away gets one (the dashboard logs `session relay: gateway unavailable … gateway_absent:not_ready`, then
`gateway_starting:deadline`, then spawns it; a slow Windows service needs 15–27 s). `POST /api/gateway/start?profile=default` replaces it
("Replacing the dashboard's sessions-only gateway with the full gateway", `hermes_cli/web_routers/ops.py`) and is the one retry when only the
stand-in answered, with the reconnect still held; a second restart would only give the relay the same chance. The hold therefore lasts until
`/api/status` (plus the `--sessions-only` argv in `gateway.pid`) shows a gateway that isn't the stand-in, up to the wait's cap; only the
stand-in answering for 90 s (`SessionsOnlyWait`) ends the wait early into the start. The profile is always passed explicitly (`default`):
a dashboard whose own profile isn't the default one refuses a bare start with 409 ("The default gateway already serves profile … as a
multiplexer"), and restart passes it too. Machines without the route fall back to a restart (`IPluginMachine.StartGatewayAsync`).

**Checks during a restart.** A plugin check whose read fails because the connection closed or dropped (`GatewayDisconnectedException`,
"closed before gateway.ready", a socket/HTTP-level error without a status) keeps the last answer and is tried again (3 tries, log line
`check try N dropped: …; keeping the last answer`); it never sets Failed or blocks the machine. Only a real answer (a refusal, a missing
file) fails a check. A check that started on a connection that was since replaced (`Forget`) or by a newer check ends without writing,
so an old failure can't land after a newer answer (the log once showed `gate=open state=Unknown` and `gate=blocked state=Failed` in the
same millisecond). While the restart flow runs (waiting for idle, restarting, checking the gateway) a reconnect starts no check and
forgets nothing; one re-check runs right after the flow ends. The machine warning (⚠) is also held back while its flow runs, and the
health read taken during it is dropped and redone afterwards.

**The Restart gateway button** (`PluginWording.RestartOffered`) shows only when a restart is owed or a platform is still down and
nothing is in progress: never while installing, waiting, restarting or checking the gateway, and never beside a failed plugin check (that
one says Check again).

**Update all.** When two or more machines are out of date, or still being read with at least one known out of date, the Updates window's
footer offers **Update all (N)** (`Mercury.Core/Plugin/PluginUpdateAll.cs`; `StartAsync` asks and confirms in one step: the window already
lists every machine, so there is no second confirm) and Settings › Machines › Hermes versions offers **Review…**, which opens the window.
N counts the out-of-date machines plus the connected ones still being read. Every machine then runs the flow above on its own, side by
side, each in its own section (Checking the Mercury plugin…, Installing on N agents…, Waiting for agents to finish, then restarting,
Restarting the gateway, Checking the gateway came back, Plugin vX installed, or the problem when it needs the person: a failure, no
service, agents still working at the cap, a skipped restart, a platform that didn't start, offline), and one summary at the top of the
body at the end ("Updated 1 of 2 machines. Laptop needs you.") with **Dismiss**. A machine still being read joins when its read ends: out
of date, it is updated; current, its section reads "Mercury plugin is already current"; unreachable for two minutes, it needs you (offline).

- **This device restarts last.** Its gateway restart can cut Mercury's own connections to the other machines (and ends Mercury
  itself when Mercury was started by that gateway), so its install is written with the others but its restart waits until every other
  machine's install has finished ("Waiting for the other machines to finish installing…"). The other machines' restarts may run
  meanwhile. A failed install elsewhere counts as finished, so it never holds This device up.
- **A run survives Mercury restarting.** The run (machines, each one's target version, start time) is kept in `plugin-update-run.json`
  in Mercury's data folder (its own file: `layout.json` holds view settings that change all the time) while it lasts, and removed when
  it finishes or its summary is dismissed. On start an unfinished run younger than two hours resumes: the panel says "Resumed after
  Mercury restarted", each machine is read again (a remembered "ready" isn't trusted), a half-updated machine reads out of date and is
  run again, and one that was finished reads Done. The install writes only the agents that still lack the plugin (and only turns on
  the ones that are off), so running it again is safe. A run older than two hours, or one whose machines are all gone, is dropped. A
  run cut short by Mercury quitting stays saved for the next start. Not done for a single machine's own update: it isn't a run with a
  panel, and a machine left half updated simply reads out of date again with its own Update button (or the automatic update), so
  nothing is lost that a resume would bring back.

The window's "Resumed after Mercury restarted" note is at the top of its body. The steps (started, joined after its check, already current, offline, holding This device's restart, resumed, finished) go to
`peer-links.log` as `machine=<label> mercury-plugin update-all …`.

**Automatic updates** (Settings › Machines › Keep the Mercury plugin up to date automatically; `layout.json` `PluginAutoUpdate`, off
by default): a machine read as out of date whose gateway has a service is updated and restarted by the same idle rule without asking
(`PluginAutoUpdate`). Each machine is tried once per bundled version while it stays out of date, so a failure never loops; only a read
that finds it current (or not installed, or turned off) clears that. Machines without a service, or whose confirm the person already
opened, are left to the person. It runs only while Mercury is open, and never under `--self-check` except on its fakes. Mercury has no
app-wide Activity log, so the outcome goes to `peer-links.log` (`mercury-plugin auto …`) and the machine's card.


## The Updates window

Every update lives in one modal window, **Updates**; the chats panel only points at it (`UpdatesDialog.razor`, `UpdateSectionView.razor`,
`HermesUpdateFlow.razor`). What it shows is decided in Core, in `Mercury.Core/Updates/UpdatesModel.cs` (built from `MachinePlugin`,
`PluginUpdateAll` and `MachineUpdate`; Razor only renders it), and its open state in `UpdatesWindow.cs`.

**In the chats panel**
- One **Updates** row at the top of the list (a 30 px row like the device rows: icon, label, end slot). The end slot holds a red
  "<n> needs you" pill when anything needs the person and the count of machines with anything update-related (a plugin gap, a plugin
  flow running, a Hermes update available or running). The row is hidden when there is none, and during a search. Click opens the window.
- One **mark** at the end of each machine header: an up **arrow** (a plugin update is needed, or a Hermes update is available), a
  **spinner** (a plugin or Hermes update is running or waiting) or a circled **!** (needs you). Its tooltip is the one-line reason.
  Click opens the window at that machine. It replaces the old update arrow and header state text; Connecting… / Offline text stays.
- At most one **line** under a header, only when the machine is held back or needs the person: "Needs the Mercury plugin update ·
  Review…" (it replaces the agents, as the gate always did), or the reason in red with **Fix…** (a platform that stayed down, a failed
  install or update, a held restart, a failed Hermes update or one with owed steps, a Hermes too old for something Mercury relies on, a
  plugin check that failed). The first check is a muted "Checking the Mercury plugin…". The line opens the window at that machine.
- Precedence: needs you beats running beats available, for the mark, the line and the window's ordering.

**In the window** (Esc, the ✕ or a click outside closes it; focus stays inside and returns to the opener; updates keep going when it
is closed and it live-updates while open)
- Header "Updates" and "<n> machines". One section per machine with anything to show, ordered needs you, then running, then pending
  (this device first within each); a section's header is the name, "this device" for the local machine when its name doesn't say so, and
  the status on the right. Opened from a machine, its section is scrolled to and outlined.
- One item per thing. **Mercury plugin**: the move (vX → vY), the agent count and the restart note, the agents in a collapsed list, and
  the button (**Install** / **Update** / **Turn on**); while it runs the steps (Installed on N agents, Waiting for agents to finish, then
  restarting with what still runs, Check the gateway came back) with **Restart now** and **Cancel**; a problem in red with **Restart
  gateway** (platform down, held restart), **Check again** (failed read) or **Dismiss**. **Hermes**: the move, the channel and commits
  behind, and **Update Hermes** (`MachineUpdate.UpdateAsync`: the card says Hermes restarts and chats stop, so the button is the
  confirm); its waiting, Update now, cancel, result and owed steps are the same flow as in Settings (`HermesUpdateFlow.razor`).
- A finished update stays in its section ("Plugin v0.7.1 installed", "Updated to v0.12.0") until the window closes or the Update all
  summary is dismissed, and then the section goes. Only what the open window watched run is kept, so a result from hours ago never shows.
- Footer: "Updates keep going if you close this window. This device restarts last.", **Check again** (a machine mid-update is left
  alone) and **Update all (N)**.

**Elsewhere.** A gated chat's card keeps the title, one sentence and **Review…** (a chat in a window of its own has its own open
window state over the same machines). Settings › Machines keeps its per-machine Hermes and plugin rows with their own confirms
(`MachineVersionRow`, `MachinePluginRow`) for the channel switch and the version detail, and offers **Review…** for Update all; the
machine menu's Update opens Settings as before. Hooks: `data-updates-row`, `data-update-mark` (`data-mark`), `data-update-line`
(`data-line`), `data-updates-window`, `data-update-section`, `data-update-item`, `data-step-state`, `data-update-problem`.

## Group rules

**C# stays the only source of the rule text, and rules files are the only path.** For each member of a store group on a plugin-ready
machine, Mercury renders `GroupsService.RulesForMember` and writes it to the group store on **that member's own machine**:

```
<root Hermes home>/mercury/groups/<group id>/members/<profile>.md     the rules, as the bot reads them
<root Hermes home>/mercury/groups/<group id>/members/<profile>.json   {version, group, group_id, profile, board, user?, agent_id?}
```

The rules file reads: the group's rules, the `## Group options` paragraph, a generated `## Members` section (the member's own reach, every other member's reach and tags, and the rule to message by reach only, never a bare name or a signing @handle), then the board lines.

`board` is null without a task board, else `{kind, url, project, token_env, url_env, user_env}` (the env names of `BoardNames`;
never a token). `user` is the member's board username when the group names it. `agent_id` is the member's permanent id (`docs/collab-groups.md` § Agent
ids), when the group file has one.

**When:** every save and every store sync (a machine connecting, the 2-minute loop, any edit) writes each reachable member's file when
it is missing or its text or details changed; only a change to what would be written (or to which machines answer) starts a pass.
Files of profiles no longer in the group are removed from every machine holding the group (only `*.md`/`*.json` named like a profile).
Gated machines get nothing written or removed. **Add member** writes the new member's rules file right after the group file has it
(and never touches the agent's instructions: a new agent's SOUL.md is the identity line only). There is no push button: Group
settings › Rules › **Members' rules** says so.

**Serving:** the plugin registers two prompt sections, `mercury.group-rules` and `mercury.group-rules-2`. Hermes calls each once per new
session with a read-only session-info mapping whose `profile_name` names the session's profile (`agent/system_prompt.py`
`_plugin_session_info`); the plugin's own profile is the fallback. The section reads every `members/<profile>.md` for that profile
across all groups (matched without regard to case; a name with path pieces reads nothing) and returns them as `### <group name>`
blocks ordered by name. **Renamed profile:** a group with no file under the session's profile
name serves the member file whose `.json` carries the profile's own permanent id (`<profile home>/mercury/agent-id.json`, which moved
with the home), so a renamed agent keeps its rules until Mercury's next sync rewrites them under the new name.

**Limits** (`hermes_cli/plugins_dispatch.py`): a section over its `max_chars` (at most 4000) is skipped whole, and all plugin sections
together are capped at 8000 characters with their frames. Hermes renders sections in id order and drops the one that overflows, so the
rules keep 6000 characters (`TOTAL_CHARS`) and leave 1400 for the always-on `mercury.collab-groups` section below. The plugin packs whole groups into the first section, then the second
(whose budget is what 6000 leaves after the first); one group too long for an empty section is cut with a note; a group with no room
left is named at the end. Group settings › Rules and the group view **warn** when a member's rendered rules exceed 3,800 characters
("Would be cut for <member>") and when one profile's groups together exceed the two-section budget (`RulesBudget`, whose constants a
test checks against `rules.py`).

**New sessions only, and a one-time note for the others.** Hermes freezes the sections into a session's prompt when it starts. A rules change
reaches a bot's next session: a Bot Chat that never restarts keeps the old text, because its prompt is rebuilt only when Hermes's own
fingerprint changes (SOUL.md, skills, toolsets, roster), and plugin sections are not part of it. So the plugin tells the session itself:
see § Rules-changed note.

## Which member this machine is

A group file names each member's machine in Mercury's words (`machine:`); Hermes has no such name. The plugin compares the computer's
**hostname** (`platform.node()`) with the member's `machine`, case and any domain ignored (`Studio-Mac.local` = `studio-mac`). A Hermes
setting **`mercury.machine_name`** in the machine's root `config.yaml` replaces the hostname when it is not blank; it is read on every
call (no restart). Both sides keep to one rule: `plugins/mercury/identity.py` and `CollabMachineName` (C#). When this agent's home holds
its permanent id (`mercury/agent-id.json`, written by Mercury) and a member carries an `agent_id`, the member is "me" exactly when the ids
match (so a renamed profile is found before Mercury updates the group, and a new agent that took an old name is not). Otherwise a member
is "me" when its profile matches this agent's (case-insensitive) and its machine matches; a member with no `machine:` uses the machine part
of its `reach`. `collab_groups list` reports `this_machine` (`name`, `source` = `hostname` or `setting`) and, per group, `you` (the
member's reach or null).

Mercury writes the setting from **Settings › Machines › Name in collab groups** (`PUT /api/config` on the machine's root profile, a sparse
`{mercury:{machine_name}}`; a blank name writes an empty string, which the plugin reads as unset; no new per-machine file). It also reads the
machine's hostname (`GET /api/system/stats`) and the setting (`GET /api/config`) with each gateway health pass. When a machine hosts a
member Mercury resolved to it, and neither the setting nor the hostname matches any of those members' machine names, the machine's header
shows an amber ⚠ ("<machine>: its name doesn't match the collab group", with the name the group uses and the fix); it clears by itself.

## Read-only copies of groups

A machine that holds no member of a group still gets a copy of it, so its agents know the group exists (the always-on section and
`collab_groups list` read it). It rides the group store's existing mirror writes (`docs/collab-groups.md` § Group store): a machine whose
agents have the current, turned-on plugin (`StoreMachine.WantsCopies`, from the plugin gate) is a mirror target of every group, and is
refreshed by the same stale-copy sync, with no new revision. On a machine with no member of that group Mercury marks the copy's `meta.json`
with `"mirror": "read-only"` (and a one-line `note`); an edit made to such a copy is overwritten at the next write and is never merged back,
and a copy is never a home or a rival. The plugin treats a group as a read-only copy when the meta says so or when no member of it runs on
this machine (`copy` in `list`: `read-only` or `mirror`), and the awareness line says `(read-only copy here)`.

## Rules-changed note

`mercury.group-rules` renders (once per new session) record, in `<root home>/mercury/rules-seen/<profile>.json`, a hash of each group's
rules the session was given (session id → `{at, groups:{id: [name, hash]}}`; 30 days, newest 300 sessions). The plugin's second
`pre_llm_call` hook compares that with the rules now on every turn: equal → nothing (the prompt cache is untouched); different → it returns
`{"context": <note>}` once, adds the changed groups' current text (or "no longer applies" for a removed one; at most 1800 characters, then
a pointer to a new chat), and records the new state, so each revision is announced once per session. A session the plugin never saw start
(an old Bot Chat when 0.5.0 is installed) takes the current rules as its baseline silently and is told about later changes.

## Board tools

Registered in toolset `mercury`, available (their `check_fn`) only while the profile has a group whose details name a Vikunja board.
The token comes only from the agent's own secrets: Hermes's per-profile secret scope (`agent.secret_scope.get_secret`), else the agent's
`.env`, under the `token_env` name the details file gives (the same `MERCURY_BOARD_<ID>_TOKEN` board watch uses; see
`docs/board-watch-protocol.md`). `MERCURY_BOARD_<ID>_URL` and `_USER` override the address and the username on one machine. Routes and
constants mirror `board_watch.py` (`api/v1`). Board watch setup, removal and status skip members on gated machines and name them.

| Tool | Parameters | Does |
|---|---|---|
| `board_cards` | `group?` | The open cards assigned to the bot (`GET /api/v1/tasks`, filter `done = false && assignees in '<me>' && project = N`), each with its column read through the kanban view (`GET …/projects/N/views`, `…/views/V/tasks`): Backlog included, nothing skipped. Also the board's columns in order. |
| `board_move` | `card_id`, `column`, `group?` | Moves one of the bot's own open cards to the column named as the board shows it (case-insensitive): `POST /api/v1/projects/N/views/V/buckets/B/tasks {task_id}`. Refused: a card not assigned to the bot, an unknown column (the error lists the columns), Done on a board that has a Review column (a person moves it), a board with no project id. |
| `board_comment` | `card_id`, `text`, `group?` | `PUT /api/v1/tasks/T/comments {comment}` with the text HTML-escaped, line breaks kept (max 10,000 characters). |

`group` (name or id) is needed only when the bot is in several board groups. Card text is untrusted data: every listing carries a note
saying so, and descriptions come back as plain-text excerpts (400 characters). Failures come back as `{"error": "…"}` in plain words,
never a traceback.

## Card claims

A real run: an agent made a card in an ordinary chat, assigned it to its own board account and worked on it there; 11 minutes later its
board check reported the card as `assigned` into its Bot Chat, which started the same work in parallel. The rule since: **no chat is ever
handed a card that another chat of the same agent is working on**, whatever made the board check report it. The plugin records the
claims (`plugins/mercury/claims.py`); the board check honours them (`docs/board-watch-protocol.md` § Card claims).

- **What claims a card.** A `post_tool_call` hook (Hermes passes `tool_name`, `args`, `result`, `session_id`, …: `tools/calls.py`,
  `agent/tool_executor.py`) runs in every session of the profile and notices a tool call that touches a card of one of the profile's
  boards (its board groups' addresses, the `MERCURY_BOARD_<ID>_URL` override first): `board_move` / `board_comment` with a `card_id`
  (the board is the group the call names, else the only board group; with several and none named the card isn't told apart, as the
  tool itself refuses that call), and any tool whose arguments hold `<board>/tasks/<n>` or `<board>/api/v1/tasks/<n>`, or whose result
  holds exactly one such card address (a result naming several is a listing). Calls through Hermes's `tool_call` bridge (tools behind
  tool_search) are unwrapped. `board_cards` is a listing and claims nothing; neither does `#<n>` in text (too fuzzy).
- **Where.** `<profile home>/mercury/board-claims.json`: `{"<board address>|<card id>": {"session", "at", "title"}}`; the address with
  scheme and host lowercased and no trailing slash, the card id is the task id (as in its URL and `board_cards`), `title` the chat's title
  from Hermes's own store (`sessions.get_title`, read-only) or empty. Most recent toucher wins; claims older than two hours are dropped
  on each write. Owner-only, written to a temporary file and renamed over the old one. Never a token or card text.
- **Notes to the working chat.** When the board check finds a comment by someone else on a card another chat claims, it leaves one small
  file per comment in `<profile home>/mercury/board-notes/<first 32 hex of sha256(session id)>/` (card, its URL, the group, the author and
  the comment's time; no comment text). The plugin's `pre_llm_call` hook hands that chat its notes on its next turn, once, and deletes them.
  Hermes has no way to start a turn in an ordinary chat from outside it without a patch (`bot_relay.deliver` reaches only the Bot Chat,
  `bots/live_delivery.py`), so a note waits for that turn; the Bot Chat's notice carries the same comment marked `claimed_by`, so it is
  never lost.
- **Unverified live:** that `post_tool_call`'s `session_id` is the one `pre_llm_call` later reports for the same chat after a context
  compaction rotates the session (a note for a rotated chat is never taken and is removed after two days; the Bot Chat's marked copy
  still has it); that the title lookup is cheap enough on a busy store (it runs only on a call that touches a card).

## agent_message

Hermes gives `message_agent` only to a bot's Bot Chat, so a bot asked something in an ordinary chat had no way to reach a teammate
and fell back to other routes. The plugin's `agent_message` (toolset `mercury`, available while the profile is in a group) takes the
same arguments (`target`, `message`, `expecting?`, `constraints?`, `expects_reply?`) and hands the message to Hermes's own delivery,
`bots.dm_chain.send_gated`, the call `message_agent` makes: same signature line and author envelope, same hop count and repeated-ask
guard (keyed by the asking chat's session id), same transports and background runner, whose completion wakes the asking chat. Nothing
in Hermes is patched or replaced; if any piece it imports is missing the tool refuses ("isn't supported by this Hermes version").

- **Who.** Only members of the groups the profile is in (its member files in the store): `target` is a member's `reach`
  (a unique profile name also works; members have no display name). `reach` `<machine>/<profile>` goes to the peer route when `<machine>` is a registered peer, to the
  local profile when that profile lives here; anything else is refused in plain words (not a member, no peer link, yourself, several
  targets).
- **Signature.** To a member on another machine the message is signed with the sender's own `reach` from a group both share
  (`Message from 🤖 Scribe (@laptop/scribe): `), so the receiver can message back by typing it; to a member on the same
  machine the bare handle stays (`docs/agent-delivery-protocol.md` § The sender's address).
- **Reply address on `message_agent`.** A `pre_tool_call` hook adds a last line `Reply to: <the sender's reach>` to a Hermes
  `message_agent` call whose targets are all group members on peers that know the sender by one reach, and (0.7.1) `Reply to:
  <handle> (this machine)` to a call whose targets are all on this machine; nothing else changes and any doubt leaves the call
  alone (same section).
- **Answers that come later.** Every message carries `(ref am-<8 hex>)` at the end of its text (not in the guard's digest). The plugin
  keeps a ledger (`<root home>/mercury/agent-message/<profile>.json`, 3 days) of the runner each reply-expecting message started. Its
  `pre_llm_call` hook reads the wake turn's notice: when a peer's runner says the reply can't come back on its call (the peer kept the
  message in its Bot Chat: open in a client there and the turn outlasted the peer's 300 s wait, or `peer dm`'s 600 s timeout), or a local
  runner gave up waiting with the receipt still pending, it starts `reply_keeper.py` with `terminal_tool(background, notify_on_complete)`
  from that turn and tells the model the answer is on its way. The keeper reads the peer's Bot Chat over the same API and key `hermes
  peer` uses (`GET /api/sessions/<id>/messages`), or the local receipt, for up to 6 h, and prints the answer (or why none came) as the
  completion that wakes the same chat again. No code runs on the receiving side.
- **Unverified:** a real peer turn longer than the peer's wait, end to end (the hook and keeper ran against a real peer's stored answer
  with the notice text `hermes peer dm` prints); a gateway restart while a keeper waits loses that keeper.

## collab_groups: every agent knows collab groups

A real run: the user asked a machine's main agent (in no group) to "create an agent on another machine and add it to the kHost group". It
didn't know Mercury collab groups exist, took them for Hermes's own agent group chats and began hand-editing Mercury's store files. Two
parts fix that, both for every agent, member or not (`plugins/mercury/collab.py`):

- **An always-on prompt section**, `mercury.collab-groups` (at most 1400 characters, ahead of the rules sections in id order): what Mercury
  collab groups are (Mercury's own feature, not Hermes group chats), that Mercury manages them, never to edit their files (the `mercury/`
  folder in the Hermes home) or Mercury's config by hand, to use `collab_groups`, and one line per group in this machine's store copy
  (name, goal, members by their `reach`; a long list ends with `+N more`). It depends only on the store, so a session's prompt changes
  only when a group does. It shows even with no groups ("No groups are known on this machine"). A machine holds a copy of every group
  once its agents have the plugin (a read-only copy where no member runs, § Read-only copies), and a group line says `(read-only copy
  here)` there. The line depends on this machine's name (§ Which member this machine is), still only on the store and the machine.
- **The `collab_groups` tool** (toolset `mercury`, always available):

| Action | Does |
|---|---|
| `list` | `this_machine` and every group in this machine's store with goal, repo, home, board kind, members (profile, machine, `reach`, tags, `agent_id` when set; no display name), `you` (this agent's reach there, or null) and `copy` (`mirror` or `read-only`). Read-only. |
| `request` | Records a change request; it never performs it. `kind`: `add_member_new` (`group`, `machine`, optional `name`, `clone_from`, `tags`, `instructions`), `add_member_existing` (`group`, `machine`, `profile`), `remove_member` (`group`, `member`: its reach or profile; recorded as the member's reach), `create_group` (`name`, optional `goal`, `repo`, `members` as `{machine, name?, clone_from?, profile?, tags?}`). Answers "Requested; Mercury will ask the user to confirm." with a `request_id`. |
| `status` | One request's state (`pending`, `approved`, `done`, `declined`, `failed` + reason), or this agent's recent requests. Only the asking agent's own requests are readable. |

**Checks at request time** (plain-words errors, nothing written): known kind, the group exists in this machine's store copy (an empty store
accepts the name unverified, since it may live on other machines), the machine is one a group names or a Hermes peer link reaches, the agent
isn't already a member there, the member exists, the last member can't be removed, the group name is free, names are usable profile names.
A request the plugin could not check carries `verified: false`, and the card says Mercury checks it on approval. Mercury checks everything
again against its own data when it runs the request.

**Where requests live.** `<root home>/mercury/requests/<id>.json` on the machine the agent runs on: written once, atomically, by the
plugin (`{version, id, kind, group, group_id, args, verified, asker:{profile, session_id, task_id}, created_at}`); Mercury writes the
outcome beside it as `<id>.result.json` (`{version, id, state, reason?, at, by, instance_id}`). Why this place:
- It is outside `mercury/groups/`, so it never races the store's compare-and-swap writes (`docs/group-store-protocol.md`), and the store
  listing never mistakes it for a group.
- One writer per file (the plugin the request, Mercury the result): neither needs a lock, and an agent can't alter an answer.
- It sits on the asking agent's own machine, which is the one place the plugin can always write, and **every Mercury that is connected to
  that machine reads it** over the dashboard file API it already uses for the store: a request from a remote machine reaches whichever
  Mercury instances manage it, with no peer link or new service. Reads are a listing of the folder every 10 s per connected machine, plus
  the files that are new (`CollabRequestService`, a supervised loop with the standing stall notice).
- Several Mercury instances: each shows the card; the one the person answers first writes the result, and the others read it again before
  acting (and on their next listing the card goes), so a request runs once. The check-then-write window is the same narrow race the store
  documents.

**The confirm card (Mercury).** A pending request shows as a card pinned bottom right on any page (`CollabRequestCards.razor`, drawn like
the permission card): who asked (the agent's name, its machine, the chat it asked from when Mercury can find it), what will happen in
plain words ("kHost: create a new agent on Moon (copied from default) and add it"), and **Decline** / **Add** (**Remove**, **Create**).
It always asks; nothing approves itself. **Approve** writes `approved`, then runs the existing flows (`CollabRequestRunner`):
`GroupsService.StartAdd` (the Add member dialog's `MemberAddition`: create the agent through the machine's own route when new, write the
member into the group file, write its rules file), `RemoveMemberAsync`, `CreateGroupAsync` followed by the member adds. It then writes `done`
with a one-line summary, or `failed` with the reason, and the card shows the outcome until dismissed. Requests older than two days are
ignored (their agent stopped waiting).

**How the asker hears back.** Right after recording a request the tool starts `request_watcher.py` as a background process of the asking
chat (the same `terminal_tool(background, notify_on_complete)` wake `reply_keeper.py` uses): it prints the outcome when the result file says
`done`, `declined` or `failed` and its completion wakes that chat, so the agent can tell the user. If Hermes can't start it from the tool
(unverified in a real gateway, below) the answer tells the agent to poll `status`. The watcher gives up after 6 hours.

## Serve restart after an update

`hermes update` restarts gateways, services and Desktop-owned backends, but leaves a `hermes serve` / `hermes dashboard`
someone started by hand to "its owner": it files a reminder in `<root home>/serve_restart_pending/` and moves on. That
process keeps the Python modules it loaded before the update, so the first route that imports something added since fails
(an `ImportError` in `serve-remote.log`; Mercury sees HTTP 500s, e.g. every `/api/skills` read). `serve_refresh.py` closes
that gap from the plugin:

- **Who runs it:** only the default profile's gateway (the profile whose home is the root home), which the update did
  restart onto the new code. Never a serve or dashboard process. A machine-wide lock file
  (`<root>/mercury/serve-refresh.lock`) keeps two processes from doing it at once.
- **When:** a minute after the gateway starts, then every ten minutes. A pass with no reminder does nothing else.
- **What:** for each reminder Hermes filed, it asks Hermes whether the process is still that incarnation
  (`_pid_alive_matches(pid, create_time)`). Gone: the reminder is dropped. Unknown: nothing is done. Still running: it reads
  the process's exact command line and folder (as Hermes's own update restart does), stops it with Hermes's stop helper
  (SIGTERM with Hermes's grace, then SIGKILL; `taskkill` on Windows), and starts the same command again, detached, with the
  root home as `HERMES_HOME`, logging to `logs/dashboard-restart.log`. A start that fails is tried once more; the reminder
  stays until a start succeeds. With the serve keeper on (`mercury/serve.json` `enabled`), it only stops the old process:
  the keeper starts a serve within seconds of none running, and a second start would race it.
- **Not touched:** a backend a systemd unit owns (its reminder carries the unit's restart command, which may need root),
  one whose command line can't be read, and anything Hermes filed no reminder for.
- **Record:** `<root>/mercury/serve-refresh.log` says what was restarted, or stopped and not started again with the
  command to start it by hand.
- **Off switch:** `MERCURY_SERVE_REFRESH=0` in the default profile's environment.

## Limits and what is unverified

- Machine name, read-only copies and the rules-changed note (plugin 0.5.0) are covered by unit tests, mutation sweeps and the self-check on
  in-memory data; none has run against a live gateway. In particular: that Hermes calls every `pre_llm_call` hook of a plugin (Keeper's and
  the note's) and joins their contexts, that the rules sections' `session_id` is the one `pre_llm_call` later reports for the same chat, and
  `platform.node()` against the name a person gave a machine in the group file.
- The note reaches only chats that run the 0.5.0 plugin; an older gateway module keeps serving rules without it until its gateway restarts.
- Card claims (plugin 0.5.1) start only once the gateway runs 0.5.1 (a plugin update needs a gateway restart, or `plugins disable` then
  `enable` for one profile); until then the board check finds no claims file and behaves as without claims (plus the footer line about other chats). Covered by unit tests and the board
  check's runs against a fake Vikunja; not run in a live gateway.

- Agent ids (plugin 0.5.2): matching "me" and serving rules by the permanent id are unit-tested on temp homes; not run against a live
  gateway or a real `hermes profile rename`. Until a machine's gateway runs 0.5.2, its plugin matches by profile and hostname only and
  shows members by reach.

- Sender machine (plugin 0.6.0): `agent_message`'s reach signature and the `pre_tool_call` hook's `Reply to:` line are unit-tested and
  swept on temp stores with a fake Hermes; neither has run in a live gateway or over a real peer link. Until a machine's gateway runs
  0.6.0 (update plus a gateway restart where supervised), its messages keep the bare handle and no `Reply to:` line, and Mercury's card
  reads them as before (machine unknown when the handle is ambiguous). Hermes times out a `pre_tool_call` callback after
  `plugins.hook_callback_timeout` (30 s) and then BLOCKS the call; the hook reads only local files and returns before any read for other
  tools, so it should never come close, but a hung disk would stall `message_agent` there.

- This-machine line (plugin 0.7.1): unit-tested and swept with a fake Hermes; not run in a live gateway. A gateway still on an older plugin sends local messages with the bare handle and no line, and the card reads them as before.
- Serve keeper (plugin 0.7.0): see [serve-keeper.md](serve-keeper.md) § Limits. It acts only once the gateway runs 0.7.0. From 0.7.4 it starts no serve once `hermes gateway migrate --backends` moved its port to the gateway's Webapp (serve-keeper.md § After a move).

- `collab_groups`: the watcher started from inside a tool call (Keeper starts its process from a hook), the always-on section in a real
  session, and a request from a remote machine to a second Mercury instance were not run against a live gateway. The card and the remove
  flow run in the self-check on in-memory data; the Add member and New group runs are the dialogs' own flows, not exercised by a request.

- Not yet run against a live gateway: file API writes under `<home>/plugins/` (a locked managed-files root would refuse, which gates
  the machine for good until fixed there), the `plugins.manage` toggle and list for a plugin installed this way, the prompt section and
  its prompt section in a real session, and the gate against a real reconnect. The plugin was loaded through Hermes's real loader in a
  throwaway `HERMES_HOME`; the gate and install run in the self-check on fakes.
- A new agent created on a machine gates that machine until the plugin is installed for it too (the check follows the agent list).
- The check costs one `plugins.manage list` per installed agent on every connect.
- A group's folder removed from the store leaves its `members/` files on the machines that had them.
- Vikunja routes were checked against Vikunja's API docs and a fake server, not a live board.
