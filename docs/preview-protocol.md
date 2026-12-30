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
- **Overview tab**: the tab bar's Overview button adds a first, non-pinned Overview tab to the chat in front's strip (agent, what needs
  the person, schedules, items; see `chat-items-protocol.md`). It follows chat switches like any tab, closes with its ✕ or the
  button, and the pane folds when it was the chat's only tab.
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
- Text, Markdown and code files aren't previewed; neither is the reference client's console, DevTools, pop-out window, or the reload
  of a web tab when the agent edits a file. The agent's drive, annotate and read tools are answered (see **Agent drive** below), for pages
  from this Mac only.
- A page's sibling files (CSS/JS/images beside it) don't load (`srcdoc`); the cap is 8 MB, not 16 MB.
- Not matched: `preview.restart` / the pane's server-restart button, the SSH forward for a remote `localhost`.

## Agent drive: `drive_preview`, `annotate_preview`, `desktop_preview` read

Read from the Hermes source, not guessed. The tools live in the `desktop_ui` toolset; a session gets it when its source is `gui`
(Mercury's `session.create {source:"gui"}`; a resumed chat sends `source:"desktop"`): `gateway/session_policy.py` (the surface fold-in near
`'desktop_ui' in explicit and source != 'gui'`, ~l.755-786) and `tui_gateway/agent_factory.py::_gui_surface_toolsets`.

### Wire: two server-to-client requests, answered with one string

There is no `preview.drive` notification and no `*.respond` method: both are ordinary JSON-RPC **requests from the gateway to the client**
(a frame with an `id`, which the client answers with the same `id`), like `approval` and `clarify`.

| Request | Params (besides `session_id`) | Sent by | Wait |
| --- | --- | --- | --- |
| `preview.act` | `action` (required) and any of `ref`, `selector`, `text`, `key`, `submit`, `full`, `to`, `amount`, `max`, `allow_shortcut`; for `action:"vault"` a `vault {operation: open, evaluate or close; target; expression}` | `drive_preview` (`tools/drive_preview_tool.py`: `elements click hover type scroll press strobe back forward reload`), `annotate_preview` (`tools/annotate_preview_tool.py`: its `add/hold/remove/clear` go out as `pin/hold/unpin/unpin`), `browser_vault` with `target='preview'` (`tools/browser_vault_preview.py`) | 10 s until the session's client has answered once, then 45 s: `tui_gateway/server.py::_preview_action_request` (l.1027-1090) and the session authority's copy `gateway/local_desktop_ui.py::_preview_action` |
| `preview.read` | `start`, `count` (characters, both optional) | `desktop_preview action=read` (`tools/read_preview_tool.py`) | 45 s: `tui_gateway/agent_callbacks.py::_read_block`, `local_desktop_ui._PREVIEW_READ_TIMEOUT_S` |

Contract entries: `tui_gateway/contracts/server_requests.py` l.298-337 (`ReadRangeRequestParams`, `PreviewActRequestParams`, `ValueResult`).

**Reply shape (both):** the JSON-RPC `result` is `{ "value": "<JSON text>" }`. The tool parses the text (`passthrough_json`) and hands it to the
model after redacting registered vault secrets (`redact_preview_result`). An empty `value` means "nothing there": `drive_preview` and
`annotate_preview` then say "No GUI window answered with a page: no preview tab is open", `read` says no tab answered. An error response from a
window that does not show the chat is a **decline**: code `4404` (`NOT_SHOWN_CODE`) or `-32601`. The request stays open for another attached
window and settles with "No Hermes Desktop window is showing this chat" only when every window declined (`gateway/session_server_requests.py`,
`tui_gateway/server_requests.py`). An unanswered first `preview.act` marks the session's bridge unavailable for 30 s, so a client that can
answer must answer fast. A request is withdrawn with a `request.cancel {id, method, reason: timeout, interrupted or resolved}` event on the tool's
timeout, Stop or session close. The authority sends it with `replay=False`: a reconnecting viewer is not handed an action again.

