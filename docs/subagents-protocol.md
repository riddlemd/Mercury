# Hermes subagents (`delegate_task`) — wire protocol and reference-client rendering

Reference notes for implementing subagent visibility in Mercury. All paths are relative to the
`hermes-agent` repo root. The reference client is `apps/desktop/src` (abbreviated `D/` below).
Contract: `apps/shared/src/gateway-contract.openrpc.json` (`x-notifications`, `components.schemas`).

## 1. Events

### 1.1 Event names (all six are notifications on the **parent** session's stream)

| Event | Meaning (contract summary) | Emitted from |
|---|---|---|
| `subagent.spawn_requested` | `delegate_task` accepted a goal; child may still be queued | `agent/subagents/spawn.py:391` |
| `subagent.start` | child started running | `agent/subagents/progress.py:_on_start` |
| `subagent.thinking` | child reasoning chunk (`text`; dropped if the session hides reasoning) | `progress.py:_on_thinking`, `tui_gateway/tool_progress.py:_subagent_payload` |
| `subagent.tool` | child called a tool (`tool_name`, `tool_preview`, `text`=preview) | `progress.py:_on_tool_started` |
| `subagent.progress` | batched tool-name line, flushed every 5 tools: `text` = `"🔀 [prefix]tool_a, tool_b…"` | `progress.py:_flush` (`_BATCH_SIZE = 5`) |
| `subagent.complete` | terminal; carries status + rollup | `agent/subagents/child_run.py:1239-1273` |

Also relayed internally but **not** emitted on the parent wire: `subagent.text` (child reply tokens)
— `tool_progress.py:_progress_subagent` skips it on the parent and feeds it only to the child-session
mirror (see 1.3). Frame emission is never gated by `display.tool_progress` (`tool_progress.py:_on_tool_progress`).

Client set: `D/app/session/hooks/use-message-stream/utils.ts:320-327` (`SUBAGENT_EVENT_TYPES`).
Unscoped `subagent.*` frames (no `session_id`) must be dropped, never attributed to the focused chat
(`D/lib/gateway-events.ts:52-69`).

### 1.2 Payload (`SubagentEventPayload`, `additionalProperties:false`)

Schema: `components.schemas.SubagentEventPayload`; builder `tui_gateway/tool_progress.py:_SUBAGENT_FIELDS` / `_subagent_payload`.

Always present: `goal` (string), `task_count` (int, default 1), `task_index` (int, default 0).
Optional (omitted when empty/None):

| Field | Type | Notes |
|---|---|---|
| `subagent_id` | string | e.g. `sa-0-32f69aa5`; the key for steer/interrupt/tail. Client fallback id when missing: `parent_id:task_index:goal` (`D/store/subagents.ts:idOf`) |
| `parent_id` | string | set when the spawner is itself a subagent (nesting) |
| `child_session_id` | string | child's own stored session id; present once the child exists (usually from `start` on; may be absent on `spawn_requested`) |
| `delegation_id` | string | batch id, e.g. `deleg_64612377`; shared by all tasks of one `delegate_task` call. With `delegation.independent_completions` the call splits into units with ids `<id>-1`, `<id>-2` (prefix match, `D/components/assistant-ui/tool/delegate-model.ts:sameDelegation`) |
| `depth` | int | 0 = first-level child |
| `model` | string | model the child runs on |
| `tool_count` | int | running tool counter |
| `toolsets` | string[] | |
| `tool_name`, `tool_preview`, `text` | string | tool/progress/thinking text |
| `status` | string | `queued\|running\|completed\|failed\|error\|timeout\|interrupted` (`SubagentStatus`); on `complete` only |
| `summary` | string | final result, truncated to 500 chars (preview 160) |
| `duration_seconds` | number | on `complete` |
| `input_tokens`, `output_tokens`, `reasoning_tokens`, `api_calls` | int | on `complete` |
| `files_read`, `files_written` | string[] | ≤40 each, on `complete` |
| `output_tail` | `{tool, preview, is_error}[]` | ≤8 entries, on `complete` |
| (not in schema but sent) `cost_usd`, `failure_reason` | number / string | `child_run.py:1255-1271`; the TS store reads `cost_usd` |

No absolute timestamp field exists on events. The client stamps `startedAt`/`updatedAt` with local
`Date.now()` on first/each event (`D/store/subagents.ts:toProgress`); only `subagent.list` returns
`started_at` (epoch seconds). Elapsed time while running is therefore a client-side timer; final time is
`duration_seconds`.

