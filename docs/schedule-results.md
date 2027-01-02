# Scheduled-run results (the Hermes Inbox)

A scheduled job's run is a session of its own. Where its result goes is the job's `deliver` target. Hermes files the run
into the profile's **Inbox** when `deliver` is `inbox`, and also when a job an agent created from a `gui` chat that is not
a Bot Chat leaves `deliver` out or sets it to `origin` (`cron/inbox.py`, `default_deliver`). Mercury's chats are created
with source `gui` (`ChatSession`), so "every morning, summarize ..." typed into an ordinary Mercury chat lands there.
Before this feature Mercury never read the Inbox: such results had no unread state, no failed marker and no notice
(board #9). The Scheduled jobs page now lists them under each agent as **Results**, and a new one raises a notice
(board #21). This follows Hermes desktop (`apps/desktop/src/store/inbox.ts`).

## Protocol

Both methods are JSON-RPC on the machine's gateway socket, scoped to the agent with `profile` like every session method
(left out for the launch profile) (`tui_gateway/contracts/canonical.py`, `gateway/session_inbox.py`):

- `inbox.list {profile?, limit}` returns `{items, unread_count, archive}`, newest first. Each item is
  `{session_id, job_id, job_name, delivered_at (unix s), preview, unread, running, failed?}`. `failed` is true only for a
  failed run nobody has replied in; older gateways never send it. The gateway reads only its newest 200 Inbox runs
  (`LIST_MAX`) and counts `unread_count` over that window, so Mercury asks for `limit: 200`.
- `inbox.read {profile?, session_id, read}` marks one run read or unread and answers `{session_id, unread}`. It writes the
  session's own `last_read_at` watermark, shared by every client, so reading a result on the phone clears it here too.
  It needs the `session:control` capability.

Only a gateway with the canonical session authority has these methods. A standalone `hermes serve`, an older Hermes, or
one with `dashboard.sessions: legacy` answers -32601. Mercury then treats the machine as having no Inbox: the Results
sections stay hidden and the machine is not asked again until it reconnects (it may have been updated meanwhile).

## When Mercury reads

`ScheduleResultsService` (Mercury.App) lists every agent of every connected machine:

- when the machine connects with its agents listed (and on every reconnect);
- when the machine says chats changed (`sessions.changed`, only the agents it names; `ChatsService.SessionsChanged`) or
  its jobs changed (`cron.changed`, every agent). A run's finish moves the profile's chats several times, so a burst is
  one read 1.5 s after it settles, and no two event-driven reads of a machine come closer than 5 s;
- at most every 60 s otherwise (`ScheduleResultsService.Backstop`), since not every gateway announces every change;
- when the Scheduled jobs page opens or its Refresh is pressed.

Agents are read one after another, so a machine without the Inbox answers -32601 once and the rest aren't asked. A
failed read keeps the agent's last page and is logged once per outage. A self-check reads no Inbox.

## The Results list

Under each agent on the Scheduled jobs page (`SchedulesPage.razor`), after its jobs, newest first, five at a time
(**Show all N** unfolds the rest). An agent with results but no jobs still gets its section: a one-shot job is gone once
it ran, but its result stays. Each row has:

- an unread dot (and a bolder name), and a **Failed** tag with the failing border for a failed run;
- a **Running** tag while the run is still going;
- the preview (how the run ended) and when it was delivered;
- **Open**: opens the run as an ordinary chat (`ChatOpening.Open`, the chats panel's way) and marks it read. A finished
  Inbox run accepts a reply from a `gui` client, which turns it into a normal chat (`CONTINUE_SOURCES`);
- **Mark read** / **Mark unread** (not while running). The mark shows at once and goes back if the gateway refuses,
  with the reason under the row. A listing that lands while the write runs doesn't repaint the old state.

The agent's header counts its unread results, and the rail's Scheduled jobs button has a dot while any agent has one.
Each machine's section carries `data-inbox`: `listed`, `none` (its Hermes has no Inbox) or `unknown` (not read yet),
so a check can tell an empty Inbox from a missing one.

## Notices

`ScheduleResultsWatch` (Mercury.Core) finds the news between two listings of one agent, as Hermes desktop does: a run
that finishes after the agent's first listing, which is the baseline, so results already there never notify at start or
after a reconnect. A run first seen while running notifies when it finishes; an older run that scrolls into the window
(because a newer one was archived) is not news; a run already read elsewhere needs nobody.

The news goes through `AttentionService` as `AttentionKind.Result` (`docs/notifications.md`): one notice per agent and
listing, titled `<Agent> has a scheduled result`. The body is `<job>: <preview>`, `<job> failed: <preview>`, or for
several `N new results (k failed): <jobs>`. It follows the **An agent finished** switch. Like every notice it shows only
while Mercury's window isn't focused. When it is, the unread dot and the rail mark carry the news. Clicking a single
result opens its run as a chat and marks it read. Clicking several opens the Scheduled jobs page.

## Not done

- Archiving a result (`archive: true` on the list means the gateway leaves archived runs out) is not offered.
- Only the Scheduled jobs page shows results; the agent's routines section on the Agents page doesn't.
