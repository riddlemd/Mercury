# Chat items panel

The panel lists the pages, files and links the agent made or found in the current chat. It copies Hermes desktop's
"chat items" pane (`apps/desktop/src/app/chat/items/`).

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

## The panel

* Wording (`chat-items-copy.ts`, en): pane "Items"; tabs All / Library / Files / Web with counts; "See all {section}"
  / "See all N" after 3 rows in All; Library intro "Pages, graphics and long code made in this chat. A new version of
  the same piece stays in one card."; empty "Nothing here yet" over "Pages, files and links the agent makes or finds
  in this chat show up here." (no chat: "Open a chat to see what it made."); kinds "Interactive page", "Graphic",
  "Code"; version "v2".
* Rows: Library = icon, title, `Kind · vN · time`; Files = thumbnail (image) or file icon, name, `TYPE · time`; Web =
  globe, title (URL slug title), `host · time`. Time is `fmtDayTime` (day, month, clock).
* A library row opens inside the pane (back button "All items"): an HTML page in a sandboxed frame, an SVG as an
  image, code as text. A file opens in the preview pane when it is a page/image/PDF (`PreviewHost.OpenFromPage`),
  otherwise in its app (`Riftway.Shell.OpenPathAsync`); a link opens in the browser.
* The pane keys on the chat in front: another chat starts on All with nothing open.
* Hermes desktop puts it in the right rail beside the preview; Mercury draws it as a right-hand pane beside the
  preview pane, opened from a toggle in the tab bar.
