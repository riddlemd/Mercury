# Edit-and-resend, retry/regenerate and the message hover bars

How the Hermes desktop (Electron) client edits an earlier prompt, regenerates a reply, restores a
checkpoint and what its per-message hover actions do, read from source. Paths are relative to the
Hermes repo; `D/` = `apps/desktop/src/`. Line numbers are from the revision read; re-grep before
relying on one.

## TL;DR (canonical gateway owner, which is what Mercury talks to)

Every edit, regenerate and restore is the same primitive: **rewind in place, then submit**.

1. (only if a turn is live, or the user pressed Stop recently) `session.interrupt {session_id, execution_generation}`.
2. `session.mutate {session_id, request_id, expected_revision, expected_generation, operation: "rewind", payload: {target_message_id: <durable row id of the USER turn>}}`.
3. `prompt.submit {session_id, submission_id, text, [attachments], [api_text]}`: a plain submit.

No new session, no fork. The target user row and every active row after it are flagged
`active = 0` in the **same** session. The client does not reload: it trims its own transcript
optimistically and the new turn streams in on the normal event path.

Desktop code still builds the legacy form, `prompt.submit` with `truncate_before_*` keys. Its
canonical transport splits that one call into steps 2 and 3 (`D/api/client.ts:718-737`,
`D/api/canonical-protocol.ts:158-180`). The owner rejects the legacy keys as `invalid_params`
(allowed key set at `gateway/session_controls.py:1017-1022`), so Mercury must send the two-step form.

"Branch in new chat" is the only action that forks (`session.mutate operation:"branch"`, see §6).

---

## 1. Gateway methods used, and who dispatches them

| Method | Owner dispatch | Notes |
|---|---|---|
| `session.mutate` | `gateway/session_controls.py:294` → `mutate` `:1045` → `gateway/session_mutations.py:126` | in `x-canonical-methods` |
| `prompt.submit` | `gateway/session_controls.py:305` → `submit` `:930` | in `x-canonical-methods` |
| `session.interrupt` | `gateway/session_controls.py:308` → `:1119` | in `x-canonical-methods` |
| `session.resume` | `gateway/session_controls.py:304` | attach; snapshot carries row ids + fences |
| `session.history` | `gateway/session_tui_ops.py:35` (merged into owner handlers at `session_controls.py:322-323`) | **not** in `x-canonical-methods`, but served. Returns `{count, messages}` with `row_id` per row (`session_tui_ops.py:127-140`) |
| `session.rewind` | **not** a wire method on the owner | Desktop-internal name, rewritten to `session.mutate` (`D/api/canonical-protocol.ts:264,330-331,468`) |
| `session.branch` | **not** a wire method on the owner | rewritten to `session.mutate operation:"branch"` (`canonical-protocol.ts:466`) |

`prompt.submit`, `session.interrupt` and the rewind all require the socket to be **subscribed** to
the session (`D/api/client.ts:72-89` `ATTACH_REQUIRED`). Without that, the owner answers
`permission_denied` (`session_controls.py:1015-1016`).

## 2. Edit-and-resend (earlier user message)

### UI entry points and wording
- **Desktop (mouse):** the whole user bubble is an `ActionBarPrimitive.Edit` button,
  `aria-label` **"Edit message"**. Clicking it opens the inline edit composer
  (`D/components/assistant-ui/thread/user-message.tsx:783-812`). A click that ends a text
  selection does not open it (`:791-807`). Editing is available even while a turn streams
  (comment `:783-784`). Watch windows are read-only, where a click only toggles the clamp (`:762-781`).
- **Touch:** a separate ghost icon button (codicon `edit`), `aria-label` "Edit message"
  (`user-message.tsx:407-419`).
- **Error card action** "Edit message" (`edit_message`, shown after a safety refusal) opens the
  previous user message in the same composer (`D/components/assistant-ui/thread/assistant-message.tsx:707-730,1250`).
- The edit composer (`D/components/assistant-ui/thread/user-edit-composer.tsx`):
  - placeholder and `aria-label` **"Edit message"** (`:911-925`);
  - send button `aria-label` **"Send edited message"**, an up-arrow icon that shows a Stop glyph
    while submitting (`:974-998`). The button is disabled when the text is empty or a drop is
    still uploading. "Attaching…" shows while staging (`:965-972`);
  - **Enter** sends, **Shift+Enter** inserts a newline (`:866-869`). The hidden textarea also has
    `submitMode="ctrlEnter"` (`:951`);
  - **Escape** cancels (`:841-846`). Escape first closes an open `@`/`/`/`:` popover (`:816-822`);
  - **blur** cancels after 80 ms only if nothing was typed. A dirty draft stays open (`:722-765`);
  - Cmd/Ctrl+Z and redo use its own undo stack. `@`, `/` and `:` completions, paste→chips and
    file drops all work (drops are staged through `file.attach` / `image.attach_bytes`, so remote works) (`:469-536`).
