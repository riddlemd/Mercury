# Chat sources, messaging-origin chats and old-chat metadata

How Mercury shows every chat source Hermes desktop shows, what happens inside a chat that belongs to a messaging
room, and what an old chat shows before its agent reports. Sources are Hermes's `apps/desktop/src` (Electron),
`gateway/`, `hermes_cli/web_routers/profiles.py` and `persistence/`.

## 1. Which chats the sidebar read returns

One batched `GET /api/profiles/sessions/sidebar` per profile returns three slices (`profiles.py`
`_sidebar_sessions_payload`). Mercury asks exactly what Electron asks (`app/session/hooks/use-session-list-actions.ts`):

| slice | Electron's parameters | holds |
|---|---|---|
| recents | `recents_exclude = acp,cron,kanban,oneshot,subagent,tool` + every messaging id (`sidebarExcludedSources()`) | the person's own chats (desktop, gui, cli, tui, local, custom sources) |
| cron | `cron_limit=50` (`CRON_SECTION_LIMIT`); the server's implicit `source=cron` | cron runs |
| messaging | `messaging_limit=100` (`MESSAGING_SECTION_LIMIT`), `messaging_exclude = cron` + `LOCAL_SESSION_SOURCE_IDS` | messaging platforms; Electron keeps only `isMessagingSource` rows |

In Electron `acp`, `kanban`, `oneshot`, `subagent` and `tool` rows appear in no slice, so no chat list there shows them
(kanban workers live on the board, subagents in their parent).

**Deliberate difference from Hermes desktop: agent runs are listed.** The person wants insight into everything an agent
does, and Hermes itself treats cron, webhook, push, kanban, tool and oneshot as automated work
(`hermes_cli/sessions_cmd.py` `_AUTOMATED_SOURCES`). Mercury's recents read is unchanged (same `recents_exclude`), but
the messaging slice is asked for the run sources too, in the same single read per profile, so the ETag / 304 handling
of the sidebar route is kept:

* `messaging_exclude = cron` + `LOCAL_SESSION_SOURCE_IDS` minus `acp, kanban, oneshot` (they are no longer thrown away)
* `messaging_sources = <every messaging id>,oneshot,tool,kanban,acp`. `_sidebar_sessions_payload(… messaging_sources …)`
  (`hermes_cli/web_routers/profiles.py:861-864`, slice scope at `:886-887`, route at `:1029-1050`) takes an allow-list, so
  no unknown source (`--source my-script`) takes places in the 100-row slice. An older Hermes ignores the parameter and
  the exclusion still lets the run rows through; one that has no sidebar route at all has no groups, with no error.
* The read's fingerprint (`_sidebar_sessions_fingerprint`, `:379-384`) is the profile stores' file stamps plus the query,
  so a new query changes nothing about conditional reads: unchanged stores still answer 304.
* The four sources share the messaging slice's 100-row window with the platforms; a full slice reads `100+` on the
  groups, as it does for platforms. Every slice uses `min_message_count=1`, so an empty run shows nowhere.

`push` rows already reach the recents list (it is not in `recents_exclude`), so they were never hidden and stay there.

### Sessions no list route returns

