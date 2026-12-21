# Collaboration groups

A **group** is a set of bots, on several machines, working on one project from different machines (say a macOS bot on a
laptop and a Windows bot on a tower), each covering what its machine can do. Hermes already lets bots message each other across machines (`message_agent`; the
message lands in the target's Bot Chat). Mercury's part is to make the group visible and easy to drive: who is in it, how
each member is doing, the shared board, what the members said to each other, and a box to talk to one of them.

Nothing here talks to Hermes except what Mercury already does: it reads each member's Bot Chat through the normal
transcript call and sends through the normal Bot Chat send. It writes a group file in exactly two cases, both a click of
the person's: **Add member** and **Remove from group** (below). Everything else in the file is left byte for byte. The one
place it changes Hermes settings is **Connections** (below), and only after an in-page confirm that lists every change.

## The setting

**Settings › Collab Groups › Groups folder** (moved from Interface; the category also holds the defaults, see
*Settings › Collab Groups* below). A path to a folder; `~` is your home folder. Empty (the
default) keeps the feature off: no section in the chats panel, nothing is read. The value lives in Mercury's own
`layout.json` (key `GroupsFolder`, in Mercury's data folder), never in Hermes's config. The row shows how many groups the
folder holds, or why it can't be read.

## The group file

One markdown file per group, `*.md`, in the folder. YAML front matter, then a markdown body.

```markdown
---
group: Studio
goal: Ship the Studio app on every platform.
repo: acme/studio
members:
  - name: Scribe (mac)
    profile: scribe-mac
    machine: Laptop
    tags: [macos, arm64, metal, docker]
    reach: laptop/scribe-mac
  - name: Scribe Bot
    profile: scribe-bot
    machine: Tower
    tags: [windows, x64, gpu, cuda]
    reach: tower/scribe-bot
---

# Collaboration group: Studio

Rules for the members…

## Board
### Scribe (mac)
- Now: drafting the release notes
- Blocked: —

### Scribe Bot
- Now: —

## Hand-offs
<!-- Newest first. -->
```

| Key | Meaning |
|---|---|
| `group` | The group's name. Missing: the file's name without `.md`. |
| `goal`, `repo` | Shown in the group's header. `repo` as `owner/name` links to GitHub. |
| `members[].name` | The member's name (required). |
| `members[].profile` | The agent's profile name on its machine (required). Matched case-insensitively. |
| `members[].machine` | The machine's label (see below). |
| `members[].tags` | What the member covers, shown as pills under its name (see Member tags). `[a, b]` or a `- a` list. |
| `members[].platforms` | The older free-text form of `tags`: still read (converted to tags) when a member has no `tags`; Mercury drops it from a member only when it edits that member's tags. |
| `members[].reach` | The `message_agent` target other members use (`machine/profile`). Used to recognise exchanges. |

Unknown keys are ignored, so the file can carry whatever the members need. Supported YAML is the small subset above:
mappings, `- ` lists, `[a, b]` lists, `"…"`/`'…'` text, `>` and `|` blocks, `#` comments. A file Mercury can't read still
lists in the panel (marked "can't read this file") and its tab says why, with the line number: no front matter, a front
matter that is never closed, a member with no name or profile, no members, a bad indent.

## Member tags

A member's **tags** say what it covers, so the others know whom to ask for a test on another OS, a CUDA run, a Docker repro.
A tag is a lower-case token (letters, digits, `.`, `+`, `-`; custom ones at most 32 characters). Mercury offers a
vocabulary and takes your own words too:

| Category | Tags |
|---|---|
| Operating system | `windows`, `macos`, `linux`, `android`, `ios` |
| Architecture | `x64`, `x86`, `arm64`, `arm` |
| Hardware | `gpu`, `cuda`, `metal`, `rocm`, `npu` |
| Environment | `docker`, `wsl`, `vm` |
| Custom | anything else, slugged (`my rig` → `my-rig`) |

Order of display and of writing: operating system, architecture, hardware, environment (each in the order above), then custom
tags as entered. `cuda`, `metal` and `rocm` imply `gpu` and add it.

**Free text becomes tags** (`MemberTags.Normalize`), word by word: `linux-arm64 (Docker)` → `linux`, `arm64`, `docker`;
`linux-x64` → `linux`, `x64`; `gpu-cuda` → `gpu`, `cuda`; `Windows 11` → `windows` (a version number right after an OS
is dropped); `Ubuntu 22.04` → `linux`. Aliases: `osx`/`darwin`/`mac`/`Mac OS X` → `macos`; `win`/`windows11` → `windows`;
`amd64`/`x86_64`/`x86-64` → `x64`; `aarch64`/`Apple Silicon` → `arm64`; `i386`/`i686` → `x86`; `armv7l` → `arm`;
`nvidia` → `gpu`, `cuda`; `wsl2` → `wsl`; `virtual machine` → `vm`; `container` → `docker`. A piece of text with no known
word is one custom tag (`build farm` → `build-farm`); unknown words beside known ones are a tag each. Typed text is split
at commas first.

**In the file.** Reading: a member's `tags` wins (even `tags: []`); otherwise its `platforms` is converted through the
normalizer, so older files keep working untouched. Writing: Mercury writes `tags` when it adds a member and when it edits
one member's tags (Group settings › Members). An edit replaces that member's `tags` or `platforms` line (the first of the two,
in place; a block list under it goes too; the other key is removed) and nothing else: no other member is rewritten, and
everything else stays byte for byte (line endings, BOM, comments, unknown keys). A member with neither key gets a `tags:` line after
its last line. Setting the tags a member already reads as is a no-op. `GroupFileEditor.SetMemberTags` re-parses its result and
refuses a change that would alter any other member.

**Suggestions.** The dialog and the member editor offer, as one-click chips, the tags the member's machine supports:
this Mac from the runtime (`RuntimeInformation`), a remote from its gateway's `GET /api/system/stats`
(`hermes_cli/web_routers/status.py`: `os` = `platform.system()`, `arch` = `platform.machine()`, `platform` = `platform.platform()`;
read-only, kept once it answers; a gateway without the route, or unreachable, gives none). Suggested: the OS and architecture
tags, `wsl` when a Linux platform string names Microsoft's kernel, and `gpu` + `metal` for macOS (Metal ships with it).
**Hermes reports no GPU, container or VM**, so `cuda`, `rocm`, `npu`, `docker` and `vm` are never suggested: add them by hand.
Nothing is prefilled: the person picks.

**The tag box** (`TagEditor.razor`, rules in Core `TagEditorState`): chips with an ×, a text box where Enter or a comma adds
what is typed (Enter never submits the dialog) and Backspace on an empty box removes the last chip, a menu of the known tags
matching the typed letters (names and aliases, grouped by category, those already chosen left out), and the suggestion chips.
Member pills (`TagPills.razor`) show the tags small, OS first, in the member strip.

The body is free markdown. Mercury shows it as the group's **Board** (read-only); the members keep their own `### <name>`
sections current.

### Machines

`machine` is matched against the machines in Mercury's chats panel by **label, case-insensitively**. This Mac matches by
its own host name (the short name, `Laptop.local` = `laptop`) or by its label, **This device**. A machine Mercury doesn't
know shows the member as *not connected in Mercury*; a known machine that is down shows *offline*; a machine without an
agent of that profile shows *no agent … on …*.

## What Mercury shows

* **Chats panel › Groups** (above the machines, because a group spans them): one row per group, the members' faces with a
  status dot (green online, pulsing amber working, grey offline/not connected), and a blue dot when a new
  member-to-member exchange arrived since the group was last shown. Absent while the feature is off or the folder has no
  group. The panel's search matches group and member names.
* **The group's tab** (one tab per group, a page, not a chat): header (name, goal, repo), a member strip (name, machine,
  tags as pills, status, **Open Bot Chat**), the **Board** (the file's body; **Edit file** opens it in the default app, and
  Mercury re-reads it when the file changes), the **Conversation**, and a composer.
* **Conversation**: the exchanges *between members only*, oldest first, merged from each member's Bot Chat:
  * what a member sent another with `message_agent` (the same letter card a bot's chat shows, with the answer folded in);
  * a "Message from 🤖 …" that arrived from another member and has no matching send in the loaded part of the sender's
    chat (the same card, marked *Received*).

  A send and its arrival are one item, pointing at both chats. Messages to or from anyone who isn't a member, and your own
  messages, are left out, and no chat but the members' Bot Chats is ever read. Each card links to the Bot Chat (and message)
  it came from. Only the newest ~480 rows of each Bot Chat are read, and again when a member's Bot Chat moves (at most every
  8 seconds): an exchange older than that isn't listed. Your own messages to one member stay out; only your sends to
  **All members** appear (as a broadcast card, below).
* **Composer**: pick a member, type, Send (Enter; Shift+Enter for a new line). The text goes into that member's Bot Chat as
  your own message, exactly as if you had typed it there, and the bot answers there. The member's chat comes forward for
  an instant and the group tab returns. A member that isn't online refuses with the reason; nothing is sent. The list starts
  on the first member and remembers the last choice per group tab for the session.
* **All members** (last in the list, placeholder *Message all members*): the same text goes, at the same time, into the Bot
  Chat of every **online** member, through the same one-member send (no new transport). The group tab stays in front: no
  member's chat comes forward (its tab may open behind). Members that are offline, not connected or missing their agent are
  **skipped and named** under the composer ("Not sent to Far Member (not connected in Mercury)."); a member whose send
  fails is named too. When no member is online, Send refuses with a reason and nothing is sent.
  * *Marker* (Settings › Collab Groups › Messages to members › **Mark messages sent to all members**, default on): each copy
    opens with `[To all members of <group>]` on its own line, so the bot knows everyone got it. Off sends the text alone.

### Broadcast card

Each send to All members is one card in the Conversation ("You to all members", time, "N of M answered"): the text
(clamped, Show all) and a row per member, with one status each:

| Status | Meaning |
|---|---|
| Sending… | that member's send is still going |
| Waiting for answer | the message is in the member's Bot Chat (or sent, not yet read back) and no final reply yet |
| Answered | the member's final reply, first ~3 lines with **Show all** |
| Skipped | not online when sent, with the reason |
| Failed | the send failed, with the error |

A row with a message links to that member's Bot Chat at that message (**Bot Chat ↗**; the chat only while the message isn't
read back yet).

