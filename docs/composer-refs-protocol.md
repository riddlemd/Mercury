# Composer references: `@` menu and Add URL

How the reference client (Hermes desktop) lets a person point the agent at files, folders and links from the composer,
and what Mercury sends. Read from `apps/desktop/src/app/chat/composer/` (`trigger-popover.tsx`,
`hooks/use-at-completions.ts`, `hooks/use-composer-trigger.ts`, `text-utils.ts`, `path-refs.ts`, `url-dialog.tsx`,
`hooks/use-composer-url-dialog.ts`, `context-menu.tsx`), `components/assistant-ui/directive-text.tsx`,
`components/assistant-ui/reference-kinds.ts`, the owner's `gateway/session_complete_path.py` and the shared listing in
`tui_gateway/methods_complete.py`. Live-checked against the local owner in a hidden chat.

## 1. `complete.path` (the `@` listing)

- Owner dispatch: `gateway/session_controls.py` registers `complete.path` → `gateway/session_complete_path.py`.
- Params: a closed set `{session_id, profile, word, cwd}`, every value a string (anything else is `invalid_params`).
  `cwd` is accepted but **ignored**: the root is the session's frozen policy cwd. Mercury does not send it.
- No `session_id` (a new chat with no session yet) or an empty `word` answers `{items: []}`; an unknown session is
  `not_found`. A session whose terminal backend is remote or sandboxed answers `{items: []}` (completion is advisory).
- `word` is what follows the typed `@`, with the `@`: `@` (root), `@src/ma`, `@file:src/`, `@folder:`. A bare starter
  name asks for its listing: the client sends `@folder:` for a typed `@folder` (`use-at-completions.ts` `fetcher`).
- Answer: `{items: [{text, display, meta}]}`, at most 30 rows.
  - Bare `@`: directive hints (`@diff`, `@staged`, `@file:`, `@folder:`, `@url:`, `@git:`), then agent mentions
    (`@<profile>`, meta "agent profile"), then plugin `@<prefix>:` providers.
  - `@file:`/`@folder:` scope lists that kind only (dot entries included); `@<word>` (2+ chars, no `/`) is a fuzzy
    basename search over the repo, profiles ranked above files; anything with a `/` lists that folder.
  - `text` is the full reference, e.g. `@file:src/main.ts`, `@folder:apps/desktop/` (folders end in `/`).
- An empty answer or a failure falls back to the starter rows (`@file:` … `@git:`, filtered by prefix of what is typed).

## 2. Picking a row (what goes into the draft)

- `@kind:value` rows insert `@kind:` + the value **always quoted** (`quoteRefValue`: backticks, else `"`, else `'`):
  `@file:`src/main.ts``. The reference client commits a chip whose serialized text is exactly that
  (`rich-editor.ts refChipHtml`), so a sent message carries the quoted form. A space follows unless one is already there.
- Starters (`@file:`, a plugin's `@web:`) go in as typed and keep the menu open to browse.
- `@diff`, `@staged`, `@<agent>` go in as written.
- Tab on a folder walks into it: the token becomes the bare `@[scope:]path/` and the next listing is that folder's.
  Backspace inside a browsed path drops the last folder, then the scope (`ascendTriggerPath`).
- Row label: `refChipLabel` — a link's host+path (no `www.`, no trailing `/`), a path without a leading `./`.
- Trigger: an `@` at the start or after whitespace, up to the caret, no whitespace or second `@` in the token
  (`AT_TRIGGER_RE`). Lookups wait 60 ms of quiet; only the latest answer paints.

## 3. Sending

- Text goes as typed. Before any send route, bare `@path` tokens holding a `/` (a folder walked into and never
  committed) are promoted to `@folder:`/`@file:` + quoted path (`path-refs.ts pathifyRefs`); tokens inside a reference
  and handles without `/` are left alone. Mercury: `ComposerRefs.Pathify` in `ChatSession.SendAsync`.
- The gateway's `REFERENCE_PATTERN` (`agent/context_references.py`) accepts backtick/double/single-quoted values, then
  inlines each file under `--- Attached Context ---` (or a `--- Context Warnings ---` line when it can't).

## 4. Add URL (attach menu)

- The attach menu's "URL…" opens "Attach a URL" — "Hermes will fetch the page and include it as context for this
  turn.", placeholder `https://example.com/post`; Attach is enabled only for a full link (`^https?://`, case-insensitive),
  with the hint "Include the full URL, e.g. https://…" otherwise. Escape or Cancel closes.
- Submit adds a composer chip (`addContextRefAttachment`): kind `url`, label = the link, ref
  `@url:` + `formatRefValue(url)` (quoted only when it holds a space, bracket or quote). The same ref twice is one chip.
- On send the ref leads the text like a file attachment's ref: `@url:https://example.com/post\n\nwhat was typed`.
  Nothing is uploaded; the gateway fetches the page. A stored turn's leading `@url:` line reads back as a link chip.
- Mercury's menu has Files… and URL… plus the tip "Tip: type @ to reference files inline."; the reference client's
  Folder…, Images…, Paste image and Prompt snippets entries are not built yet.

## 5. Up-arrow recall and the shared prompt history

- Up on the composer's first line steps back through this chat's own messages (loaded rows and this session's sends,
  commands included; `ChatSession.PromptHistory`), Down steps forward, Escape or Down past the newest brings the draft back.
- Past the chat's oldest message, Up goes on into the owner's shared prompt history: `prompt.history.list {profile?}` →
  `{entries: string[]}` (newest first, unique, at most 1000, each at most 2000 chars; `<profile home>/.hermes_history`,
  the file the classic CLI and the TUI complete from; `tui_gateway/contracts/canonical.py`,
  `gateway/session_prompt_history.py`). It is asked once per recall (the first Up past the chat's own history), cached per
  machine and profile for the connection (`SharedPromptHistory`), re-read at most once a minute as the reference
  client's `prompt-history.ts` does, and the chat's own entries are left out.
- After each send from the composer, what was typed goes to `prompt.history.add {text, profile?}` → `{ok, remembered}`,
  so the CLI, the TUI and Mercury's other chats recall it. `remembered: false` (a credential shape; the owner keeps it out
  of the file) keeps it out of the cache too. Nothing is added while the machine is reconnecting or from a hidden
  (self-check) chat.
- Owner only: a peer or bot login is refused (`permission_denied`), and an older gateway answers -32601. Either way
  recall stays per-chat for that connection, silently; a new connection asks again.

