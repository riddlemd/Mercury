# Preview pane

A side panel beside the chat for pages, images, PDFs and web addresses. Rules in `Mercury.Core/Preview/`
(`PreviewTargets`, `PreviewPaneState`, `PreviewDirectives`, `PreviewFrame`, `PreviewContent`, `PreviewGatewayEvents`,
`PreviewWatcher`); the pane itself is `PreviewPane.razor`, hosted per window by `PreviewHost`.

## What the reference client does (read from its source, not guessed)

| Behaviour | Reference (`apps/desktop/src`) |
| --- | --- |
| The agent opens a page with the `desktop_preview` tool (`action=open`, `url`, optional `label`; close with `action=close`, `url` empty closes all). The gateway turns it into a `preview.open` `{url,label}` / `preview.close` `{url}` event. | `tools/preview_tool.py`, `tools/open_preview_tool.py`, `tui_gateway/contracts/events.py`; handled in `app/session/hooks/use-preview-routing.ts` |
| The tool normalizes a bare domain to `https://`, `localhost`/`127.0.0.1` to `http://`, leaves paths and schemes; a directory is refused. | `open_preview_tool._normalize_target` |
| An open or close is honoured only for a chat on screen (a background chat must not pull the pane open). | `use-preview-routing.ts` `sessionIsOnScreen` |
| The tool is only equipped in sessions the gateway treats as `desktop`; `preview.open` is emitted through the desktop sink. | `tui_gateway/agent_factory.py` `_gui_surface_toolsets`, `session_notifications.py` `_wire_desktop_sinks` |
| A tab belongs to the chat that opened it and shows only there; a pinned tab shows in every chat. A page opened again navigates the page tab in front; a file opened again fronts its own tab. | `store/preview.ts` `openPreview`, `app/chat/preview-tile.tsx` |
| `::preview{file="…" height="…"}` in a reply renders the HTML file live in a sandboxed `srcdoc` iframe (`sandbox="allow-scripts"`, opaque origin), height measured by the page and clamped 120–1200 (start 280), after the turn settles; a non-HTML file or a failed read falls back to a card with "Open preview". The theme tokens (`--foreground`, `--muted-foreground`, `--accent`, `--border`, `--card`), scheme and font are injected first. | `components/assistant-ui/inline-preview-directive.tsx`, `lib/transcript-directives.ts` |
| A file link / `MEDIA:` line renders a card whose "Open preview" button opens the pane. | `components/chat/preview-attachment.tsx`, `components/assistant-ui/markdown-text.tsx` |
| A local file tab reloads 200 ms after the file changes; a deleted file shows "no longer exists" with a Close button. | `app/chat/right-rail/preview-file-watch.ts`, `preview-error-close.test.tsx` |
| A remote chat's files are read through the gateway (`GET /api/fs/read-data-url?path=&session_id=`); a remote HTML page is shown without scripts (CSP `default-src 'none'`, scripts stripped). | `lib/desktop-fs.ts`, `lib/local-preview.ts` `remoteHtmlPreviewDocument` |

## What Mercury does

- **Opens for**: pages (`.html .htm .xhtml`), images, PDFs, web addresses. Any other file keeps opening in its default app.
- **Triggers**: plain click on a reply's file link / `MEDIA:` card / tool-step file link for those kinds (⌘-click still shows
  in Finder); `::preview{file="…"}` / `::preview{url="…"}` cards (an "Open in pane" button; a page is also drawn live in the
  reply); the agent's `preview.open` / `preview.close` events for the chat in front; the tab bar's toggle, View → Toggle
  Preview Pane (⌥⌘P) and ⌘K "Show/Hide preview pane".
- **Chrome**: a tab strip (close, middle-click close, pinned marker), then an address row with source/page toggle (local pages),
  pin, reload, Show in Finder, open in the default app / browser; a hide button. Width is dragged from the grip (300–900 px,
  double-click resets) and recorded in the layout file; the pane starts folded. Under 900 px it floats over the chat as a sheet.
- **Per window and chat**: each window has its own state. When the chat in front changes, the pane follows 120 ms later (its own render would otherwise add a round trip to the tab switch). Tabs are owned by the chat tab that opened them; closing the chat tab
  drops its unpinned tabs; closing a chat's last tab folds the pane.
- **Live reload**: a file tab on this Mac reloads 200 ms after the file changes (`PreviewWatcher`); a deleted file says so.
- **Remote chats**: a page, image or PDF is read through the machine's `GET /api/fs/read-data-url` (the chat's profile and id
  attached); a remote page runs with no scripts (CSP). A remote address on `localhost` can't be reached from this Mac and says so.
- **Isolation**: a page runs in an `iframe` with `sandbox="allow-scripts"` and no `allow-same-origin` (opaque origin: no
  `parent.document`, no `localStorage`, no Mercury bridge). A web address keeps its own origin unless it is the app's own
  (`app://localhost`). The PDF viewer takes no sandbox.

## Deliberate differences from the reference client

- Plain click on a link opens the pane (the reference client opens it from the card's button). ⌘-click reveals, as before.
- No "Hide" toggle on a card; close from the pane. Tabs aren't saved across restarts (width and fold are).
- `::preview{url="…"}` is Mercury's addition; the reference client reads only `file`.
- `window.hermes.send(prompt)` inside a widget answers `{ok:false,error:"undelivered"}`: Mercury has no hidden-user-turn channel.
- Text, Markdown and code files aren't previewed; neither is the reference client's console, DevTools, annotate, drive and read
  tools, pop-out window, or the reload of a web tab when the agent edits a file.
- A page's sibling files (CSS/JS/images beside it) don't load (`srcdoc`); the cap is 8 MB, not 16 MB.
- Not matched: `preview.restart` / the pane's server-restart button, `preview.read` (the agent reading the pane's page text),
  the SSH forward for a remote `localhost`.

See `docs/riftway-gaps.md` for the two Riftway gaps this runs into (local-network access from the app page; no DOM-anchored
embedded view).