Status normalization (`D/store/subagents.ts:asStatus`): `timeout`/`error` → failed; `cancelled`/`canceled` →
interrupted; a `subagent.complete` with an unrecognized or non-terminal status → **failed** (fail closed);
live events with unknown status → running. A terminal row ignores later events (`upsertSubagent`).
`subagent.complete` must be accepted even after the parent turn was interrupted
(`isTerminalSubagentCompletion`, `D/app/session/hooks/use-message-stream/gateway-event/tools.ts:253-262`); Stop ends the turn, not background children.

A hard timeout sends no summary — only preview + `duration_seconds`; the client synthesizes
`Timed out after {N}s` (`store/subagents.ts:timeoutSummary`).

### 1.3 Parent vs child stream

- Everything above arrives on the **parent** session's stream, keyed by the parent's `session_id`
  (the runtime id). Nested children also appear flat on the *root* parent's stream, linked by `parent_id`
  (client builds the tree: `buildSubagentTree`, `D/store/subagents.ts`).
- Each frame gets the per-session `seq` + replay ring like any other event, so `session.events.since`
  replays them after reconnect (`tui_gateway/event_replay.py`, `tui_gateway/server.py:562`).
- A child has **no** stream of its own unless a client opens it. To watch: call
  `session.resume` with the child's `child_session_id` as `session_id`, `lazy: true`
  (`D/app/session/hooks/use-session-actions/resume-owner.ts:130-141`: `{session_id, cols:96, source:'desktop', defer_history:false, lazy:true, profile?}`).
  The gateway creates a live session without an agent (`tui_gateway/methods_session.py:_resume_lazy`, ~803) and, for as long
  as the child runs, translates relayed parent frames into native events on that child sid
  (`tui_gateway/agent_callbacks.py:_mirror_subagent_to_child`, 38-95):
  `subagent.start`→`message.start` + `message.delta` (goal + `\n`), `subagent.thinking`→`reasoning.delta`,
  `subagent.text`→`message.delta`, `subagent.tool`→`tool.start` (id `submirror:<child>:<n>`, args `{}`, `preview`) closed by the next
  tool or by `tool.complete`, `subagent.complete`→`message.complete {text: summary, status:'complete' if completed}`.
  The `session.resume` result for a lazy child carries `running` (liveness from the relay registry, 1h stale cutoff) and stored history.
  A freshly started child not yet flushed to the DB still resumes (`methods_session.py:701-706`).
- The reference client opens a child in a separate window: `openSessionInNewWindow(childSessionId, {watch:true, parentSessionId})`
  (`D/store/windows.ts:306`). Mercury can instead resume it in-process with the params above.

### 1.4 The `delegate_task` tool call itself (parent stream)

Normal `tool.start` / `tool.complete` with `name:'delegate_task'`. Args: `goal` | `tasks[{goal, context?, toolsets?, group?, …}]`, `context`, `action`
(`list|steer|stop` with `subagent_id`, `message`). The reference also synthesizes *fallback* subagent rows from these tool events
when the gateway relays no native `subagent.*` events (`D/app/session/hooks/use-message-stream/utils.ts:367-418`
`delegateTaskPayloads`, ids `delegate-tool:<tool_call_id>:<index>`; dropped once the first native event arrives,
`pruneDelegateFallbackSubagents`, `tools.ts:253-275`).

## 2. Sync vs async, fan-out, nesting

- **Top-level delegations always run in the background** (`tools/delegate_task_tool.py:254-261` `_model_background_value`; `background` arg deprecated/ignored,
  :184). The tool call returns in ~1 s with a *dispatch handle* (below); final results re-enter later as a new
  user-role turn (stored row `display_kind='async_delegation_complete'`). Synchronous (joined) delegation exists only for: an
  orchestrator subagent at depth > 0, one-shot/CLI/cron/inline-gateway sessions (`oneshot_delegate_function`, :205-222), and direct Python callers.
- **Dispatch handle** (async tool result; `agent/subagents/batch.py:_dispatched_payload` 405-427):
  `{status:'dispatched', mode:'background', count, delegation_id, goals[], note, subagent_ids[], control_hint, live_transcripts[], live_transcripts_hint, units?[{delegation_id, group, task_indexes[]}], refused?}`.
  `goals` is present even though `args` also has them; `subagent_ids` align with task order.
