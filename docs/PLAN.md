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
- **Subagent work**: show what delegated subagents are doing inside a turn (the reference client's subagent rows,
  their status and steer box); Mercury shows none of it yet.
- **Bot Chats**: each bot profile's canonical "Bot Chat" (sent apart from the chat list) is not shown anywhere yet.
- **Internal notifications**: gateway-injected rows (`display_kind`, e.g. background-process notices) show as the
  person's own messages; they should be styled or hidden as the reference client does.
