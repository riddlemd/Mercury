# Command center (⌘K)

Mercury's palette: one box for chats, agents, actions and full-text search of chat contents. Reference client: its
global palette (`app/command-palette/index.tsx`, opened by `nav.commandPalette`, `mod+k` / `mod+p`): placeholder
"Search sessions, views, and actions", rows graded exact > prefix > whole word > word prefix > substring > scattered
words > keyword-only, groups ordered by their best row, ranking in React with the list handed pre-ordered to cmdk.
Mercury's grading is `FuzzyMatcher` (same grades, plus a loose abbreviation grade below them).

## Titles and actions: no gateway call
Rows are built once when the palette opens from the chats panel's catalogs (`PaletteCatalog.Build`) and filtered in
memory on each keystroke. Recents (nothing typed) leave out cron and webhook runs, as the panel's own list does.
Actions are only what Mercury has: New chat, New chat with an agent, Agents, Settings, chats-panel toggle, Reopen
closed tab, Stop response, Archived chats (an agent's page, area `archive`, panel `archived-chats`), Reconnect a machine
(`GatewayService.Nudge`). Mercury follows macOS for light/dark, so there is no theme action.

## Content search
`GET /api/sessions/search?q=<text>&limit=<n>&profile=<agent>&exclude_sources=subagent`

- Hermes: `hermes_cli/web_routers/sessions.py` `search_sessions`; the reference client's `searchSessions` in
  `apps/desktop/src/api/sessions.ts` (debounce 200 ms, `app/chat/sidebar/use-server-session-search.ts`).
- Profile-scoped: without `profile` the gateway searches only its launch profile, so Mercury asks once per agent of each
  machine (local: the ticket is minted for that agent's home; remote: token + `?profile=`).
- Answer `{results:[{session_id, lineage_root, profile, title, snippet, source, role, model, last_active,
  session_started, archived, ...}]}`: one row per conversation (compression chains collapse onto the live tip), id
  matches first, then message text (FTS5, prefix wildcards), then titles. `snippet` wraps matched words in `>>>`/`<<<`.
- No message id comes back, so the transcript cannot be scrolled to the match; a hit opens its chat (the palette's
  footer says so).
- `exclude_sources` keeps only child sessions out (they show in their parent chat's subagent cards); every source Mercury
  lists in a group (cron, messaging, one-shot, tool, kanban and editor runs) stays searchable and carries its badge.
- Per machine: offline ones are skipped (and named), a slow one times out after 8 s without holding the others, a newer
  query cancels the older and discards its late answer (`ContentSearch`).