- **Sync result**: `{results:[{status, summary, duration_seconds, model, …}], total_duration_seconds, delegation_id?}`; row `status` `ok|completed` = success,
  anything else (`error|timeout|failed|failure`) = failed (`delegate-model.ts:settledRowStatus`).
- **Live-control actions** are also tool calls: `{action:'list'}` → `{action, count, subagents[{subagent_id, goal, model, status, parent_id, accepting_steer, running_seconds, live_transcript}]}`;
  `{action:'steer', subagent_id, message}` → `{action, subagent_id, status:'queued', note}`; `action:'stop'`. Seen as ordinary `delegate_task` rows with no `goal`/`tasks` — the reference renders nothing for them (`delegateGoals` yields `[]` → `rows.length===0 → null`).
- **Fan-out**: `tasks[]`; every child has the same `delegation_id`, `task_count = N`, `task_index = 0..N-1`. Default: one async unit and **one**
  consolidated completion message; with `delegation.independent_completions`, one unit per `group`/ungrouped task.
- **Nesting**: depth-derived (`spawn.py:246-250`); `max_spawn_depth` default 2, `max_concurrent_children` limit; capacity RPC `delegation.status` → `{active[], paused, max_spawn_depth, max_concurrent_children}`;
  `delegation.pause {paused}`. Grandchildren carry `parent_id=<child subagent_id>` and `depth>=1`; intermediate children pre-batch their grandchildren's tool
  names upward (`progress.py:_on_progress`, relayed as `subagent_progress`).
- **Async roster/failed**: `subagent.list` returns `{subagents: SubagentSnapshot[], delegations: FailedDelegation[]}`
  (`SubagentSnapshot`: `subagent_id, parent_id, depth, goal, delegation_id, model, started_at(epoch s), status, tool_count, last_tool, accepting_steer, child_session_id`;
  `FailedDelegation`: `delegation_id, task_index, status, goal, error, dispatched_at, completed_at`; `tui_gateway/methods_subagents.py:12-75,180`).
  `subagent.roster {profile?}` → `{sessions:[{… counts/tasks}]}` across the profile, needs no attached session. The client reconciles these
  snapshots into the same store after reload/reconnect (`D/app/chat/composer/status-stack/use-subagent-snapshot.ts`, `reconcileSubagentSnapshot`, `store/subagents.ts:250`;
  idle poll). Status bar: `usage.active_subagents` (async count) in `session.info`/usage payloads.

### 2.1 `action='continue'` (a finished child runs again)

`delegate_task(action='continue', subagent_id, message)` (`agent/subagents/continuation.py:continue_subagent` → `_start`)
rebuilds the finished child under its OWN `subagent_id` (`rebuild=[{"subagent_id": sid, …}]`, `spawn.py:234,254`) and its own
stored session, with a fresh `live_deleg_id`, and dispatches it through the same `_run_batch` as a spawn. On the parent stream it
therefore emits the usual lifecycle again, with `task_index 0`, `task_count 1`:

| Event | `subagent_id` | `delegation_id` |
|---|---|---|
| `spawn_requested` (`spawn.py:391`) | same as before | **absent** (stamped on the shared ref only after the build, `spawn.py:555-559`) |
| `start`, `tool`, `thinking`, `progress`, `complete` | same as before | the NEW id |

The tool result is the usual dispatch handle (new `delegation_id`, same `subagent_ids`); the result returns later as another
`async_delegation_complete` turn. The `continue` call has no `goal`/`tasks`, so its own card is a plain step (no rows).

Mercury (`SubagentTracker`): a finished row is **revived as a new run** by a `spawn_requested` for its id (a spawn request after
a completion is always a new run), or by any other event / a `subagent.list` row that is going (running/queued) and names a
`delegation_id` the row hasn't finished. Revival sets Queued (spawn) or Running, clears the delegation, summary, duration, tool
count and steer flag, restarts the elapsed timer and adds a `— Continued —` line (`SubagentTracker.ContinuedLine`) after the
earlier activity. A row remembers the delegations it finished (`Retired`): trailing frames of those, and a stale list still
showing them, change nothing, whether the row is finished or running its next run. A finished row that never heard a
delegation id is revived only by `spawn_requested`. The row keeps its `ToolId` (the spawn call's card follows the child's
current state; a continue call renders no rows, and the subagents bar shows the live child wherever it was spawned).
`ActivityTracker`'s sub-agent count is per start/complete pair, so a continued run counts again and nets to zero.

## 3. What the reference client renders

