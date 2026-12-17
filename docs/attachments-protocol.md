# Attachments protocol (canonical session-authority wire)

How the Hermes desktop (Electron) reference client sends file and image attachments, and how a Mercury client should do it. All paths are relative to the `hermes-agent` repo. Derived from source reading only; no live gateway was exercised and no prompt was sent.

Short version: on the canonical wire `prompt.submit` takes `attachments: [{path, mime}]`, but that is **only** for images and audio/video clips already staged in the gateway's image cache. Every other file goes through a separate `file.attach` RPC that returns an `@file:` ref, and that ref is put in the prompt text.

## 1. How a prompt carries attachments (canonical wire)

There are three channels:

| Kind | Staging step | What goes in `prompt.submit` |
|---|---|---|
| Image (png/jpeg/gif/webp) | `image.attach_bytes` RPC, or REST `POST /api/chat/image-upload` | `attachments[]` entry `{path, mime}` |
| Audio / video clip | `media.attach_bytes` RPC, or REST `POST /api/chat/media-upload` | `attachments[]` entry `{path, mime}` |
| Any other file, folder, URL | `file.attach` RPC (`session_id` + `path` or `data_url`) | An `@file:<ref>` line prepended to `text` |

**`prompt.submit` params** (`tui_gateway/contracts/canonical_sessions.py:262` `CanonicalSubmitParams`; allowed-key check `gateway/session_controls.py:1017`):
- Required: `session_id`, `text`.
- Required in practice: `submission_id` or `input_id`. Without one the gateway refuses with `invalid_params` (`session_controls.py:1023`).
- Optional: `attachments`, `queued`, `profile`, `finite`, `unattended`, `surface`, `voice_*`, `interrupted`, `display_kind` (only `"hidden"`), `title_preview`, `turn_author`, `api_text`, `model_override`, `clarify_batch`.
- Any other key gives `invalid_params`.
- `attachments` is `list[CanonicalAttachment]`, where `CanonicalAttachment = {path: str, mime: str}` (`canonical_sessions.py:237`). Each item must have exactly those two keys, no more and no fewer (`gateway/session_ingress_media.py:166`).
- The same field exists on `prompt.replace_queued` (`canonical_sessions.py:312`).
- Result is `AdmissionStatus`, a receipt (`CanonicalSubmitResult` in `apps/shared/src/gateway-contract.openrpc.json`).
- The reference client builds the field as `{path: attachment.path, mime: attachment.mime}` for each staged image or clip, and omits it when there are none (`apps/desktop/src/app/session/hooks/use-prompt-actions/submit.ts:1236-1245`).

**Admission rules** (`session_ingress_media.py:158-200`, called from `gateway/session_authority.py:1028`):
- 1 to 10 items. An empty list, or more than `_ATTACHMENT_LIMIT = 10` (`:136`), gives `invalid_params`.
- `mime` must be `image/png`, `image/jpeg`, `image/gif`, `image/webp` (`:135`), or start with `audio/` or `video/` (`:155`).
- `path` must be absolute, and its resolved parent must be exactly the profile's image cache directory (`get_image_cache_dir()`, `:170-174`). A client cannot name an arbitrary host path.
- A path with a hardlink count other than 1, or one that is not a regular file, is refused (`:298`, `:327-334`).
- At admission the gateway copies the bytes into an immutable content-addressed store, `native-inputs/<sha256>/<name>` (`capture_native_media`, `:337`). The row stores `attachments_v1: {media: [{path, sha256, size}], media_types: [...]}`.
- Retries are idempotent by `submission_id` and content digest (`:176-199`).
- Total size is bounded by `gateway.max_inbound_media_bytes` across the whole admission, default 128 MiB (`gateway/platforms/base.py:503`, `:506`; `session_ingress_media.py:341`).

