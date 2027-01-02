<p align="center">
  <img src="docs/assets/banner.png" alt="Mercury, a fast desktop client for Hermes Agent" width="100%">
</p>

<p align="center">
  <a href="LICENSE"><img alt="MIT licence" src="https://img.shields.io/badge/licence-MIT-8d879c"></a>
  <img alt=".NET 10" src="https://img.shields.io/badge/.NET-10-b8b2c4">
  <img alt="Status: early" src="https://img.shields.io/badge/status-early-f59e3b">
</p>

Mercury is a desktop client for [Hermes Agent](https://github.com/NousResearch/hermes-agent), built for running
several agents on several machines as one team, mostly on software projects. It is written in C# with Blazor Hybrid on
[Riftway](https://github.com/riddlemd/Riftway) and talks to the same backend as the official desktop app (the
`tui_gateway` WebSocket RPC and the dashboard REST API), so it works with a stock Hermes install, on this machine or on
the other machines you run Hermes on.

Its focus:

- **Multi-agent collaboration.** Collab groups put agents on different machines (a Mac, a Windows tower, a Linux box)
  on one project, with shared rules, a task board, a group chat, and a view of what the agents said to each other.
- **Software development.** Agents get project folders, OpenSpec changes and tasks, changed-files and diff cards,
  and per-machine hand-offs for work that needs a particular OS or GPU.

It also aims to do everything the official desktop app does, in a window that stays quick with many chats and long
transcripts open.

## Features

**Collab groups**
- A group is a team of agents on one project, each covering what its machine can do (OS, architecture, GPU), shown
  as tags. Groups live on the Hermes machines themselves, so every computer running Mercury sees the same ones.
- Shared group rules that Mercury writes into every member's instructions, with templates for new groups and a
  warning when a member's copy would be cut short.
- A group chat, the messages the members sent each other threaded under the message of yours that started them, and
  a box to talk to any member.
- A task board per group (Vikunja), with per-agent bot accounts, card claims so two chats don't take the same card,
  and board news delivered to the agent that owns the card.
- In the left pane, a group row shows how many members are online and who is working, and a warning when a link
  between its machines is broken. Group settings checks and fixes the connections between its machines.
- Messages between agents show as a card naming the sender and its machine, so replies go to the right one.

**Software development**
- A project folder per agent, and its [OpenSpec](https://github.com/Fission-AI/OpenSpec) specs: open changes with
  task progress and checklists, current specs and the archive, read from the project on its own machine. Set up
  OpenSpec asks the agent to install it. A group can read a member's specs and add an OpenSpec section to its rules.
- Changed-files and diff cards, syntax-highlighted code, and approval cards for commands.
- An Overview tab beside the chat with the agent, what needs you, its scheduled jobs, and the files and links from
  the chat. Files from a chat on another machine are read from that machine.

**Chats and tabs**
- Every chat in its own tab, all kept mounted: switching is instant and keeps scroll position and drafts. Tabs,
  drafts and closed-tab history survive a restart, and the window reopens where and how it was left, full screen
  included.
- A chats panel grouped by machine and agent, with drag-to-reorder, search, a footer of letters that show or hide kinds of chat (messaging by platform, API, webhooks, one-shot, tool, kanban, editor, subagent and automation runs), and folders: agent folders on a machine
  and chat folders inside an agent, kept on the machine so every computer sees the same ones. Messaging chats
  (Matrix, Telegram, webhooks, automations) are folded into their own groups under each agent.
- Command center (<kbd>⌘K</kbd>): jump to any chat, agent or action, and search the contents of every chat on every
  machine.
- A notification when a chat needs you in the background (an approval, a question, a finished or failed reply): the
  taskbar button flashes on Windows, and on macOS the Dock icon keeps bouncing until you come back.

**Transcript**
- Streaming replies with Markdown, syntax-highlighted code and diffs, Mermaid diagrams, KaTeX math, coloured
  terminal output, and chips for GitHub and Linear links.
- Tool steps grouped under plain-language headers, a changed-files card, and approval and question cards.
- Subagent cards with each child's model, live activity, Steer and Stop.
- Edit and resend, retry a reply, restore a checkpoint, branch a chat from any reply. A message that didn't go
  through offers Send again, so it never has to be retyped.
- Find in chat (<kbd>⌘F</kbd>) across the whole transcript, including older messages not yet loaded.
- A timeline rail, the last prompt pinned while you scroll, and a context meter with a compaction breakdown.

**Composer**
- Per-chat model and reasoning effort, slash commands, `@` references to files, folders and URLs, attachments by
  picker, paste or drop.
- Redirect, steer or queue while a reply runs, following Hermes's own busy-input setting.
- Plan usage meters in the footer (5-hour and 7-day windows), remembered through throttled reads.

**Agents and machines**
- Several Hermes machines side by side, each with its own agents. Mercury reconnects on its own after a dropped
  connection or sleep, logs every connect and drop, and warns on a machine whose gateway has a problem.
- Agent pages for identity, model and reasoning, compression, subagent model routes, tools, keys, MCP servers,
  chat apps, project folder and archived chats. A right-click menu on each agent offers new chat, rename, duplicate
  and delete.
- One Updates window for every machine: Hermes updates, and the Mercury plugin that every machine needs. **Update
  all** updates every machine at once, restarts each gateway only once its agents are idle, restarts this machine
  last, checks afterwards that everything came back (retrying once if something didn't), and picks up where it left
  off if Mercury is closed mid-update.
- Safeguards for messaging chats: Mercury won't post into a Matrix or Telegram thread unless you choose to, and
  shows who actually sent each message there.

**The Mercury plugin**
- A small Hermes plugin ships with Mercury and is installed on each machine from the Updates window. It carries the
  collab features Hermes doesn't have: group rules files, board card claims, signed agent-to-agent messages with a
  reply address, and keeping Mercury's connection to a machine running. See [docs/mercury-plugin.md](docs/mercury-plugin.md).

## Screenshots

![A chat in Mercury: a reply with a code block, a table, grouped tool steps and a changed-files card, with the chats panel showing two machines, a collab group, an agent folder and a chat folder](docs/assets/screenshots/hero.png)

| | |
| --- | --- |
| ![Command center](docs/assets/screenshots/command-center.png) | ![Overview pane](docs/assets/screenshots/overview.png) |
| The command center (<kbd>⌘K</kbd>) finds chats by title and by content on every machine. | The Overview pane shows the agent, its schedules and the files and links from the chat. |
| ![Collab group conversation](docs/assets/screenshots/group.png) | ![Agent settings](docs/assets/screenshots/agent-settings.png) |
| A collab group's conversation: your message, the messages its agents sent each other, and the answer. | An agent's settings page: name, colour, letter and instructions. |
| ![Light theme](docs/assets/screenshots/hero-light.png) | |
| Mercury follows the system's light or dark appearance. | |

The pictures use an invented demo world; [`scripts/screenshots`](scripts/screenshots/README.md) regenerates them.

## Build and run

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and a working
[Hermes Agent](https://github.com/NousResearch/hermes-agent) install.

```sh
dotnet build src/Mercury.App
dotnet run --project src/Mercury.App --no-build
```

Mercury attaches to this machine's Hermes gateway, starting it if needed. Remote machines are read from the same
gateway connections file the official desktop app writes.

Development is on macOS and Windows. Linux is referenced but not yet tested.

## Tests

```sh
dotnet test tests/Mercury.Tests
```

- `--self-check` opens the window, exercises it (tabs, scrolling, drafts, menus, the command center), prints
  `PASS`/`FAIL` lines and exits with the result.
- `--headless --self-check` runs the same check without showing a window, in a throwaway data folder, so it never
  touches your saved tabs or layout.

## Project layout

| Path | What's there |
| --- | --- |
| `src/Mercury.Core` | Gateway and REST clients, chat and session models, everything testable without a window |
| `src/Mercury.App` | The Riftway host, Razor components, CSS and page scripts |
| `tests/Mercury.Tests` | Unit tests (Given/When/Then) |
| `docs/` | The [plan](docs/PLAN.md), protocol notes for each feature area, and [Riftway gaps](docs/riftway-gaps.md) |

## Licence

[MIT](LICENSE)

Banner: Mercury surface from the MESSENGER global mosaic, NASA/Johns Hopkins University Applied Physics Laboratory/Carnegie
Institution of Washington.