### 3.1 In-turn card — `D/components/assistant-ui/tool/delegate.tsx` (+ `delegate-model.ts`)
Registered for `delegate_task` (`D/components/assistant-ui/thread/message-parts.tsx:73-91,136`); a failed/result-less call falls back to the generic tool row.
It is a card, never folded into a run summary. One bordered row per child (`rounded-xl border`), in task order:

```
[status glyph]  <goal, truncated>   <model · duration>              [elapsed 12s]   [agent codicon]
                └ ticker: last ≤6 activity lines (only 1 visible, reel animation)
```
- Glyph: running/queued = static refresh icon (aria "Running"); completed = green check (aria "Done"); failed/interrupted = red alert (aria "Error"); `dispatched` = small grey dot (children outlived the turn / reloaded transcript; no spinner, nothing watches it).
- Goal is a button only if the child has `sessionId` (`child_session_id`) → opens the child session (watch window). Otherwise inert.
- **Mercury differs (user decision):** a child is never opened as a chat tab. The owner does not stream a running
  child's work into the child's own session (only the goal is there while it runs), so such a tab looked like a broken
  chat. A goal this window heard of (card row with a `subagent_id`, or a subagents-bar row) instead opens/closes that
  row's inline view: the live transcript (`subagent.tail`), and steer/stop while it works (`SubagentControls`).
  Mercury no longer reads `child_session_id`. A child chat tab saved in an older `tabs.json` still loads as a plain
  stored chat (no migration).
- **Model (live-verified):** every `subagent.*` event carries `model` (the owner's `agent/subagents/progress.py` adds
  `subagent_id/parent_id/depth/model`), e.g. `claude-opus-5-5` on all four events of a trivial child; `subagent.list`
  rows carry `model` too (`_SUBAGENT_SNAPSHOT_FIELDS`). Mercury keeps the last non-empty value per row (nested children
  included) and shows it as a small muted chip beside the goal in the subagents bar, the provider prefix dropped
  (`anthropic/claude-sonnet-4` → `claude-sonnet-4`), the full id in the tooltip. The reference client shows no model in
  that bar; the card's meta uses the same short form.
- Meta: `displayModelName(model)` plus formatted `duration_seconds` when not live; live elapsed timer right-aligned.
- Activity lines = the store `stream[]` texts: tool lines `Tool Name("preview ≤96 chars")` (title-cased snake name), progress text, thinking text, final summary (≤220 chars, `compact`); max 24 kept (`MAX_STREAM`), 6 shown (`TICKER_DEPTH`). Tool failures are `isError`.
- **No expand/collapse and no steer/stop inside this card.**
- Row ↔ live-child join, in order (`mergeDelegateRows`): fallback id `delegate-tool:<toolCallId>:<i>`; `delegation_id` + `task_index` + goal; goal text; task order only if counts match. A child stamped with another call's `delegation_id` is never adopted (#136532). Live state wins over the settled result.
- Row status from the call alone (`delegateRowsFromCall`): no result yet → `running`; result `status:'dispatched'` → `dispatched` (goals from `result.goals` if args lack them); result `results[i]` → completed/failed with `summary` as the single activity line, `duration_seconds`, `model`.

### 3.2 Composer status stack (live, current turn and background) — `D/app/chat/composer/status-stack/subagent-section.tsx`
Collapsible section "N Subagent(s)" (purple agent codicon) listing only running/queued children (max-h 25vh): braille spinner, goal (one line, tooltip),
second line = latest stream text or `Waiting for activity`/`Queued`, optional git branch chip (from `session.worktrees` rows with `subagent_id`), elapsed timer.
Clicking a row **expands a detail panel**: (a) steer/stop form, (b) full `SubagentRow` (3.3), (c) "Extended transcript" tail.
Seed rows (from the stored-session roster summary) paint before the runtime binds, without detail/controls.
Opening a child's own window: `status-stack/index.tsx:216-222`.

### 3.3 Spawn-tree panel (Agents route) — `D/app/agents/index.tsx:342-` (`SubagentRow`)
Per node: status glyph (breathing spinner / green check / red alert), bold goal, subtitle `model · 12s · 5 tools · 1234 tok · updated 3s ago`,
live timer at right, expand toggle (auto-open while running or depth<2), last 10 stream lines (2 when collapsed; tool lines monospaced, errors red,
thinking/progress muted, summary emphasized), a `Files` list (`+ written`, `· read`, first 8, `+N more files`), children nested with 16 px indent.
Groups are keyed by `delegation_id` ("Delegation N", "N workers · M active"). Scope: all sessions' running/queued rows plus terminal rows of the active session only (`subagentsForPanel`).
Turn boundary: at `message.start` the previous turn's finished rows are pruned, running/queued kept (`pruneFinishedSessionSubagents`, `D/app/session/hooks/use-message-stream/gateway-event/message-stream.ts:180`).