**Is the separate RPC canonical?**
- Canonical (handled by the authority): `image.attach_bytes`, `media.attach_bytes` (`gateway/session_controls.py:332-335`) and `file.attach` (`gateway/session_ancillary.py:33`, handler `:139`).
- Only `image.attach_bytes` is listed in `x-canonical-methods` in the OpenRPC file. `media.attach_bytes` and `file.attach` are registered handlers but not in that list.
- Legacy-only: `image.attach`, `media.attach`, `pdf.attach`, `image.detach`, `input.detect_drop`, `clipboard.paste`. They exist in `tui_gateway/methods_prompt.py` (`:1045`, `:1104`, `:1177`, `:1258`, `:1279`, `:1021`) but have no handler in the authority registry.
  - A call to them falls to `tui_gateway/ws_legacy_fallback.py`. That only blocks `session.*`, `prompt.*`, `message.*` names (`:32`, `:53`), so these names are *allowed* through.
  - The legacy handler then looks up its own session table, which never holds an authority session (comment at `session_ancillary.py:140-142`). Expect "session not found". A Mercury client should not rely on them.
- The reference client still sends `image.detach` when a chip is removed, and swallows the error (`apps/desktop/src/app/chat/hooks/use-composer-actions.ts:1013-1016`).
- Because the canonical queue is server-side, no detach is needed: unsent staged files are simply not listed in `attachments`.

**Connection-level behaviour** (`session_controls.py:234-242`, `gateway/session_images.py:21-39`):
- A peer that calls `runtime.describe`, or announces `desktop`/`webapp`/`tui` through `client.capabilities`, is an "explicit attachments client". For it `image.attach_bytes` only stages and returns the path and mime. It does not queue anything on the connection.
- For an old/plain peer the gateway silently auto-attaches staged uploads to the next text-only `prompt.submit`. Always send `attachments` explicitly, or the other path may apply.
- Staging requires the connection to be subscribed to `session_id` (after `session.create` or `session.resume`). Otherwise `permission_denied`.

## 2. Local machine

**Passing a local absolute path.** On the canonical wire the gateway never reads an arbitrary client path for images or clips. `attachments[].path` must already be inside the gateway's image cache (`session_ingress_media.py:170-174`). The reference client therefore does not use `image.attach` locally either. It reads the bytes in Electron and uploads them, even for a local gateway (`apps/desktop/src/app/session/hooks/use-prompt-actions/index.ts:222-226` → `upload-server-image.ts:14-66`, REST `/api/chat/image-upload` or `/media-upload`). `serverOwnsComposerQueue()` is true for a local native dial (`apps/desktop/src/store/composer-queue.ts:17-32`).

Mercury can do either of these:
- Upload bytes by `image.attach_bytes` / `media.attach_bytes` over the WebSocket (works for both local and remote gateways).
- Write the file straight into the profile's image cache directory yourself. This is fragile; the path-must-be-in-cache rule is the only constraint.

**Non-image files (`file.attach`)** (`session_ancillary.py:139-197`; staging in `tui_gateway/prompt_attachments.py:306-391`):
- Params: `session_id`, optional `profile`, `path` (a gateway-visible host path), `data_url`, `name`. A browser-only `staged_upload` receipt also exists. All values must be strings.
- With `path`:
  - Inside the session workspace: referenced in place, `uploaded: false`.
  - Outside the workspace: copied into the owner profile's `attachments/` directory, `uploaded: true`. A host file named by path has **no size cap** (`prompt_attachments.py:18-19`).
  - Any file type is accepted: no extension or MIME allow-list.
- With `data_url` (any media type): decoded into `attachments/`. Max 256 MiB decoded (`_ATTACHMENT_MAX_BYTES`, `prompt_attachments.py:20`).
- A source file the gateway cannot read (macOS TCC) gives `permission_denied` with `field: "path"`. The reference client then retries once with `data_url` and no `path` (`index.ts:135-173`).
- Result (`FileAttachResult` in the OpenRPC file): `{attached, name, path, ref_path, ref_text, uploaded}`.
  - `ref_text` is `@file:<ref>`, with the value quoted by `_format_ref_value` when it contains whitespace or brackets.
  - `ref_path` is workspace-relative when possible.