How a row finds its message and answer (Core `BroadcastCards`, pure): the user message in the member's Bot Chat whose text
(with the marker, whitespace squashed) equals what was sent, timestamped no earlier than the send (2 minutes of clock
slack); its answer is the member's **last reply text before your next message** (a reply still streaming is not an answer).

*After a restart* nothing is remembered but the Bot Chats, so cards are rebuilt from them: a message that opens with
`[To all members of <group>]` is a broadcast (even if only one member was online; members without a copy show Skipped, "no
copy in its Bot Chat"), and so is the **same text in two or more members' chats within 2 minutes** (marker messages: 15
minutes, since a busy bot queues the prompt). A single unmarked message to one member is never a broadcast. With the marker
off and only one member online, the send can't be told from a one-member message after a restart. Like the rest of the
conversation, only the newest ~480 rows of each Bot Chat are read.

## Adding and removing members

**Add member** is the dashed chip at the end of the member strip. The dialog is the Agents page's create dialog in the same
style:

1. **Machine**: every machine Mercury lists; one that isn't connected is shown disabled with "Offline".
2. **Existing agent** or **New agent**.
   * *Existing agent*: a drop-down of that machine's agents that aren't already members (same profile on the same machine),
     the **Tags** box, and a box, ticked by default, **Add the group's rules to its instructions (SOUL.md)**. Ticked,
     the group's block (below) is appended to the agent's SOUL through the machine's own soul route, unless its SOUL already
     holds that group's opening marker.
   * *New agent*: created on that machine through its own `POST /api/profiles` (the call the Agents page makes, so it clones
     settings, skills and SOUL from the source agent, or installs the starter skills when blank). Fields: **Name** (default
     `<group>-<machine>`, both slugged; the group part is the file's name without `.md`; this Mac's machine part is its short
     host name), validated like the Agents page plus "already exists on <machine>"; **Clone from** (the machine's agents;
     default: an existing member's agent on the same machine, else `default`); **Tags** (suggested from the machine, not prefilled); **Instructions (SOUL.md)**, prefilled with
     `You are a member of the “<group>” collaboration group, working on <machine>.` and the group block, editable.
3. The create is slow, so it runs on after the dialog is hidden (**Hide**; **Stop waiting** as on the Agents page). A line
   under the member strip shows a hidden one's step and elapsed time, and a failure with **Dismiss**.

The group block is `<!-- collab-group:<slug> -->` + the group file's **rules** + `<!-- /collab-group:<slug> -->`. The rules
are the body up to its `## Board` heading (the board is the members' own notes and would go stale inside an agent's
instructions); a body without a Board is all rules. The marker is how Mercury knows an agent already carries the group's block.

When the agent is ready (or at once for an existing one whose instructions are saved), the member is **written into the
file**: `name` (the agent's display name; a new agent's profile name), `profile`, `machine`, `tags`, `reach`
(`<machine lower-case>/<profile>`), at the end of `members:`, plus an empty `### <name>` at the end of the `## Board`
section when the file has one. `machine` is the machine's label as the chats panel shows it, except for this Mac, which is
written as its short host name: the label "This device" would mean a different machine to every other reader of the file
(the resolver matches this Mac by host name). The write is atomic (a temp file beside it, then a rename); the rest of the
file, including line endings, byte order mark, comments and keys Mercury doesn't know, stays as it was. It is refused, with
the file untouched, when the file changed while the edit was prepared, or already has that member (same profile on the same
machine). The file is checked before an agent is created, so nothing is made for a member the file would refuse. If the
create succeeds but the write fails, the agent exists and the message says to add it with *Existing agent*.

**Remove from group** is on each member chip. It asks inline (no modal): "Only the group's file changes: the agent is not
deleted and keeps its chats." Confirming deletes that member's lines from `members:` and nothing else: its `### name` board
section stays for the people to tidy, and the agent, its SOUL (and any group block in it) are untouched. The last member
can't be removed (a group needs one).

* **Connections** (under the member strip): whether bots on each member machine can message the bots on every other one
  over a Hermes peer link (`hermes peer`, what `message_agent` uses for a `<peer>/<agent>` target). One row per direction
  (`Laptop → Tower`) with a plain status (Linked, Not linked, Wrong address, Key missing, Key refused, Not ready, Offline)
  and its reasons (the first shown, all in the tooltip). Members on a machine Mercury doesn't know are listed apart.
  Each machine is read when the section shows and when a machine connects or drops, never on a timer.
  * **Link machines** opens an in-page confirm listing every change per machine (no key value is ever shown), then runs
    them with progress and re-reads every machine to show the checked result. A target machine that has no API server key
    gets one, one that listens only on itself is opened (`API_SERVER_HOST=0.0.0.0`), member agents get the machine's key in
    their own `.env`, and that machine's gateway is restarted (the confirm warns that running work is interrupted); each
    sender gets `bot_peers.<peer>` and `HERMES_PEER_<PEER>_KEY` in its root profile. A target that is set to listen but
    doesn't answer, or whose address Mercury can't tell, is listed as blocked instead of guessed at.
  * **Test** (per direction) does, from this Mac, the read `hermes peer` does first: the stored address's `/health`, then
    the Bot Chat lookup with the stored key for each member agent. Nothing is sent. A refused key marks the direction
    *Key refused* so the next Link stores the key again.
  * **Unlink** (per direction, confirmed in place) removes the sender's `bot_peers` entry and stored key; nothing on the
    target changes and nothing restarts.
  * The peer name is the peer part of the members' `reach` (`tower/scribe-bot` → `tower`), else the machine label in lower
    case. Protocol, routes and why: `docs/peer-links-protocol.md`. Each step is logged (machine, step, outcome; never a
    value) to `peer-links.log` in Mercury's data folder.
* **Composer hint**: when the chosen member's machine isn't linked to every other machine, a small **Not linked — Set up
  connections** link under the box brings the Connections section into view.

## Group settings (the gear)

The gear in a group's header opens **Group settings** in the same tab (a view with *Back to <group>*, not a modal),
laid out like Mercury's Settings: sections on the left, grouped rows on the right.

* **General**: name (`group`), `goal`, `repo`, saved into the front matter by `GroupFileEditor.SetHeader` (atomic
  write; every other byte stays; a value that already reads the same is left as written). Open file, Reveal in Finder.
* **Members**: machine, reach, state and linked state per member, and a tag box per member (edit in place; each change is
  written at once to that member's `tags` line only); Add member and Remove from group (the same dialog and confirm as before).
* **Connections**: the peer-link section (`GroupConnections`), moved here. The composer hint and the chips' **Not linked
  — Set up connections** button (new on every member chip whose machine isn't linked to all the others) open it.
* **Rules**: the markdown above `## Board`, in a box with a live preview. **Save rules** writes the file
  (`SetRules`; the generated options block is re-appended). **Reset to default** fills the box from the default
  template. Each member shows whether its SOUL block (text between `<!-- collab-group:<slug> -->` markers) is
  **Current / Outdated / Missing** (line endings and edge blanks ignored; unreadable or offline = Unknown).
  **Update members' instructions…** asks in the page first, listing which agents on which machines change; then
  replaces or appends the block through the machine's soul route, one member at a time, re-reading each SOUL
  first; offline members are skipped and named; a block with no closing marker is refused for that member; one
  failure never stops the others.
* **Group options**: new front-matter keys, all optional, unknown keys are kept:

| Key | Values | Meaning |
|---|---|---|
| `leader` | a member's name | the others ask them first about priorities |
| `handoff` | `on`/`true`/`yes`/`1`, else off | work that needs another member's tags (another OS, architecture or hardware) goes to that member |
| `max_exchanges` | positive whole number, blank = none | messages traded before checking with the user |
| `needs_approval` | `[merge, push]`, a dash list or `merge, push` | waits for the user's say-so (merge, push, release, issue, delete, free text) |

On save they are also written into the rules as a short `## Group options` paragraph between
`<!-- collab-options -->` and `<!-- /collab-options -->` (regenerated each time; removed when no option is set), so the
bots read them. `members: []` is allowed: a new group has no members until one is added.

## Settings › Collab Groups

Its own category (app-level, kept in `layout.json` under `Collab`, found by Settings search): Groups folder; **New
group…**; **Rules template** (markdown + preview; `{group}`, `{goal}`, `{repo}`, `{members}`; blank = the built-in
text); **Identity line** for new agents (`{group}`, `{machine}`); defaults for new groups (hand-off, max exchanges,
needs-approval, leader: none / first member) and members (add rules to an existing agent's instructions, clone source:
same-machine member / default agent / none, name pattern `{group}-{machine}`); **Peer links**: *Tailscale address only*
(default) or *All networks (0.0.0.0)*, and *Restart gateways automatically* (off = the confirm has a box).
The template lives in Mercury's settings, not in a file in the groups folder: it is a per-person preference like the
other defaults, needs no file the group store would have to skip, and never travels with the shared groups folder.
**New group** (here and the + on the panel's Collab Groups header): name, goal, repo; writes `<slug>.md` from the
template and defaults, refuses an existing file, then opens the group.

## The panel's rows

Rows reorder by dragging (the machines'/agents' mechanism and threshold); the order is `GroupOrder` (file keys) in
`layout.json`: unlisted groups go last, vanished keys drop on the next save. Right-click, Shift+F10 or the hover ⋯ opens
the row menu: Open, Group settings, Members, Connections, Rules, Group options, Add member…, Link machines… (only when
something is unlinked), Open group file, Reveal in Finder, Move up / Move down, New group…. Nothing destructive.

## Where the code is

New: `GroupOptions.cs` (options, rules block), `GroupTemplates.cs`, `CollabDefaults.cs`, `RulesPush.cs` (SOUL blocks,
check/push), `GroupMenu.cs` (menu items, order); App: `GroupSettings.razor`, `GroupActionsMenu.razor`,
`NewGroupDialog.razor`, `ApprovalPicker.razor`, `SelfCheckCollab.cs`.

`MemberTags.cs` (vocabulary, normalizer, completions, suggestions, `HostSystem`, `TagEditorState`), `HostInfoClient.cs` (the
`GET /api/system/stats` read); App: `TagEditor.razor`, `TagPills.razor`.

`Mercury.Core/Groups/`: `GroupFile.cs` (parser), `GroupStore.cs` (folder + watcher, debounced, no polling),
`GroupResolver.cs` (member ↔ machine/agent, composer rule, unread watch), `GroupTimeline.cs` (merge + transcript read),
`GroupFileEditor.cs` (add/remove a member in the file's text, atomic `GroupFileWriter`), `GroupMembership.cs` (names, clone source,
instructions block, `MemberAddition` = create/save instructions then write).
`Mercury.App`: `GroupsService.cs` (state, reads, sends), `GroupsSection.razor` (panel), `GroupView.razor`,
`GroupConversation.razor`, `GroupComposerView.razor`, `GroupAddMember.razor` (the Add member dialog; its progress card is
the shared `CreationProgress.razor` the Agents page also uses) (the tab). The tab is a `ChatTab` with `Group` set and no session
(`TabStore.OpenGroup`); `ChatHub` never makes a chat session for it.
Peer links: `Mercury.Core/Peers/` (`PeerModel.cs` names and settings, `PeerPlanner.cs` statuses and the plan,
`PeerStateReader.cs` reads + the HTTP probe, `PeerMachineApi.cs` dashboard routes, `PeerLinkExecutor.cs` link / unlink /
test, `PeerConfigText.cs` raw config edit, `MemoryPeerMachine.cs` memory machines for tests and the self-check);
`Mercury.App/GroupConnectionsService.cs` and `GroupConnections.razor`.
