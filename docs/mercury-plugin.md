# The Mercury plugin for Hermes

Mercury ships a small Hermes plugin (`plugins/mercury/` in this repo) and installs it on each connected machine from the
machine menu. First cut: it serves each bot its **collaboration-group rules** in every new session, and gives bots in a group
with a task board three **board tools**. Python, standard library only; macOS, Linux and Windows.

Everything here runs inside each machine's Hermes gateway, so it holds while Mercury is closed. It is a plugin through
Hermes's own extension point, not a Hermes patch, and any Mercury user can install it.

## Install and update

The machine menu (⋯ or right-click on a machine's header in the chats panel) has one plugin row:

| Row | When |
|---|---|
| **Install Mercury plugin** | no agent on the machine has it |
| **Update Mercury plugin (vX → vY)** | some agent has an older copy, or lacks it (X is the lowest installed version) |
| **Mercury plugin vX** (disabled, "Installed and up to date.") | every agent has this build's version or newer (never downgraded) |

No row while the machine's state is unknown (not connected, or the read failed). Choosing Install/Update opens
**Settings › Machines** at that machine, where the plugin's row (under the Hermes version) shows the inline confirm: one line per
agent it writes (`scribe: install v0.1.0`, `default: update v0.0.9 → v0.1.0`). Nothing is written before **Install**/**Update**.

Then, per agent that lacks the current version:

1. `POST /api/files/mkdir` `<agent home>/plugins/mercury`, then `POST /api/fs/write-text` for `plugin.yaml`, `__init__.py`,
   `rules.py`, `board.py` (the files embedded in Mercury.Core at build time; the plugin's tests are not shipped).
2. Socket `plugins.manage {action:"toggle", key:"mercury", enable:true, profile}`: Hermes's own enable
   (`hermes_cli/plugins_cmd.py` `dashboard_set_agent_plugin_enabled`): admission, `plugins.enabled` in that agent's
   `config.yaml`, loading it into the running gateway (`activate_plugin_now`), and adding its toolset to any saved
   `platform_toolsets` list. Mercury can't write `config.yaml` through the file API (a sensitive file), and doesn't need to.

**Per agent, not per machine:** Hermes keeps user plugins in each profile home (`<home>/plugins/<name>`, enabled by that home's
`plugins.enabled`; `hermes_cli/plugins_discovery.py` `collect_directory_manifests`, `gate_manifest`), so Mercury installs into every
agent listed by `GET /api/profiles`.

**Restart:** a fresh install needs none: Hermes loads the plugin at once, and its tools and prompt sections apply to sessions started
afterwards (`hermes_cli/plugins_activation.py`: tools and prompt sections are deferred to the next session). Mercury says a gateway
restart is needed when Hermes answers `restart_required` (no gateway answered, or missing dependencies), and after every **update**:
a running gateway keeps the old module loaded. The restart is offered in the result ("Restart gateway…"), asks again (it interrupts
running chats), and uses Mercury's existing gateway restart (`POST /api/gateway/restart`, as Connections does).

The installed version is read from each agent's installed `plugin.yaml` (`version:`), once each time the machine connects, and on
**Check now**. Every phase change goes to Mercury's log (`mercury-plugin <phase> state=… installed=… bundled=…`).

## Group rules

**C# stays the only source of the rule text.** For each member of a store group, Mercury renders exactly what
`GroupsService.RulesForMember` produces (the text that goes between a SOUL.md block's markers, without the markers) and writes it to
the group store on **that member's own machine**:

```
<root Hermes home>/mercury/groups/<group id>/members/<profile>.md     the rules, as the bot reads them
<root Hermes home>/mercury/groups/<group id>/members/<profile>.json   {version, group, group_id, profile, board, user?}
```

`board` is null without a task board, else `{kind, url, project, token_env, url_env, user_env}` (the env names of
`BoardNames`; never a token). `user` is the member's board username when the group names it.

The plugin registers two prompt sections, `mercury.group-rules` and `mercury.group-rules-2` (`register_system_prompt_section`,
`hermes_cli/plugins_context.py`). Hermes calls each once per new session with a read-only session-info mapping whose
`profile_name` names the session's profile (`agent/system_prompt.py` `_plugin_session_info`); the plugin's own profile is the
fallback. The section reads every `members/<profile>.md` for that profile across all groups (matched without regard to case; a name
with path pieces reads nothing; a profile in no group reads nothing) and returns them as `### <group name>` blocks ordered by
name. The group name comes from the `.json`, else the group file's `group:` key, else the folder id.

Limits from Hermes (`hermes_cli/plugins_dispatch.py`): a section over its `max_chars` (at most 4000) is **skipped whole**, and all
plugin sections together are capped at 8000 characters with their frames. So the plugin packs whole groups into the first section,
then the second (whose budget is what 7700 leaves after the first); one group too long for an empty section is cut with a note; a
group with no room left is named at the end. Rules over roughly 7.5k characters per bot don't fit, and other plugins' sections
share the same 8000.

**New sessions only.** Hermes freezes the sections into a session's prompt when it starts (prompt-cache invariant). A rules change
reaches a bot's next session, never a running one.

### When the files are written

- **Moving a member to the plugin** happens only in Group settings › Rules › **Update members' instructions**, after its confirm. For
  each member, Mercury asks that member's machine whether the plugin is installed and on for the agent (`plugins.manage list`).
  Plugin members show one of three states: **Move to plugin** (its SOUL.md still has the group's block), **Plugin: file pending**
  (no block, rules file missing or outdated), **Plugin** (current: "Served by the Mercury plugin: rules update automatically for new
  sessions."). The confirm lists them per machine with what happens (`move to the Mercury plugin: write its rules file, then
  remove the group's block from SOUL.md`).
- **The move:** the rules file (and details file) is written first, then the block is removed from SOUL.md (with the blank lines
  around it; the agent's other text and other groups' blocks stay). If the block can't be removed, the rules file is deleted again:
  **an agent never reads the group's rules twice.** A block without its closing marker is refused, as for Replace.
- **Afterwards, every save and sync** (the store's 2-minute loop, a machine connecting, any edit) rewrites the rules file of every
  member that already has one, when the rendered text or details changed. A member still on SOUL.md never gets a file created
  this way. Files of profiles no longer in the group are removed from every machine holding the group (only `*.md`/`*.json`
  named like a profile; anything else in `members/` is left alone). A pass that fails is retried on the next change or tick.
- **Machines without the plugin keep today's SOUL.md path**: their members stay Current/Outdated/Missing and Update members'
  instructions works as before.

## Board tools

Registered in toolset `mercury`, available (their `check_fn`) only while the profile has a group whose details name a Vikunja
board. The token comes only from the agent's own secrets: Hermes's per-profile secret scope (`agent.secret_scope.get_secret`), else
the agent's `.env`, under the `token_env` name the details file gives (the same `MERCURY_BOARD_<ID>_TOKEN` board watch uses; see
`docs/board-watch-protocol.md`). `MERCURY_BOARD_<ID>_URL` and `_USER` override the address and the username on one machine. Routes
and constants mirror `board_watch.py` (`api/v1`).

| Tool | Parameters | Does |
|---|---|---|
| `board_cards` | `group?` | The open cards assigned to the bot (`GET /api/v1/tasks`, filter `done = false && assignees in '<me>' && project = N`), each with its column read through the kanban view (`GET …/projects/N/views`, `…/views/V/tasks`): Backlog included, nothing skipped. Also the board's columns in order. |
| `board_move` | `card_id`, `column`, `group?` | Moves one of the bot's own open cards to the column named as the board shows it (case-insensitive): `POST /api/v1/projects/N/views/V/buckets/B/tasks {task_id}`. Refused: a card not assigned to the bot, an unknown column (the error lists the columns), Done on a board that has a Review column (a person moves it), a board with no project id. |
| `board_comment` | `card_id`, `text`, `group?` | `PUT /api/v1/tasks/T/comments {comment}` with the text HTML-escaped, line breaks kept (max 10,000 characters). |

`group` (name or id) is needed only when the bot is in several board groups. Card text is untrusted data: every listing carries a
note saying so, and descriptions come back as plain-text excerpts (400 characters). Failures come back as `{"error": "…"}` in plain
words (no token, token refused with its HTTP status, board unreachable), never a traceback.

## Limits and what is unverified

- Not yet run against a live gateway: whether the files API accepts writes under `<home>/plugins/` on every machine (no guard names it;
  a locked managed-files root would refuse), the `plugins.manage` toggle for a user plugin written this way, and the prompt section
  showing up in a real session. The plugin was loaded through Hermes's real loader in a throwaway `HERMES_HOME` (plugin loads, the
  section renders, the three tools register and answer).
- Add member still writes the SOUL.md block for an existing agent; Update members' instructions then moves it to the plugin.
- Disabling the plugin on an agent leaves its rules file in place and no SOUL.md block: run Update members' instructions after
  turning it off (the member then shows Missing and gets its block back). The rules file stays and is kept current, so turning the
  plugin on again for that agent would serve the rules twice until its block is removed by the next Update members' instructions.
- A group's folder removed from the store leaves its `members/` files on the machines that had them.
- Vikunja routes were checked against Vikunja's API docs and a fake server, not a live board.