**How non-image files reach the model.**
- The client prepends all `ref_text` values, joined by `\n`, then a blank line, then the typed text. If both are empty it uses a default prompt (`submit.ts:436-452`). That default is `"What's in this attachment?"` for audio/video or `"What do you see in this image?"` for images.
- The gateway expands the `@file:` ref server-side (context-ref expansion). So the model sees the file as an `@file:` context reference or inlined text, not as a typed attachment. This expansion code was not traced here.

**How images and clips reach the model.**
- Images: `agent/image_routing.py:612-642` `build_native_content_parts` turns them into `image_url` data-URL parts plus a text hint `[Image attached at: <path>]` per image. The default caption is "What do you see in this image?".
- Audio/video: `agent/media_input.py:343` and `:424` produce `[Audio attached at: <path> | <duration>]` / `[Video attached at: ...]` hints. Whether the clip goes in natively or as a path note depends on the model.
- Inline audio is capped at 36 MiB (`media_input.py:53`).

**Limits summary:**

| Item | Limit | Source |
|---|---|---|
| Attachments per `prompt.submit` | 10 | `session_ingress_media.py:136` |
| `image.attach_bytes` decoded | 25 MiB | `tui_gateway/prompt_attachments.py:21` |
| `media.attach_bytes` decoded | 64 MiB | `prompt_attachments.py:25` |
| `file.attach` `data_url` decoded | 256 MiB | `prompt_attachments.py:20` |
| `file.attach` by host path | no cap | `prompt_attachments.py:18-19` |
| Whole admission, bytes | 128 MiB default (`gateway.max_inbound_media_bytes`) | `gateway/platforms/base.py:503` |
| PDF render (`pdf.attach`, legacy only) | 50 MiB, 25 pages | `prompt_attachments.py:22`, `:26` |

## 3. Remote machine (gateway cannot read client disk)

The reference client decides "send bytes" when the connection is remote, or the terminal backend is a container backend (docker/ssh/singularity/modal/daytona/vercel_sandbox), or a Windows host path faces a POSIX backend cwd (`apps/desktop/src/lib/attachment-upload-policy.ts:19-39`, `index.ts:216`). On the canonical wire images and clips always cross as bytes.

**Images (canonical, preferred): REST.** `POST /api/chat/image-upload` (`hermes_cli/web_routers/files.py:790-845`, called from `apps/desktop/src/app/session/hooks/use-prompt-actions/upload-server-image.ts:50-60`).
- Auth: `X-Hermes-Session-Token: <token>` header. Optional `?profile=<name>`.
- Body: `{"data_url": "data:image/png;base64,...", "filename": "shot.png"}` (`hermes_cli/web_models.py:118`).
- Response: `{ok: true, path, name, bytes, mime_type}`. `path` is under the gateway's image cache, named `dashboard_<ts>_<hex>_<stem><ext>`.
- Limits (`hermes_cli/web_upload_limit.py:17-28`, `files.py:706-707`): 25 MiB decoded, HTTP 413 above. Body capped at about 4/3 of that plus 64 KiB.
- Accepted types: `.png .jpg .jpeg .gif .webp .bmp`, by magic bytes. HEIC/AVIF are transcoded to PNG. Other types give HTTP 400 `Unsupported image type`.
- A `.bmp` is accepted by the route, but `prompt.submit` admits only png/jpeg/gif/webp. The returned `mime_type` is the one the client sends as `mime`; it comes from the data-URL header.

**Images (WebSocket alternative): `image.attach_bytes`** (`gateway/session_images.py:10-44`, `:47-79`).
- Params (all strings, nothing else allowed): `{session_id, content_base64 | data, filename?, ext?, profile?}`.
- The extension is decided by magic bytes. Only png/jpg/gif/webp pass (the WebSocket route does not accept bmp).
- Response: `{attached: true, path, mime, name, count, remainder: "", text: "[User attached image: <name>]", bytes}` (`CanonicalAttachedImageResult` adds `mime`).
- Errors: `invalid_params` (empty, over 25 MiB, bad type), `permission_denied` (not subscribed), `storage_unavailable`.
- The reference client uses this RPC only in the legacy-wire resend path (`apps/desktop/src/app/session/hooks/use-prompt-actions/rewind.ts:383`) and the non-server-queue path (`index.ts:256`).

