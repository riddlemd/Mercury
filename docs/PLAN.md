# Mercury plan

Mercury is a desktop client for [Hermes Agent](https://github.com/NousResearch/hermes-agent), written in C# on
[Riftway](https://github.com/riddlemd/Riftway) with Blazor Hybrid. It talks to the same backend as the official
desktop app: the `tui_gateway` WebSocket RPC and the dashboard REST API.

| Milestone | Done when |
| --- | --- |
| M0 Scaffold | App opens a Riftway window rendering Blazor; `--self-check` passes; unit tests run. |
| M1 Backend | Gateway channel built from the Hermes source ([protocol notes](gateway-protocol.md)); Mercury attaches to the local gateway (`gateway ensure`, starting it if needed) or a remote `hermes serve` by token; self-check proves a round trip. **Done: local (macOS/Linux) and token-mode remotes, with a reconnect supervisor after a dropped socket or sleep. Open: local gateway tickets on Windows (named pipe), which `LocalTicketMinter` refuses today.** |
| M2 Chat | Session list, streaming replies, tool-call cards, send, interrupt, model switch. **Done: window shell (rail, resizable chats panel, tab bar, all tabs kept mounted), chats panel on live data (profiles → sessions, working status, search, load more, live refresh from `sessions.changed`), tab rules (no duplicates, drafts, reopen closed, keyboard shortcuts, restored at launch), transcript with streaming, tool cards, send, queue and interrupt, model picker.** |
| M3 Theming | Theme tokens ported from the official desktop app; light/dark. |
| M4+ Parity | Remaining feature areas, tracked under *Next up* below. |

## Next up

- **Remote gateways** (in progress): done: every token-mode remote in the Hermes home's shared
  `gateway-connections.json` (what the reference client's Settings → Gateways writes) connects beside this device,
  gets its own section in the chats panel (minimize, connecting/offline state, its agents and chats), and its chats
  open, stream and run actions over that machine's connection. An unreachable remote is retried; a refused token is
  not. A dropped socket or a sleep reconnects on its own (1–30 s backoff, stopping on a refused token). Left: a
  Settings → Gateways page to add and edit remotes from Mercury (the registry is read-only here), and browser (OAuth)
  sign-in (`HermesConnections` lists such a remote as unsupported). Protocol notes: [remote-protocol.md](remote-protocol.md).
- **Message actions** (done): a reply's hover bar shows its time, Copy (its markdown text) and Refresh (rerun its
  prompt); a user message shows its time and Restore checkpoint, and clicking it edits it in place (Enter sends,
  Shift+Enter adds a line, Escape cancels). Edit, Refresh and Restore rewind the chat in place on the gateway
  (`session.mutate rewind` by row id, then a plain `prompt.submit` with the turn's files), stopping a running turn
  first and asking before later turns are cut. Code blocks have a copy button; terminal output keeps its colours;
  ```mermaid fences draw as diagrams (Pele, as the reference client) once streamed. A reply's bar also has Branch in
  new chat (the copy opens in its own tab). Left: earlier replies kept as `‹ n/m ›` siblings after a Refresh, Read
  aloud, reactions. Protocol:
  [edit-retry-protocol.md](edit-retry-protocol.md).
- **Attachments** (done, first cut): the paperclip opens the system picker; pasting an image or file, dropping files
  on a chat, or pasting more than 3,000 characters of text adds a chip (thumbnail or kind icon, name, size, ×).
  Images and clips go up as bytes (`image.attach_bytes` / `media.attach_bytes`) and ride `prompt.submit`'s
  `attachments`; other files go through `file.attach` (by path on this Mac, as bytes to a remote) and lead the text
  as `@file:` refs. A message with files always queues (never redirects), a slash command refuses them, and a failed
  staging puts them back in the composer. Sent and stored messages show their files above the bubble (stored images
  read back through `/api/media`, click for full size). The attach menu also takes a URL, `@` in the composer picks
  files, folders and URLs ([composer-refs-protocol.md](composer-refs-protocol.md)), and pages, images and PDFs open
  in the preview pane ([preview-protocol.md](preview-protocol.md)). Left: audio/video players in the bubble, keeping
  chips across a restart. Protocol: [attachments-protocol.md](attachments-protocol.md).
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