### 3.4 Steer / stop / tail RPCs (canonical, per-session; owner-routed — never fall back to another gateway)
`D/app/chat/composer/status-stack/subagent-controls.tsx` (:21-53):
- Steer: `subagent.steer {session_id, subagent_id, text, profile?}` → `{status:'queued'|'rejected', subagent_id, text}`; UI success requires `status==='queued'`.
  `queued` ≠ delivered (a child past its last tool batch surfaces `missed_steer` on the parent entry). Server errors: 4000 `subagent_id required`, 4002 `text is required`, 4001 not owned. (`tui_gateway/methods_session.py:2073-2089`)
  Steer text persists as a user-role row with `display_kind='steer'` (content begins `[OUT-OF-BAND USER MESSAGE …`); which session's transcript holds it was not verified.
- Stop: `subagent.interrupt {session_id, subagent_id, profile?}` → `{found:boolean, subagent_id}`; success iff `found` (hard interrupt of that child; the parent turn continues). (`tui_gateway/methods_subagents.py:195-216`)
- Tail: `subagent.tail {session_id, subagent_id}` → `{subagent_id, available, text, truncated}` (last 16 KiB of the child's live transcript file); polled every 2 s while the pane is visible (`subagent-transcript.tsx`).
- `session_id` here is the **parent runtime session id** that owns the child (not `child_session_id`). Both control RPCs reject sessions/children not owned by that transport.
- Alternatively the model can steer/stop/list via the `delegate_task` `action` argument (1.4); not a UI path.
- Parent-turn Stop (`session.interrupt`) does **not** stop background children; there is also `delegation.pause`.

### 3.5 Open the subagent's full session
Goal button / status row → `openSessionInNewWindow(child_session_id, {watch:true, parentSessionId})` → `session.resume {session_id: child_session_id, lazy:true, …}` (1.3).
Prompting in that window upgrades it to a real agent session (`_resume_lazy` doc comment); while the child still runs, `prompt.submit` returns error 4009 `subagent still running — wait for it to finish` (`methods_prompt.py:822`).

## 4. Reopening a stored chat

- **Parent transcript** (`GET /api/sessions/{id}/messages` paged, or `session.resume`): assistant message with `tool_calls[]` (`{id, call_id, response_item_id, type:'function', function:{name:'delegate_task', arguments:'<json: tasks|goal…>'}}`),
  followed by a `role:'tool'` row (`tool_name:'delegate_task'`, `tool_call_id`, `content` = JSON string). The content for an async call is the dispatch handle (2).
  Observed sample (field names only): `status, mode, count, delegation_id, goals, note, subagent_ids, control_hint, live_transcripts, live_transcripts_hint`.
  `live_transcripts` entries are **local filesystem paths on the gateway host** — do not display or fetch them.
- The reference rebuilds the card from args + result only (`delegateRowsFromCall`): rows show goals with status `dispatched` (grey dot) because nothing is watching; no model, no duration, no `sessionId`, so
  goals are not clickable. If the session is live again, `subagent.list` / replayed events layer live state on top (join by `delegation_id`, then goal).
  `delegation_id` is in the result for both async handle and sync results.
- **Results re-enter as a user-role row** with `display_kind='async_delegation_complete'`, `content` = a long `[ASYNC DELEGATION BATCH COMPLETE — <delegation_id>] …` model-facing block, and
  `display_metadata {display_text, gateway_input_owner, …}`. The reference shows only `display_text` (fallback `"N background agent(s) finished"` / `background agent work finished`) as a one-line system notice
  (`D/lib/chat-messages/hydration.ts:540-548`, kind list :255). Steering messages are `display_kind='steer'`; `hidden` rows are not shown.
- **Child sessions are ordinary stored sessions**: `sessions.source = 'subagent'`, `parent_session_id = <parent stored id>`, own `messages` (full tool calls/results), `model`, token/cost columns, `end_reason` (observed `agent_close`).
  `child_session_id` from events/`subagent.list` is this row's `id`. Not in the default session list (`include_subagents` false unless `sessions.show_subagents`;
  `hermes_cli/session_listing.py:36-47`, `tui_gateway/methods_session.py:452-457`). The client maps a routed `source==='subagent'` row to its parent for navigation (`D/app/contrib/hooks/remembered-session.ts:23`).
  **Load a child transcript** by id exactly like any session: `GET /api/sessions/{child_id}/messages` (`D/api/sessions.ts:723`, same paging as parents) or `session.resume {session_id: child_id, lazy:true}`.
  There is no REST route that lists a parent's children; discover ids from live events / `subagent.list` (`child_session_id`) or via the session list with subagents included (`parent_session_id` filter client-side).
  Hermes also stores the dispatch result's `subagent_ids` (`sa-<index>-<hex>`) — these are runtime ids, **not** session ids and not resolvable after the run.