**Clips.**
- REST: `POST /api/chat/media-upload`, same body, 64 MiB cap (`files.py:848-897`; extension must be an audio/video extension, else 400). Response is `{ok, path, name, bytes, mime_type}`, where `mime_type` is `audio/<sub>` or `video/<sub>`.
- WebSocket: `media.attach_bytes` (`session_images.py:82-107`). Same params as `image.attach_bytes`, but the extension must be in `_MEDIA_MIMES` (`:70-76`). Response adds `kind: "audio" | "video"` and `mime`.
- Audio extensions: `wav mp3 m4a aac ogg oga opus flac weba aiff aif amr`. Video: `mp4 mov m4v mkv avi mpeg mpg 3gp wmv flv webm` (`apps/desktop/src/lib/media-attachments.ts:7-8`).

**Other files.** `file.attach` over the WebSocket, with params `{session_id, name: <label>, data_url: "data:<mime>;base64,..."}` (`index.ts:141-146`, `:157-173`). Optional `path` is also sent when bytes are uploaded (`index.ts:132`). Limit 256 MiB decoded; Electron's reader enforces the same cap (`apps/desktop/electron/hardening.ts:23`, `main.ts:15420`). The WebSocket frame cap is 384 MiB (`prompt_attachments.py` comment, `:23-24`). Response is `FileAttachResult` as above, with `uploaded: true`.

No REST route is used for non-image files by the Electron client. `/api/chat/file-upload` (`hermes_cli/web_routers/uploads.py:22`) is for the browser Webapp and is gated by surface policy.

**Submit order.** (1) For each chip, upload and replace `path` with the gateway path and `mime` with the validated value (`index.ts:457-560`). (2) Rebuild the prompt text with `@file:` refs. (3) Send `prompt.submit` with `attachments`. If the session id is stale, the client resumes and retries the staging RPC (`withSessionNotFoundResume`, `index.ts:243-256`).

## 4. Composer UX in the reference client

**Chip** (`apps/desktop/src/app/chat/composer/attachments.tsx`):
- A pill with a 32 px square thumb. For an image it is the bounded (at most 512 px) `thumbnailUrl` or `previewUrl`; otherwise a kind icon (audio, file, folder, image, terminal, url, video) (`:60-86`).
- Label (filename) with an optional second detail line, a tooltip with the full path, and a close "x" button at the top right, shown on hover (`:222-230`).
- Upload state: `uploadState: 'uploading'` shows a spinner overlay and disables click. `'error'` shows an alert icon, a destructive border and the error detail.
- Click on an image opens a lightbox that reads the full file on demand. Click on a file opens a preview pane.
- Chip data model: `ComposerAttachment {id, kind, label, detail, refText, previewUrl, thumbnailUrl, path, mime, attachedSessionId, uploadState, ...}` (`apps/desktop/src/store/composer.ts:75-102`).
- Removing a chip is local (`removeAttachment`, `use-composer-actions.ts:1002`). `image.detach` is sent only for the legacy path and its error is ignored.

**Clipboard paste** (`apps/desktop/src/app/chat/composer/index.tsx:864-935`):
- Pasted file clips (audio/video, `clipboardMediaDrops`) become clip chips.
- Pasted image blobs: each is saved to a composer-image temp file in Electron (`hermes:saveImageBuffer`, `electron/main.ts:15581`; cap 256 MiB) and attached as an image chip. A multi-image paste is serialized to keep order.
- An empty paste (WSL) falls back to `saveClipboardImage` (`main.ts:15591`).
- Pasted text over 3,000 characters becomes a `pasted_content_<stamp>.txt` file chip, written by `savePastedText` (64 MiB cap), plus a `titlePreview` of the first 1,000 characters (`apps/desktop/src/app/chat/composer/large-paste.ts:11-17`, `use-composer-actions.ts:784-834`). Messaging-platform chats keep the paste inline.