- Strings: `D/i18n/en.ts:4924` `editMessage`, `:4939` `sendEdited`, `:4940` `attachingFile`.

### What it sends
`runEdit` (`D/app/session/hooks/use-prompt-actions/index.ts:1567-1689`) runs these steps:
1. `planEdit` (`D/app/session/hooks/use-prompt-actions/rewind.ts:1034-1069`). Returns null, and
   nothing is sent, when the text is unchanged, or when it is empty and the turn has no attachments.
   Attachments (`@file:`/`@image:` refs) are kept and resent: an edit changes only the text.
   The target is the edited bubble's `rowId` (durable SQLite row id), else its message id, else its ordinal.
2. **Deep-cut confirm**: if any visible user turn follows the edited one, it asks with the
   restore dialog (§4) before sending (`rewind.ts:893-904,1076-1084`). A tail edit asks nothing.
   After the dialog the plan is re-checked against the current transcript. If the turn moved
   meanwhile, the toast is "Edit failed" (`rewind.ts:1125-1148`, `index.ts:1591-1594`).
3. `interruptFirst = busy || recently stopped` (`D/app/session/hooks/use-prompt-actions/utils.ts:455-457`), read before the optimistic state is applied.
4. It clears that session's todos, background-process rows and preview artifacts (`index.ts:1606-1608`).
5. Optimistic view: transcript = `messages[0..sourceIndex)` + the edited bubble, with busy and
   awaiting set (`rewind.ts:1169-1189`). Everything after the edit disappears locally at once.
6. `runRewindSubmit` (`rewind.ts:432-657`):
   - with no durable address (the bubble never learned its row id), it looks the row up by exact
     text via `session.history {session_id}` (`rewind.ts:233-276,528-540`). If that fails, it
     sends a **plain resubmit with no cut** (appends);
   - a durable row id drops the ordinal and the message id (`rewind.ts:516-526`);
   - if `interruptFirst`: `session.interrupt {session_id}`. The canonical layer adds
     `execution_generation` (`canonical-protocol.ts:437-443`);
   - it then sends `prompt.submit` with `truncate_before_row_id`, `confirm_truncate`, and
     possibly `confirm_empty_truncate` / `confirm_deep_truncate` / `rebind_survivor_row_ids`
     (`rewind.ts:187-211,561-590`). The canonical transport turns that into the rewind mutation
     plus a plain submit (TL;DR). If the target has no row id, only a message id or ordinal, the
     canonical transport throws before sending: **"This message is not saved yet; wait for it to
     settle, then edit it again"** (`canonical-protocol.ts:174-177`);
   - on `session busy`: interrupt, then retry every 150 ms for up to 6 s (`rewind.ts:646-656`, `utils.ts:278-279,293-296,389-397`).
