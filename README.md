<p align="center">
  <img src="docs/assets/banner.png" alt="Mercury, a fast desktop client for Hermes Agent" width="100%">
</p>

<p align="center">
  <a href="LICENSE"><img alt="MIT licence" src="https://img.shields.io/badge/licence-MIT-8d879c"></a>
  <img alt=".NET 10" src="https://img.shields.io/badge/.NET-10-b8b2c4">
  <img alt="Status: early" src="https://img.shields.io/badge/status-early-f59e3b">
</p>

Mercury is a desktop client for [Hermes Agent](https://github.com/NousResearch/hermes-agent), written in C# with
Blazor Hybrid on [Riftway](https://github.com/riddlemd/Riftway). It talks to the same backend as the official
desktop app (the `tui_gateway` WebSocket RPC and the dashboard REST API), so it works with an unmodified Hermes
install, on this machine or on other machines you run Hermes on.

The aim is everything the official desktop app does, in a window that stays quick with many chats and long
transcripts open.

## Features

**Chats and tabs**
- Every chat in its own tab, all kept mounted: switching is instant and keeps scroll position and drafts. Tabs,
  drafts and closed-tab history survive a restart.
- A chats panel grouped by machine and agent, with drag-to-reorder, search, colours and per-chat actions. Messaging
  chats (Matrix, Telegram, webhooks, automations) are folded into their own groups under each agent.
- Command center (<kbd>⌘K</kbd>): jump to any chat, agent or action, and search the contents of every chat on every
  machine.

**Transcript**
- Streaming replies with Markdown, syntax-highlighted code and diffs, Mermaid diagrams, KaTeX math, coloured
  terminal output, and chips for GitHub and Linear links.
- Tool steps grouped under plain-language headers, a changed-files card, and approval and question cards.
- Subagent cards with each child's model, live activity, Steer and Stop.
- Edit and resend, retry a reply, restore a checkpoint, branch a chat from any reply.
- Find in chat (<kbd>⌘F</kbd>) across the whole transcript, including older messages not yet loaded.
- A timeline rail, the last prompt pinned while you scroll, and a context meter with a compaction breakdown.

**Composer**
- Per-chat model and reasoning effort, slash commands, `@` references to files, folders and URLs, attachments by
  picker, paste or drop.
- Redirect, steer or queue while a reply runs, following Hermes's own busy-input setting.

**Agents and machines**
- Several Hermes machines side by side, each with its own agents. Mercury reconnects on its own after a dropped
  connection or sleep.
- Agent pages for identity, model and reasoning, compression, subagent model routes, tools, keys, MCP servers,
  chat apps and archived chats. A right-click menu on each agent offers new chat, rename, colour, duplicate and
  delete.
- Safeguards for messaging chats: Mercury won't post into a Matrix or Telegram thread unless you choose to, and
  shows who actually sent each message there.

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

Development so far has been on macOS. The Windows and Linux runtimes are referenced but not yet tested.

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
