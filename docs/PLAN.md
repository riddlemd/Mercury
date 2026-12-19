# Mercury plan

Mercury is a desktop client for [Hermes Agent](https://github.com/NousResearch/hermes-agent), written in C# on
[Riftway](https://github.com/riddlemd/Riftway) with Blazor Hybrid. It talks to the same backend as the official
desktop app: the `tui_gateway` WebSocket RPC and the dashboard REST API.

| Milestone | Done when |
| --- | --- |
| M0 Scaffold | App opens a Riftway window rendering Blazor; `--self-check` passes; unit tests run. |
| M1 Backend | Gateway channel built from the Hermes source ([protocol notes](gateway-protocol.md)); Mercury attaches to the local gateway (`gateway ensure`, starting it if needed) or a remote `hermes serve` by token; self-check proves a round trip. **Local done (macOS/Linux); remote token mode written but not yet run against a server; Windows ticket minting and the REST client open.** |
| M2 Chat | Session list, streaming replies, tool-call cards, send, interrupt, model switch. **Done: window shell (rail, resizable chats panel, tab bar, all tabs kept mounted), chats panel on live data (profiles → sessions, working status, search, load more, live refresh from `sessions.changed`), tab rules (no duplicates, drafts, reopen closed, keyboard shortcuts, restored at launch). Next: transcript + streaming in the tab, send, interrupt.** |
| M3 Theming | Theme tokens ported from the official desktop app; light/dark. |
| M4+ Parity | Remaining feature areas, tracked in `docs/PARITY.md`. |

## Next up

- **Remote gateways** (in progress): done: every token-mode remote in the Hermes home's shared
  `gateway-connections.json` (what the reference client's Settings → Gateways writes) connects beside this device,
  gets its own section in the chats panel (minimize, connecting/offline state, its agents and chats), and its chats
  open, stream and run actions over that machine's connection. An unreachable remote is retried; a refused token is
  not. Left: a Settings → Gateways page to add and edit remotes from Mercury, reconnecting after a dropped socket,
  and browser (OAuth) sign-in. Protocol notes: [remote-protocol.md](remote-protocol.md).
- **Message actions** (done): a reply's hover bar shows its time, Copy (its markdown text) and Refresh (rerun its
  prompt); a user message shows its time and Restore checkpoint, and clicking it edits it in place (Enter sends,
  Shift+Enter adds a line, Escape cancels). Edit, Refresh and Restore rewind the chat in place on the gateway
  (`session.mutate rewind` by row id, then a plain `prompt.submit` with the turn's files), stopping a running turn
  first and asking before later turns are cut. Code blocks have a copy button; terminal output keeps its colours;
  ```mermaid fences draw as diagrams (Pele, as the reference client) once streamed. Left: earlier replies kept as
  `‹ n/m ›` siblings after a Refresh, Branch in new chat from a reply, Read aloud, reactions. Protocol:
  [edit-retry-protocol.md](edit-retry-protocol.md).
- **Attachments** (done, first cut): the paperclip opens the system picker; pasting an image or file, dropping files
  on a chat, or pasting more than 3,000 characters of text adds a chip (thumbnail or kind icon, name, size, ×).
  Images and clips go up as bytes (`image.attach_bytes` / `media.attach_bytes`) and ride `prompt.submit`'s
  `attachments`; other files go through `file.attach` (by path on this Mac, as bytes to a remote) and lead the text
  as `@file:` refs. A message with files always queues (never redirects), a slash command refuses them, and a failed
  staging puts them back in the composer. Sent and stored messages show their files above the bubble (stored images
  read back through `/api/media`, click for full size). Left: audio/video players in the bubble, folder and URL
  attach, a file preview pane, keeping chips across a restart. Protocol: [attachments-protocol.md](attachments-protocol.md).
- **Subagent work** (done, first cut): a `delegate_task` call shows as a card in its turn (one row per task:
  status glyph, goal, model and time, a live timer, the child's latest activity), never folded into a step run.
  Live children also sit in a strip above the composer, where each can be steered (`subagent.steer`) or stopped
  (`subagent.interrupt`); a background child stays there after its turn ends, until it finishes. A reopened chat
  rebuilds the card from the stored call (rows "ran in the background", as the reference client shows them). Opening
  a chat re-reads its children (`subagent.list`) and replays their events from the ring, so a child still working
  after a restart shows again; nested children sit under their parent in the strip; each live child's panel has
  Open chat (its own stored session in a tab; also the card's goal) and the live transcript tail (`subagent.tail`,
  every 2 s); a child past its last checkpoint says it won't take instructions. Left: the reference client's
  separate Agents spawn-tree panel; a running child's own chat shows only its goal until it finishes (the gateway
  doesn't stream it there; the tail covers that). Protocol: [subagents-protocol.md](subagents-protocol.md).
- **Bot Chats**: shown as the pinned first row of each bot's card, opened or created on click (`docs/bot-chat-protocol.md`).
