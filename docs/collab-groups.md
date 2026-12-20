# Collaboration groups

A **group** is a set of bots, on several machines, working on one project from different platforms (say a macOS bot on a
laptop and a Windows bot on a tower). Hermes already lets bots message each other across machines (`message_agent`; the
message lands in the target's Bot Chat). Mercury's part is to make the group visible and easy to drive: who is in it, how
each member is doing, the shared board, what the members said to each other, and a box to talk to one of them.

Nothing here talks to Hermes except what Mercury already does: it reads each member's Bot Chat through the normal
transcript call and sends through the normal Bot Chat send. It never writes group files except through the person's own
editor.

## The setting

**Settings › Interface › Collaboration groups › Groups folder.** A path to a folder; `~` is your home folder. Empty (the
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
    platforms: [macOS, linux-arm64 (Docker)]
    reach: laptop/scribe-mac
  - name: Scribe Bot
    profile: scribe-bot
    machine: Tower
    platforms: [Windows, linux-x64]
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
| `members[].platforms` | Shown under the name. `[a, b]` or a `- a` list. |
| `members[].reach` | The `message_agent` target other members use (`machine/profile`). Used to recognise exchanges. |

Unknown keys are ignored, so the file can carry whatever the members need. Supported YAML is the small subset above:
mappings, `- ` lists, `[a, b]` lists, `"…"`/`'…'` text, `>` and `|` blocks, `#` comments. A file Mercury can't read still
lists in the panel (marked "can't read this file") and its tab says why, with the line number: no front matter, a front
matter that is never closed, a member with no name or profile, no members, a bad indent.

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
  platforms, status, **Open Bot Chat**), the **Board** (the file's body; **Edit file** opens it in the default app, and
  Mercury re-reads it when the file changes), the **Conversation**, and a composer.
* **Conversation**: the exchanges *between members only*, oldest first, merged from each member's Bot Chat:
  * what a member sent another with `message_agent` (the same letter card a bot's chat shows, with the answer folded in);
  * a "Message from 🤖 …" that arrived from another member and has no matching send in the loaded part of the sender's
    chat (the same card, marked *Received*).

  A send and its arrival are one item, pointing at both chats. Messages to or from anyone who isn't a member, and your own
  messages, are left out, and no chat but the members' Bot Chats is ever read. Each card links to the Bot Chat (and message)
  it came from. Only the newest ~480 rows of each Bot Chat are read, and again when a member's Bot Chat moves (at most every
  8 seconds): an exchange older than that isn't listed.
* **Composer**: pick a member, type, Send (Enter; Shift+Enter for a new line). The text goes into that member's Bot Chat as
  your own message, exactly as if you had typed it there, and the bot answers there. The member's chat comes forward for
  an instant and the group tab returns. A member that isn't online refuses with the reason; nothing is sent.
  *Broadcast to every member is a later step:* the selector shows **All members** disabled.

## Where the code is

`Mercury.Core/Groups/`: `GroupFile.cs` (parser), `GroupStore.cs` (folder + watcher, debounced, no polling),
`GroupResolver.cs` (member ↔ machine/agent, composer rule, unread watch), `GroupTimeline.cs` (merge + transcript read).
`Mercury.App`: `GroupsService.cs` (state, reads, sends), `GroupsSection.razor` (panel), `GroupView.razor`,
`GroupConversation.razor`, `GroupComposerView.razor` (the tab). The tab is a `ChatTab` with `Group` set and no session
(`TabStore.OpenGroup`); `ChatHub` never makes a chat session for it.
