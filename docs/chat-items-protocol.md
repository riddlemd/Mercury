# Chat items (the Overview tab's Items section)

The Items section of the preview pane's Overview tab lists the files, images and links the agent made or found in the current
chat. Its source is Hermes desktop's "chat items" index (`apps/desktop/src/app/chat/items/`); the layout follows the redesigned
Overview (`app/redesign/overview-pane.tsx`), where Items are a section of one tab rather than a separate pane.

## Where the items come from

There is **no gateway route** for items. Hermes desktop derives them on the client from the chat's transcript:

| Section (tab) | Source in Hermes desktop | Mercury |
|---|---|---|
| Library (`artifacts`) | `store/artifacts.ts` registry: fenced blocks in assistant text that `lib/artifact-detect.ts` `detectArtifact` calls an HTML page, a large SVG or long code. One artifact per (kind, language, title) slug; a changed block is a new version (max 20 versions, 24 artifacts). | `ChatItemArtifacts` scans the assistant text parts of the loaded transcript. |
| Files (`files`) and Web (`web`) | `store/item-index.ts` reads the chat's stored messages (`GET /api/sessions/{id}/messages`, assistant and tool rows) and runs `app/artifacts/artifact-utils.ts` `collectArtifactsForSession`; images and files go to Files, `http(s)` links to Web. Newest first, capped at 400 per chat. | `ChatItemScanner` ports `collectArtifactsForSession` and scans the assistant text and tool results of the loaded transcript (all older pages are loaded first). |
| Routines | the chat's agent's cron jobs (`useAgentRoutines`) | **Not shown**: it is not a page, file or link the chat made, and needs the cron API. |

What the scanner reads (port of `artifact-utils.ts`):

* assistant text: `MEDIA:` tags (explicit deliveries, any extension), `![](x)` images, `[t](x)` links (a web link or
  a `#media:` link always; a local path only when its line says it was made), bare `https?://` URLs with a known
  file/image extension or any URL, bare paths only when the line before the path says created/wrote/saved/
  generated/exported/rendered/produced.
* tool results: a producer tool (`create`, `download`, `export`, `generate`, `render`, `save`, `speech`, `tts`,
  `write` in the name) has all of its text scanned as produced; a `terminal` result is read field by field
  (`output`/`stdout`/`path`); any tool's strong keys (`media_tag`, `saved_to`, `files_created`, …) count; `browser_vision`
  reports `Screenshot path:`.
* dropped: pip downloads and caches (`.whl`, `pip` cache dirs, package-index dists) unless explicit.
* identity: `file://`, doubled slashes and `.`/`..` resolve, so one file is one row; first sighting wins.
* kinds: `data:image/` or an image extension is an image, a path is a file, anything else is a link.

Mercury differences: a stored tool row often lacks its result (see the chat transcript notes), so a file only a
tool result named can be missing until its result is in the transcript; remote chats list their items but a file on
another machine can't be opened here (same rule as `FileLink`).

## The Overview tab

Mercury has no separate Items panel. The tab bar's **Overview** button (grid icon) opens the preview pane on an Overview tab, always
the first tab of the chat in front, and scrolls its Items section into view; pressing it again while Overview is in front closes the
tab (the pane folds when that was the only tab). Overview is not a preview target: it is never pinned and is not saved. Whether it is
open is remembered per chat for the run (`PreviewPaneState`), and every chat starts with it closed, as in Hermes desktop
(`store/overview-pane.ts`, `app/chat/items/chat-items-pane-id.ts` `revealChatItems`). The rules live in
`Mercury.Core/Preview/PreviewPaneState.cs` (strip order, toggle, per-chat state) and `Mercury.Core/Overview/OverviewModel.cs`
(status word, section order, item filters, schedule rows); `OverviewTab.razor` only draws them.

Sections, top to bottom (each carries `data-section`):

* **agent**: orb, the agent's name, the machine's name when it is not This device, and a status word with a dot: Waiting on you
  (an approval or question is pending), else Working (a turn, subagent or background process runs), else Idle.
* **needs** (only while something waits): this chat's pending approvals and questions; **Review** scrolls to the card in the
  transcript and focuses it.
* **schedules**: the agent's jobs from `GET /api/cron/jobs` (the Scheduled jobs page's own read), each with its next run and a
  pause/resume switch (`POST /api/cron/jobs/{id}/pause|resume`); a link opens the Schedules page (not offered in a chat's own
  window). A machine that is offline or whose cron route fails shows one line naming the machine, never the error.
* **items**: a count, filter chips All / Files / Links / Images (only kinds present), and rows of icon, title and a short tag
  (file extension or "LINK"), newest first. A page, image or PDF opens as a preview tab beside Overview
  (`PreviewHost.OpenFromPage`); any other local file opens in its app; a link opens in the browser. Empty: "Files from this chat
  show up here". The Library kind (pages and code the chat made, the old panel's Library tab) is not listed here; the Library page
  still shows it and opens it in `ChatArtifactViewer`.

The old panel's wording ("See all", tabs All / Library / Files / Web) and its splitter, hide button and header went with it.