* **`hidden`** (`session.create hidden=true`, `session.set_hidden`, `tui_gateway/methods_session.py`): set on a chat the
  person never browses to as a chat: Mercury's own Bot Chat, its live-test and draft probes, and room plumbing
  (`tui_gateway/agent_factory.py` `room_plumbing`, `hosted_room_server_rpc.py`). Every listing route pins
  `include_hidden=False` (`hermes_cli/web_server_sessions.py:505` `_listing_filters`), so no sidebar or list call can
  return them. Mercury leaves them out: the Bot Chat has its own row at the top of its agent, and the rest is plumbing the
  person did not ask for and cannot act on. (A hidden row that is a real person's chat is reachable by id, not by list.)
* **Subagent runs** (`source=subagent`, `parent_session_id` set) are filtered by `exclude_children` in every listing
  (`persistence/sqlite/conversation/_store/sessions.py:157-160`); they appear in a list only when the agent's config has
  `sessions.show_subagents` on (`hermes_cli/session_listing.py:33-49`), and then in the recents slice. Mercury shows such rows
  in a "Subagents" group instead of among the person's own chats. A subagent whose parent is archived or hidden therefore has
  no route that lists it when that setting is off; Mercury cannot show it without patching Hermes.

`MESSAGING_SESSION_SOURCE_IDS` and the labels/colours are in `lib/session-source.ts` and
`app/messaging/platform-icon.tsx`; Mercury's copy is `Mercury.Core.Sessions.ChatSources`. `profiles_usage[p].sessions`
counts with the recents exclusions, so an agent card's count is its own chats only.

Each row carries the stored session columns (`persistence/conversation/sessions.py` `SESSION_ROW_COLUMNS`) minus
`system_prompt`/`model_config`: among them `source`, `model` (the model it last ran on), `chat_type`, `user_id`,
`display_name` and `origin_json`, the gateway's `SessionSource.to_dict()` (`gateway/session.py`):
`{platform, chat_id, chat_name, chat_type, user_id, user_name, thread_id, chat_topic, …}`. `user_name` is who started
the conversation; ids (room, user, thread) are never shown.

## 2. How the panel shows them (the user's pick: concept 2)

Under each agent: its own chats as before, then one folded group per messaging platform (label + badge as Electron,
newest platform first), a "Webhooks" group (webhook-started chats, its own section as in the reference), one group per kind
of agent run in a fixed order (**One-shot**, **Tool runs**, **Kanban**, **Editors** for ACP, **Subagents**), then "Cron jobs" (cron runs; the group id stays `automations`) last. A header shows the count
(`100+` when that slice came back full) and the newest activity. Groups start folded; open groups are saved in
`ShellLayout.OpenSourceGroups` by `profileKey#group` (`gateway/profile` for remotes). Rows keep every row behaviour
(open as tab, menus); dragging reorders within the group only (`chats:<device>/<profile>#<group>`). A messaging row
shows a second line `user_name · Platform #room` (concept 7) built from `origin_json` only. A messaging chat's tab shows
its platform badge. Opening a run row reads its transcript as a Cron jobs row does, and sending is allowed: nothing
there goes out to a room, so the messaging notice does not apply (`ChatSources.MessagingPlatform` is null for them). The
command center's content search includes them (it leaves out only `subagent`).

## 3. Inside a messaging-origin chat

* `gateway/session_ingress.py` builds every inbound turn with `source=live.source`, the stored origin. A
  `prompt.submit` from Mercury into such a chat runs as the original sender (`[name] …` in the agent's context) and the
  reply is posted to the room/thread.
* In a shared room every message is stored as a user row labelled `[Name] text` (`gateway/session.py`
  `label_shared_sender`; Slack: `[Name | Slack user <@id>] text`). Mercury draws such rows, in messaging chats only, as
  that sender's message (left, neutral, `name · Platform`), never as the person's bubble.
* Agent relays (`Message from 🤖 name (@handle): …`, legacy `[Message from agent 'name'] …`) become a quiet
  "Message from name" note in any chat (Electron `AGENT_MESSAGE_RE`, `thread/user-message.tsx`).
* The composer is replaced by a notice: "This chat belongs to the <Platform> conversation <room> (thread). Messages sent
  here go out as <sender> and replies are posted there." with **Continue privately** and **Send anyway** (reveals the
  composer for that chat until the tab closes).
* Continue privately tries `session.mutate {operation:"branch"}` through the latest reply. Hermes branches only chats
  with a local copy policy (`persistence/sqlite/authority/_mutation_publish.py` `branch_in_transaction` reads
  `gateway.local_policy.v1:<id>`, which only local chats have), so for a messaging chat it refuses with
  `runtime_coordination_required`; Mercury then opens a new chat with the same agent whose composer names the
  conversation it continues.
* `ChatSession` refuses any send into a messaging chat (listing source or snapshot `info.source`) unless the person chose
  Send anyway: the prompt bubble shows why and nothing reaches the gateway. A chat that began as a new chat submits only
  to the session its own `session.create` returned.
* Every create, open, bind, submit and refusal writes one line (tab, profile, stored id, runtime id, source; no text) to
  `chat-trace.log` in Mercury's app-support folder (`ChatTrace`, not in headless runs).

## 4. Old chats: model, effort, cache before the agent reports

`session.resume` on a chat whose agent isn't loaded returns the transcript, and for a platform lane an `info` holding
only `desktop_protocol` (`gateway/session_controls.py` `_resume_local_info`), so no model, effort or usage.

* Model: the listing row's `model` until a `session.info` names one (Electron `session-row.tsx` uses `session.model`).
* Effort: `config.get {key:"reasoning"}` with no session (the profile's `agent.reasoning_effort`), shown italic with the
  tooltip "Agent default until this chat reports its own" (Electron shows a spinner while `reasoningEffortPending`).
* Cache: Electron hides the item while `cache_warm_until` is unknown (`app/shell/prompt-cache-statusbar.tsx`). Mercury
  shows Electron's "Cache cold" (and its cold tooltip) when nothing is reported and the chat has been idle longer than
  the longest cache tier Hermes knows (12 h, `agent/prompt_caching.py` `TTL_SECONDS`), when cold is certain.

## 5. The chat-type footer: showing and hiding kinds of chat

A footer fixed to the bottom of the chats pane (the list scrolls above it) holds nine single-letter buttons. Each shows or hides one
kind of non-standard chat group under **every agent on every machine**. The person's own chats, chat folders, the Bot Chat and collab
group chats belong to no kind and are never hidden. Logic: `Mercury.Core/Sessions/ChatKinds.cs` (`ChatKinds`, `ChatTypeFilter`,
`ChatKindBar`, `HoverPopover`); `ChatTypeFooter.razor` only renders it.

| Button | Kind | Source groups (`ChatSources.GroupOf`) |
|---|---|---|
| **M** | Messaging | every messaging platform except `api_server` and `webhook` |
| **A** | API | `api_server` |
| **W** | Webhooks | `webhooks` |
| **O** | One-shot | `oneshot` |
| **T** | Tool runs | `tool` |
| **K** | Kanban | `kanban` |
| **E** | Editors | `acp` |
| **S** | Subagents | `subagent` |
| **C** | Cron jobs | `automations` (cron runs; Hermes desktop names this section "Cron jobs") |

Webhooks and API are messaging sources to Hermes but have buttons of their own, so
they are not under M.

* **States.** Shown: filled, thin ring. Hidden: outlined and struck (`aria-pressed="false"`). M with some platforms hidden and some
  shown: half filled (a diagonal split), so dots keep one meaning, activity. The letters are one size at every pane width (19 × 22 px,
  4 px apart), centred in the footer; all nine fit the pane's minimum width. A wider pane only adds space either side.
* **Tooltip** (the button's `title`): `One-shot · 5 chats · click to hide`, or `… · click to show`. The count is every listed chat of
  that kind across all agents and machines. M's partial state adds `some hidden`.
* **Insight rule.** Hiding never hides that work exists. When a kind is hidden and one of its chats is working or unread, its
  letter carries a dot at the bottom-right (amber and pulsing while something runs, the unread blue otherwise) and the tooltip says
  so: `One-shot · 5 chats · 1 working · click to show`. For M only the hidden platforms' chats count. A shown kind has no dot: its
  rows already show the state. The agent card's own working badge and count are unchanged.
* **M's popover.** Hover M (it stays open while the pointer crosses into it, 250 ms grace, and closes on leaving, Esc or a press
  outside) for a list titled *Messaging*: an **All platforms** row (checked, partial or unchecked), a divider, then one row per
  platform (brand badge, label, chat count, checkbox). A click on a row toggles that platform only. The platforms listed are those
  with chats on any connected machine plus any platform currently hidden, so it can always be switched back on. From the keyboard:
  **ArrowUp** on a focused M opens it with the first row focused (the context-menu key, Shift+F10 and a right-click do the same);
  Up/Down/Home/End move between rows and Esc closes it and returns focus to M. Enter or Space on M clicks M. Opening it closes the
  panel's other menus, and opening one of them closes it.
* **Clicking M.** With any platform shown, hide all of messaging (platforms that turn up later stay hidden too); with all hidden,
  show all. Unticking the last shown platform reads the same as hiding all. Ticking one platform while all of messaging is hidden
  shows only that one.
* **Search.** The chats pane's search respects the toggles: a hidden kind stays hidden, and an agent whose only match is hidden is
  left out. The command center (⌘K) search ignores them and lists every chat.
* **Persistence.** `ShellLayout.HiddenChatKinds` (kind ids `messaging`, `api`, `webhooks`, `oneshot`, `tool`, `kanban`, `editors`,
  `subagents`, `automations`) and `ShellLayout.HiddenMessagingPlatforms` (source ids such as `matrix`) in `layout.json`. Both are
  empty by default, which shows everything. Ids this build does not know are kept in the file and ignored. A file from before the
  footer loads with everything shown.