**Drag and drop** (`use-composer-actions.ts:935-1000`, overlay `apps/desktop/src/app/chat/chat-drop-overlay.tsx`):
- A full-bleed, pointer-transparent drop sheet with a "drop files" label shows during the drag.
- Images: the bytes are persisted first into the composer-image cache, then an image chip is added with an object-URL preview.
- Audio/video: a clip chip.
- Anything else: `@file:` chip from the native path, or staged File bytes when there is no path.
- Folders: a `@folder:` chip. Browser links: an `@url:` chip.
- Failures are collected into one warning toast naming each file.

**Pickers** (`use-composer-actions.ts:701-734`, `:858-910`; menus `composer/context-menu.tsx:76-82`, `composer/portal/portal-attach-menu.tsx`):
- "Files" (any type, multi-select, no filter), "Images…" (multi-select, filter `png jpg jpeg gif webp bmp tiff`), "Folder", and in the redesigned shell a combined "Files and photos".
- A picked audio/video path becomes a clip chip. Only the combined picker promotes png/jpg/jpeg/gif/webp/bmp to image chips; the plain "Files" picker keeps them as `@file:`.
- Sendable image extensions are `png jpe?g gif webp bmp` (`use-composer-actions.ts:37`).

**Upload timing.** There is an eager upload at drop time (`eagerUploadInFlight`, `index.ts:516`) and a submit-time sync that joins it. Prepared-but-failed image sends are retained and can be restored into the composer from `prepared-image-recovery.tsx`.

## 5. How a sent message with attachments renders

**Stored rows have no structured attachments field.**
- `StoredTranscriptRow` has only these fields: `role, text, content, tool_call_id, timestamp, row_id, display_kind, display_metadata, name, context, args, labels, reasoning, row_kind, compacted_messages, truncated` (OpenRPC file, `StoredTranscriptRow`).
- Attachments live inside the user row's `text`/`content`:
  - **Images.** `content` holds the native parts. In text form each image is a hint line `[Image attached at: <gateway path>]` after the caption, followed by one `[screenshot]` placeholder per image part (`agent/image_routing.py:633-641`; parsed at `apps/desktop/src/lib/chat-messages/hydration.ts:46-57`: regex `\n\n((?:[Image attached(?: at)?: …]\n)+)((?:[screenshot]\n?)+)$`, with a check that the counts match).
  - **Clips.** `[Audio|Video attached at: <path> | <duration>]` lines, a `[Video frames from …]` group with `[screenshot]` placeholders, and `[audio omitted: not kept in saved history]` (`media-attachments.ts:55-73`).
  - **Text-mode path notes** the model may have received instead of a clip: `[The user attached an audio file|a video at: <path>]`, or `[The user sent … attachment: '<name>'. It is saved at: <path>. Its content is not inlined here…]`.
  - **Files.** A leading block of `@file:<ref>` lines, then a blank line, then the prose (what the client sent). `splitLeadingAttachmentRefs` strips it (`hydration.ts:115-122`).
- The reference client lifts all of those into `attachmentRefs: string[]` of `@image:<path>` / `@file:<path>` strings and strips them from the visible text (`hydration.ts:115-122`, `:812-965`; types `lib/chat-messages/types.ts:66-69`, `:114`).
- Beyond `@image:` and `@file:`, the hydration `CONTEXT_REF_RE` also recognises `@folder:`, `@url:`, `@tool:` and `@terminal:` refs (`hydration.ts:44`).

**Rendering** (`components/assistant-ui/thread/user-message.tsx:606-709`, `directive-content.tsx`):
- `@image:` refs render as a bounded thumbnail (`DirectiveImage`, `directive-content.tsx:166-229`); click opens the full-resolution lightbox with download. Remote images are read via the authenticated media API.
- `@file:` refs render as chips. An audio or video `@file:` renders an inline player (`directive-content.tsx:47-61`: kind `image` → image, `audio|video` → playback, else chip).
- A turn with only file chips is "chip only" and the chips fill the bubble. Otherwise they form a borderless thumbnail row below the bubble.
- Failed sends show a retry system message carrying `attachmentRefs`.