7. On error, it rolls back to the original transcript (`index.ts:1438-1460,1663`) and shows a
   toast: **"Edit failed"**, or **"This turn is no longer in server history (it may have been
   compressed away)."** (`D/i18n/en.ts:5165-5166`). A stale-target error (message matching `no
   longer in session history`) first triggers one re-resume (`session.resume` of the stored id)
   and one re-plan (`index.ts:1462-1565`).

### Session id
`activeSessionIdRef.current`, the attached **runtime** id (`index.ts:1571`). The stored id
(`selectedStoredSessionIdRef`) is used only to recover from `session not found` (re-resume, then
retry on the new runtime id; `index.ts:1189-1196`) and to stage images.

### What happens to later messages
On the owner, `_rewind` (`persistence/sqlite/authority/_mutation.py:188-216`) does the following:
- requires the session to be idle (`require_idle`: no queued, started or unknown admission or
  worker → `session_busy` / `unknown_execution`; `persistence/sqlite/authority/_runtime_guards.py:51-60`);
- requires the target to be an **active user row** of the physical session, else `invalid_params`;
- runs `UPDATE messages SET active = 0` for the target and every active row with `id >=` the
  target (`persistence/sqlite/conversation/_store/mutation_transcript.py:29-32`). The rows are
  **not deleted** and the session id is unchanged. The display reads `active=1 OR compacted=1`
  (`_mutation.py:224-228`), so rewound rows vanish from history;
- bumps `runtime_generation` and the revision. It evicts the cached agent and publishes
  `session.updated` with the receipt (`gateway/session_mutations.py:385-389`).

Receipt (`_mutation.py:109-111,213-216`): `{session_id, revision, execution_generation, operation:"rewind",
rewound_count, target_message:{id, content, timestamp, …}, new_head_id, replacement_message_id}`.
`replacement_message_id` is non-null only when a compaction-handoff carrier row was split.

The edit does not create a fork marker or a sibling branch: the user-side branch picker never has
more than one branch after an edit (§5).

### How the transcript is updated afterwards
There is no reload. The optimistic trim (step 5) is the view. The new turn arrives on the normal
stream from the `prompt.submit` admission. `session.updated` from the rewind only moves the
client's revision fence (`canonical-protocol.ts:615-618`, `D/app/session/hooks/use-message-stream/gateway-event/session-info.ts:406-425`).
Legacy only: `prompt.submit` returns `survivor_row_id_map` / `survivor_user_row_ids`, used to
rebind cached row ids because the legacy rewind re-inserts the kept prefix (`rewind.ts:55-150`, `index.ts:1147-1164`).
The owner's rewind does not re-insert, so its submit receipt has no map and the ids stay valid.

## 3. Retry / regenerate an assistant reply

### UI entry points and wording
- Assistant hover bar: **Refresh** button, `RefreshCwIcon`, tooltip **"Refresh"**
  (`assistant-message.tsx:1490-1492`, `D/i18n/en.ts:4850`). On touch the same action is the
  "Refresh" item in the **"More actions"** menu (`assistant-message.tsx:1524-1530`).
- Error card **"Retry"** button (`ActionBarPrimitive.Reload`) (`assistant-message.tsx:1188-1200`, `en.ts:4889`).
  The card also has auto-retry-at-reset and model-switch/credits actions that call
  `aui.message().reload()` (`assistant-message.tsx:800-919`).
- Typed **`/retry`**, "Retry the last message (resend to agent)", and **`/undo [N]`**
  (`D/lib/desktop-slash-commands.ts:319-320`, `en.ts:3665-3667`); see §3b.
- Enabled state (assistant-ui `useActionBarReload`): disabled while the thread runs, when it is
  disabled (history page), or when the message is not an assistant message. It is **not** limited
  to the last reply (`@assistant-ui/core/src/react/primitive-hooks/useActionBarReload.ts`).
  `runReload` also returns silently if the session is busy or read-only (`index.ts:1215-1222`).

### What it sends
`runReload(parentId)` (`index.ts:1209-1296`):
1. `planReload` (`rewind.ts:811-858`): walks back from the reply to its user turn and re-submits
   that turn's **own text and attachment refs**, addressed by its row id (or message id or ordinal).
   A failed turn (one that never reached the gateway) is resubmitted plainly, with no cut.
2. If later user turns exist (an older reply was regenerated), it shows the same deep-cut confirm (§4) (`rewind.ts:879-887`).
3. It clears todos, background rows and previews (`index.ts:1242-1244`).
4. Optimistic view (`rewind.ts:907-944`): it keeps the user turn and **keeps the old assistant
   rows, marked `hidden` and tagged `branchGroupId = branch:<userMessageId>`**. It sets
   `pendingBranchGroup` so the streamed reply joins the same group. Exception: when replacing a
   failed admission (free-plan refusal etc.), the user bubble gets a fresh `submission_id`
   identity and the old reply is dropped rather than kept as a sibling.
5. `runRewindSubmit(..., interruptFirst=false, ...)` with the same wire as edit (§2 step 6).
6. On error, it rolls back and shows the toast **"Regenerate failed"** (`index.ts:1265-1285`, `en.ts:5164`).

The server still truncates in place. The previous replies exist **only in the client's memory**
as hidden siblings. After a reopen, only the new reply is in history.

### 3b. Typed `/retry` and `/undo`
On a canonical session (`D/app/session/hooks/use-prompt-actions/slash-session-commands.ts:160-355`):
1. `session.rewind {session_id, derived_target:true, replay_only:true}`. This is answered
   **locally** as `{status:"nothing"}` unless an earlier lost reply is retained (`canonical-protocol.ts:386-399`).
2. `session.resume {session_id}`. From its snapshot it picks the Nth newest real user turn
   (`row_id`, not archived, not a compaction carrier, `display_kind` empty or `steer`) (`:89-132,226-227`).
3. `/retry` sends nothing if that turn has media or unknown parts: **"/retry: retry does not
   support media or unknown content parts"**. Nothing to act on: **"nothing to retry"** / **"nothing to undo"**.
4. `session.mutate rewind {target_message_id: row_id}`.
5. It trims the view from the first bubble with `rowId >= target` (`:138-158,202-208`).
6. `/retry`: `submitPromptText(<receipt.target_message.content text>)`. `/undo`: puts the text back in the composer and renders
   **"undid N message(s) — the removed message is in the composer"**, plus a `rollback.list {undo_since, undo_message_id}` hint.
7. Busy refusal text: **"session busy — Hermes is still replying. Stop the current reply first
   (Stop button, or Ctrl+C in a terminal), then run /retry."**; while compressing: **"session busy
   — a /compress is running; run /retry when it finishes."** (`D/i18n/en_session_commands.ts`).

## 4. Restore checkpoint (rerun the same prompt; sibling of edit)
- Bottom-right of each user bubble, on hover: codicon `discard`. Tooltip **"Restore checkpoint —
  rerun from this prompt"**, `aria-label` **"Restore checkpoint"** (`user-message.tsx:327-349`, `en.ts:4931-4932`).
  It shows on every user bubble with text except the latest one while a turn runs. That bubble
  shows a **Stop** button (`aria-label` "Stop") instead (`user-message.tsx:660-665,314-326`).
- Confirm dialog (destructive) (`D/components/assistant-ui/thread/index.tsx:116-137,270-278`, `en.ts:4933-4936`):
  - title **"Restore to this checkpoint?"**
  - body **"Everything after this prompt is removed from the conversation, and the prompt runs again from here."**
  - confirm **"Restore & rerun"**
  - failure toast "Restore failed".
  The deep-cut confirm for edit and regenerate reuses this same copy (`rewind.ts:861-870`).
- `restoreToMessage` (`index.ts:1311-1436`) works like edit with unchanged text: interrupt first
  if busy, always `confirm_deep_truncate`, one stale-target retry, and roll back on error.

## 5. Branch navigation (`BranchPicker`)
- The runtime builds an assistant-ui message tree. Assistant rows that share a `branchGroupId`
  are parented to the same node, so hidden earlier replies become siblings
  (`D/app/chat/runtime-repository.ts:27-88`). Switching branches calls `setMessages`, which
  becomes `applyBranchVisibility`: it flips `hidden` locally and sends nothing to the gateway
  (`rewind.ts:1196-1217`, `index.ts:1694-1705`).
- Assistant footer, above the action bar: `‹ n / m ›` with `chevron-left`/`chevron-right`
  codicons, hidden when there is a single branch (`assistant-message.tsx:1601-1614`).
- User bubble: a "checkpoint" picker with the text buttons **"Restore checkpoint"** (title
  "Restore previous checkpoint") `n/m` **"Go forward"** (title "Restore next checkpoint")
  (`user-message.tsx:836-859`, `en.ts:4930-4938`). It is hidden when there is a single branch,
  and since edit replaces in place it effectively never appears.
- A new streamed reply joins the group: `branchGroupId: state.pendingBranchGroup`
  (`D/app/session/hooks/use-message-stream/index.ts:224,240`). A mid-turn user message ends the
  group (`rewind.ts:712-754`).
- `branch-tip.tsx` is unrelated to these pickers. It is a context holding the chat's current
  physical session id after a rotating compression, so "Branch in new chat" is offered only on
  rows of the current segment (`D/components/assistant-ui/thread/branch-tip.tsx:3-16`, `assistant-message.tsx:278-284`).

## 6. Fork marker / "Branch in new chat" (the only real fork)
- Assistant hover button `GitForkIcon`, tooltip **"Branch in new chat"** (`assistant-message.tsx:1480-1484`, `en.ts:4852`).
- Desktop calls `session.branch {session_id, idempotency_key, count, through_message_id}` (or
  `session.branch_whole`) (`D/app/session/hooks/use-session-actions/index.ts:2521-2553`). On the
  owner this becomes `session.mutate {operation:"branch", payload:{through_message_id}}`
  (`canonical-protocol.ts:126-134,466`). The result carries `branched_session_id`, and the owner
  auto-subscribes the caller to the child (`session_controls.py:1061-1065`).
- The child's transcript shows one centered divider, **"Branched from <Parent title>"**, where
  the title links to the parent ("Open parent chat: …"; "Untitled chat" fallback). It is placed by
  the session row's `fork_after_row_id`, else `fork_message_count`, else `started_at`
  (`D/components/assistant-ui/thread/fork-marker.tsx:104-162,228-274`, `D/app/chat/sidebar/portal/portal-branch-copy.ts:23-25`).
  The divider belongs to branching only. Edit and regenerate never produce it.
- Mercury (live-verified in a hidden chat): the reply's hover bar carries the fork icon ("Branch in new chat") before
  Copy. `payload.through_message_id` is the reply's last stored assistant row (`TranscriptBuilder` keeps the bubble's
  last assistant `row_id`; a reply finished in this window takes `persisted_turn.final_assistant_row_id`, else it is
  found in the latest `session.transcript` page by its place among replies, checked by text, else "This message is
  not saved yet; wait for it to settle, then branch from it again"). The owner pulls in the tool rows that answer the
  boundary. Answer: `{branched_session_id, copied_messages}`; the child holds the rows through the reply, titled by the
  owner (next in the parent's lineage). A running turn refuses with "Stop the current turn before branching this chat."
  (also for a `session_busy` refusal); a fence refusal is retried once with the fences it names. The child opens in its
  own tab; the parent stays as it is.

## 7. Running turn, refusals and error shape
- **Edit / restore while a turn runs:** allowed. The client interrupts first, then rewinds. If
  the owner still says busy, it re-interrupts and retries for up to 6 s.
- **Regenerate while running:** not offered (button disabled, `runReload` returns).
- Owner error shape (`session_controls.py:470-475,33-51`):
  `{"code": 4001, "message": "<reason>", "data": {"reason", "field"?, "detail"?, "revision"?, "execution_generation"?}}`.
  Rewind refusals:
  - `session_busy` (live turn or queue), `unknown_execution`;
  - `invalid_params`, `field:"target_message_id"`, `detail:"target user message is no longer in session history"`;
  - `invalid_params`, same field, `detail:"compacted: target user message was summarized when the session was compressed"` (`persistence/authority/runtime.py:71-72`);
  - `revision_conflict` / `stale_generation`, which carry fresh `revision` / `execution_generation` (`session_controls.py:1054-1060`);
  - missing `expected_generation` → `invalid_params` (`_mutation.py:56-57`).
- Electron adopts the fresh fences after a fence refusal and forgets the retained request, so the
  next try is a new `request_id` (`canonical-protocol.ts:286-313`). It does **not** auto-retry a
  rewind fence refusal: the edit fails with the toast.
- Observation (from reading, not live-tested): Electron spots a stale target by matching the
  error **message** text (`index.ts:374-375`). The owner puts that text in `data.detail`, and its
  message is just `invalid_params`, so the stale-target re-plan probably never fires against the
  owner. Mercury should match on `data.detail`, using the `compacted:` prefix for the compressed case.
- Legacy sidecar only: `prompt.submit` truncation codes 4004 (ordinal-only on a durable session),
  4018 (target unresolvable), 4030 (ordinal drift) and 4033 (deep cut without
  `confirm_deep_truncate`; currently warn-only) (`tui_gateway/methods_prompt.py:356-361,455-458`, `utils.ts:281-291`).
- On the owner, the rewind and the submit are two calls. If the rewind commits and the submit then
  fails, the server history is cut but the client rolls its view back to the pre-edit transcript,
  so the two disagree until the next resume. Mercury should resync (`session.transcript`) after
  this case instead of restoring the old view.

## 8. Remote gateways
Nothing in the edit, regenerate or restore path checks local versus remote. The requests go
through the session's owner route (`requestGateway` / `requestForOwnedSession`). Only attachment
handling differs:
- resent images are read through the session's own file route and uploaded to the owner's image
  cache (`rewind.ts:311-354`);
- edit-composer drops are staged with `file.attach` / `image.attach_bytes` instead of local paths
  (`user-edit-composer.tsx:469-536`).

## 9. Hover action bars

### User bubble (`user-message.tsx`)
- Bottom-right cluster, visible on hover or focus-within (always on touch, minus the time)
  (`:284-353`). Order:
  1. **hover time**;
  2. then **Stop** (latest prompt while running) **or** **Restore checkpoint**.
- Corner pin button, top-end, on hover: **"Pin prompts"** / **"Unpin prompts"**, with
  `aria-pressed`. It appears only in the redesigned shell, at compact width or while prompts are
  unpinned (`:425-486`).
- The bubble itself is the Edit button (§2). Right-click opens the reaction picker unless text is
  selected (`:725-747`).
- There is **no Copy button on user messages.**

### Assistant reply footer (`assistant-message.tsx:1395-1618`)
- Revealed when the pointer is over the whole response group. `response-hover.ts` sets
  `data-response-hover` on the footer only (perf), and touch taps make it sticky until a press
  elsewhere (`D/components/assistant-ui/thread/response-hover.ts:25-110`). The bar stays mounted
  and invisible while streaming (stable height) (`assistant-message.tsx:1464-1477`).
- Left side, always visible: `⏱ <elapsed>`, tooltip "This turn took <elapsed>" (`:1455-1463`, `en.ts:4845`).
- Right, in order:
  1. hover **time**;
  2. **Branch in new chat** (only when branchable);
  3. **Copy** ("Copy");
  4. **Copy full response** (only when the response group has >1 message);
  5. **Read aloud** (tooltip "Read aloud (Shift-click: read the full response)" when a group
     exists; "Preparing audio..." / "Stop reading" while active);
  6. **Refresh**.

  After the bar: the reaction slot, tooltip **"React"** (☺, or the landed emoji) (`:1478-1576`).
- Touch: **Copy** plus a **"More actions"** (`…`) menu holding Branch in new chat, Copy full
  response, Read aloud and Refresh (`:1494-1539`).
- Interim (sealed mid-turn commentary) messages get no footer (`:274-277`).

### What Copy copies
- **Copy**: `messageContentText(content)`, which concatenates the message's `text` parts verbatim
  (the **raw markdown source**, no reasoning, tool calls or images), `trim()`med
  (`D/components/assistant-ui/thread/content.ts:5-25`, `assistant-message.tsx:297`).
- **Copy full response**: every message in the response group, joined with a blank line (`\n\n`) (`assistant-message.tsx:299-308`).
- Written as **plain text only** (`navigator.clipboard.writeText` or a host IPC; no HTML flavour)
  (`D/lib/clipboard.ts:51-71`). The icon turns into a check with "Copied" for 1.5 s
  (`D/components/ui/copy-button.tsx:17,92-112`).

### Hover timestamp (`message-hover-time.tsx`, `timestamp.ts`)
- Time used: a reply's `timelineCompletedAt` (completion), else the message's `createdAt` (row timestamp) (`message-hover-time.tsx:13-24`).
- Label (`timestamp.ts:43-68`, `D/lib/time.ts:12-20`), 11 px, tertiary colour, tabular numbers:
  - today: clock only, `Intl.DateTimeFormat(locale, {hour:'numeric', minute:'2-digit'})` → "3:27 PM";
  - yesterday: **"Yesterday, 3:27 PM"** (`en.ts:4848`);
  - older: `{month:'short', day:'numeric', hour:'numeric', minute:'2-digit'}` → "Sep 28, 3:27 PM".
  - Days are counted by local calendar midnight, not by 24 h.
- Tooltip (top): within 24 h `"<relative> · <full>"`, else `<full>` alone. `<relative>` is
  `Intl.RelativeTimeFormat`, e.g. "5 minutes ago". `<full>` is `{dateStyle:'full', timeStyle:'short'}`
  (`message-hover-time.tsx:26-34`, `D/lib/time.ts:26,115-…`). The tooltip renders on open, so the age is as of the hover.
- Hidden entirely while the `display.timestamps` setting prints stamps in the transcript (`message-hover-time.tsx:45-52`).

## 10. Checklist for Mercury
- Address every cut by the **durable row id** of the user turn. A bubble without one is looked up
  by exact text via `session.history`; if that fails, refuse ("not saved yet") rather than guess
  or append.
- Send `session.mutate rewind` with the current `expected_revision` / `expected_generation`
  (from the resume snapshot and later `session.info` / `session.updated` / receipts). Then send a
  plain `prompt.submit` with a fresh `submission_id`.
- Interrupt first if the turn is live. Treat `session_busy` as retryable: interrupt again, retry
  at 150 ms intervals for up to 6 s.
- Confirm before cutting when later user turns exist, using the restore copy.
- Trim optimistically, then let the stream fill in. On refusal, restore the view. If the submit
  failed after a committed rewind, re-read the transcript instead.
- Regenerate: keep the old replies locally as hidden siblings to get Electron's `‹ n/m ›`. They do not survive a reopen.