- Duration/tokens/files for finished children are not persisted on the parent's rows except what the sync `results[]` carry (`summary`, `duration_seconds`, `model`); the child's own `sessions` row holds token/cost totals.

## 5. English UI strings (reference client)

`D/i18n/en.ts` `agents` (:2409): Extended transcript · Showing the latest 16 KiB · Live transcript unavailable · Close agents · Spawn tree · Live subagent activity for the current turn. ·
No live subagents · When a turn delegates work, child agents stream their progress here. · Running · Failed · Done · Streaming · Files · `+N more files` · `+N more agents` · Queued · Waiting for activity ·
Steer · Instructions for this subagent (placeholder) · Queued for the next checkpoint · Stop requested · The subagent did not accept the request · `Delegation N` · `N workers` · `N active` ·
`N agent(s)` · `N failed` · `N tools` · `N files` · `updated {age}` (now / `Ns ago` / `Nm ago` / `Nh ago` / `Nd ago`) · `Ns`, `Nm Ns` · `N tok`.
`statusStack` (:3853-3865): `Subagent`, `N Subagent(s)` (plural `s` for ≠1), `Stop`.
`assistant.tool` (:5009-5012): `Running` · `Error` · `Done` (card glyph aria labels).
Fallbacks in code: goal `Subagent` (store), `Delegated task` (no goal), `Task N` (task without goal), `Timed out after Ns`, `background agent(s) finished`, `background agent work finished`.
Backend user-visible: `Subagent failed — "<goal>" after Ns: <reason>. Details: /agents, …` and `Subagent timed out … without finishing …` (`agent/subagents/progress.py:format_subagent_failure_line`; gateway/CLI notices, not a desktop wire string).
Voice progress phrase: `working on several parts at once` (`D/lib/voice-progress.ts:35`).

## 6. Implementation checklist for Mercury

1. Handle `subagent.*` on the parent stream; key rows by `subagent_id`; group by `delegation_id`; order by `task_index`; tree by `parent_id`.
2. Preserve terminal state (ignore later events for finished ids); always accept `subagent.complete` after a Stop.
3. Join call rows to live children by `delegation_id` + `task_index` + goal; render `dispatched` (grey, no spinner) when only the stored handle exists.
4. On reconnect/reopen: replay via `session.events.since`, and reconcile with `subagent.list` (`subagents` + failed `delegations`).
5. Controls: `subagent.steer {session_id, subagent_id, text}` and `subagent.interrupt {session_id, subagent_id}` with the **parent** session id; `subagent.tail` for the transcript tail.
6. Open child: `session.resume {session_id: child_session_id, lazy:true}` (live mirror) or `GET /api/sessions/{child_session_id}/messages` (history).
7. Keep the existing `async_delegation_complete` one-line notice; text is `display_metadata.display_text`.
8. Chats that aren't open: `subagent.roster {profile?}` (launch profile when omitted) →
   `{sessions:[{session_id, subagents, background, tasks:[{subagent_id, goal, status, started_at|null}]}]}`
   (`tui_gateway/methods_subagents.py:161-210`). Mercury (`SubagentRoster`, owned by each machine's `ChatsService`) asks it
   once per agent when the chats list is read (connecting, `sessions.changed`, an open chat's off-turn work starting or
   ending), plus at the idle poll pace only while some badge shows, so an ended background process (which no chats event
   announces) clears. A row with live work gets a small amber badge (fork glyph and count) whose tooltip counts subagents and
   background processes and lists each task's goal. An older gateway (-32601) is not asked again on that connection. The
   per-chat `SubagentTracker` stays the source for open chats' rows, bar and status.