**Live echo.**
- The reference client paints an optimistic user bubble immediately, with refs from `sentAttachmentRefs`, via `optimisticAttachmentRef` (`lib/chat-runtime.ts:249-314`).
- Image chip: `@image:<path>` ref if a path is known, a `blob:` markdown image for OS-dropped files, or the data-URL thumbnail.
- Clip chip: `@file:<path>`.
- Other chips: the `refText`.
- After staging, the refs are rewritten to the gateway paths (`submit.ts:1223-1226`).
- No dedicated attachment echo notification exists in `x-notifications` (the user-visible events are `message.start/delta/complete`). Other viewers learn of the turn from the stored row (`session.resume` display rows / `session.transcript`), in the textual form above. Mercury should therefore keep its own sent-attachment metadata keyed by `submission_id`, and parse the hint lines when it reloads history.

## 6. Rules: busy session and count

- **Attachments cannot join a running turn; they queue.** Canonical `prompt.submit` only ever has `intent='queue'` (`gateway/session_controls.py:1043`, `session_authority.py:1007`): it admits a new FIFO row that runs after the current turn.
  - The two live-turn controls carry text only. `session.steer` and `session.redirect` take `{session_id, execution_generation, text, voice_aside?}` and no `attachments` (`CanonicalCorrectionParams`). `prompt.steer_queued` takes only an `admission_id`.
  - The reference client states it: "Attachments can't ride a redirect (no tool-result image carriage) — queue the whole payload for the next turn" (`apps/desktop/src/app/chat/composer/hooks/use-composer-submit.ts:468-474`). With attachments present it skips steer/redirect and calls `queueCurrentDraft` (`:455`, `:731`).
  - Slash commands with attachments are refused with a warning (`:424-436`).
  - Send `queued: true` for a queue-drain submission so the gateway does not treat it as a live correction (`submit.ts` param comment).
  - Queued items keep their attachments: the queue panel shows "N attachments" (`composer/queue-panel.tsx:35-153`). Edit-and-replace uses `prompt.replace_queued` with the same `attachments` shape.
- **Count limit:** 10 per submission, enforced by the gateway (`session_ingress_media.py:136`, `:165`). The reference client has no per-message count cap of its own in the composer. The hermes-bots group code mirrors the limit as `MAX_GROUP_IMAGE_ATTACHMENTS = 10` (`apps/desktop/src/plugins/hermes-bots/group-turns.ts:576-578`).
- A legacy (non-authority) peer's queue stays in the renderer. The old wire sent `image.attach` or `image.attach_bytes` per file and then plain `prompt.submit` (`rewind.ts:408` notes older gateways reject the `attachments` param).

## Mercury implementation checklist

1. After `session.create` or `session.resume`, subscribe (so staging is permitted), then call `client.capabilities` / `runtime.describe` so the connection counts as an explicit-attachments client.
2. Image chip: read the file, send `image.attach_bytes {session_id, content_base64, filename}`, keep the returned `{path, mime}`. Prefer the WebSocket RPC for simplicity; REST `/api/chat/image-upload` is the reference client's choice.
3. Clip chip: `media.attach_bytes` (64 MiB) or REST `/api/chat/media-upload`.
4. Other file: `file.attach {session_id, name, data_url}` (or `path` when the gateway can read it), take `ref_text`, prepend to `text` with `\n`, separate from the prose with `\n\n`.
5. Send `prompt.submit {session_id, text, submission_id, attachments?: [{path, mime}] (max 10)}`.
6. Busy session: queue (`queued: true`); never steer or redirect with attachments.
7. History: parse `[Image attached at: …]` + `[screenshot]` suffixes, `[Audio|Video attached at: …]` lines and the leading `@file:` block back into chips.

## Unverified

- The server-side expansion of the `@file:` ref into model context was not traced.
- Whether the legacy-fallback handlers for `image.attach` and `image.detach` return "session not found" on an authority session was inferred from the comment at `session_ancillary.py:140-142`, not executed.
- The exact stored `content` JSON for a user row with images (parts versus flattened text) was inferred from the hydration parser and `image_routing.py`, not read from a live transcript.