**Which sessions:** the window showing the chat. The frame carries the session's id, and a window that does not host it declines (the reference
client's `WINDOW_OWNED_REQUESTS`, `app/session/hooks/use-message-stream/gateway-event/server-requests.ts` l.100-130). `preview.act` is also refused
in words (answered, not declined) when the chat is not the one the user is looking at:
`{"error":"The in-app browser only takes actions in the session the user is looking at.","success":false}`. `preview.read` has no such refusal.
A vault frame with an empty `session_id` is `vault.preview.fill` (the Browser bar's key button) writing to the calling socket only
(`tui_gateway/methods_vault.py` l.222-260).

### Reply bodies (the `value`'s JSON)

`drive_preview` / `annotate_preview` (`lib/preview-act/types.ts` `PreviewActResult`): `{success, acted?, error?, note?, url?, title?, elements?, delta?}`.
`elements` is `[{ref, role, label, value?, selector?, disabled?}]`. After the first full inventory of a page the answer is a **delta**
`{same, added?, changed?, removed?, rebound?}` (anything unmentioned is unchanged). Refs are legible (`btn-sign-in`, `inp-your-name`), survive a
re-render (re-bound by id, name, label and landmark) and die on navigation. A click, type, press, hover or scroll answers after a 220 ms settle with a
fresh read. Failures say what to do next ("Unknown element X. Call elements to get current refs.", "X is disabled.", "Refused to press a printable key on BODY…").
`preview.read`: `{kind, url, title, text, start, end, total_chars, path?, note?, surface?, active_tab_id?, tabs?}`, `count` capped at 24 000 characters;
a tab that can't be read answers with its identity and a `note` naming the tool that does read it.

### What the reference client does that matters here

| Rule | Reference |
| --- | --- |
| The agent acts only in the chat the user is looking at; a background turn is told so, never obeyed. | `previewAct`, `isActiveSession` |
| The engine reports secrets as `filled` and never reads a password, hidden, `*key/token/secret/password*` field or `data-secret` node back, in a label, value or the page text. | `lib/preview-secret.ts`, `naming.ts` `valueOf` |
| Real input (`sendInputEvent`) where the pane is an Electron `<webview>`; otherwise the engine's synthetic events. A browser-hosted frame is opaque: it publishes no channel at all. | `preview-drive-channels.ts`, `preview-act.ts` |
| A keystroke loop stops when the request is withdrawn (`request.cancel` or Stop). | `preview-typing-abort.ts` |
| Vault login fill runs through `preview.act {action:"vault"}` to a page the renderer pinned; a vault picker and a "use my real browser profile" consent dialog sit in the Browser bar. | `preview-vault*.ts(x)`, `real-profile-consent-dialog.tsx` |

### What Mercury does

- **Routing.** A `preview.act` / `preview.read` frame for a session reaches the chat's `ChatSession.Bridge` (`Mercury.Core/Preview/WindowBridge.cs`), which runs the
  window's `PreviewDriver` and answers the frame's id with `{value}`. A chat with no handler (no window shows it) is declined with `4404`. `request.cancel` for the
  id cancels the work, and a frame answered after its cancel is dropped. `GatewayChannel.DeclineServerRequestAsync` sends the error frame.
- **Rules** (`Mercury.Core/Preview/PreviewDriver.cs`, `PreviewDriveReply.cs`, `PreviewDriveRequest.cs`, unit-tested): only the chat tab in front is acted on
  (wording as above), the tab in front for that chat is the target, `reload` reloads the pane's tab, `vault` is refused, an unknown verb is named. A page's answer
  is passed through (its `about:srcdoc` address replaced by the page's own path); a page that goes silent after an acting verb counts as navigated away; a read of
  the tab in front returns the reference shape (text windowed, 24 000 cap, tabs listed when more than one).
- **Page side** (`wwwroot/js/preview-drive.js`): a page from this Mac is written into `srcdoc` with the engine (a port of the reference client's act engine: legible refs,
  deltas, re-binding, visibility, secrets, overlay marks for pin/hold/strobe and a cue for each action) and the frame's own token. The pane marks the iframe
  (`data-pv-frame`, `data-pv-token`); the app page posts one command and waits for the engine's reply. Both sides check the message's source window and token. The sandbox stays
  `allow-scripts` with no `allow-same-origin`: the frame is still opaque, and the self-check proves the app can't reach the frame nor the frame the app.
- **Settle, timeouts.** Each acting command waits 220 ms for the page to react, then re-reads (delta). The pane waits up to 3 s for a fresh frame's engine and 6 s for an
  answer, inside the gateway's 10 s probe, so the first call is never the one that marks the bridge unavailable.

### Supported and skipped

| Reference behaviour | Mercury |
| --- | --- |
| `elements` (with `max`, `full`), `click`, `hover`, `type` (`submit`), `press` (`allow_shortcut`), `scroll` (`amount`, `to`, by ref), `strobe`, `reload`, `back`, `forward` | Yes, for a page from this Mac, with synthetic events (no real pointer: a `:hover`-only menu or a trusted-input check won't react; an `<option>` click selects it directly; Enter on a button or in a form field is given its default action). `back` and `forward` use the frame's own history. A sandboxed page can't submit a form (no `allow-forms`), as for the user |
| `annotate_preview` `add`, `hold`, `remove`, `clear` | Yes: marks follow their element on scroll, vanish with it, and a navigation clears them |
| `desktop_preview action=read` | Yes for a page from this Mac. A web address answers its identity with `surface:"iframe"` and a note naming `web_extract` (as the reference client's browser-hosted mode does); an image, a PDF or the source view answers "File preview — read the file itself with read_file" |
| A web address (`https://…`) | **Not driven**: it keeps its own origin in a cross-origin frame, so Mercury can't inject the engine. Refused in words. Riftway has `WebFrameMain.ExecuteJavaScriptAsync` (not tried) as a possible route |
| A page from another machine | Not driven: it runs with no scripts (CSP) by design |
| Vault login fill (`action:"vault"`, `vault.preview.fill`) | **Gap**: refused (`success:false`) with the vault's own "could not complete" wording. It needs a pinned page target and a vault picker in the pane; Mercury has neither. A session-less vault frame (the Browser bar's button) is declined |
| Real-profile consent dialog | Not applicable: Mercury has no Browser tab that uses the user's Chrome profile |
| Console and DevTools panel | Not among the agent's tools (a user surface); not built |
| Real mouse and keyboard input; typing-loop abort | Not available (no trusted-input channel into a frame); typing is one atomic value set, so there is no loop to abort |
| Pop-out Browser window forwarding | Not applicable |
| The reference `ties` rule (a label or hint that mirrors a password field's contents) | Simplified: a secret control's value is never read, nor any text, label or attribute that repeats it, nor is it left in the page text; mirrors through a label elsewhere are caught only by the page-text pass |

See `docs/riftway-gaps.md` for the two Riftway gaps this runs into (local-network access from the app page; no DOM-anchored
embedded view).
