# Background processes (`terminal(background=true)`) — wire protocol and Mercury's strip

Paths are relative to the `hermes-agent` repo root; `D/` is `apps/desktop/src`, the reference client. Mercury's code:
`src/Mercury.Core/Chat/BackgroundProcesses.cs` (rules), `ChatSession.cs` (RPCs, triggers, timers),
`src/Mercury.App/BackgroundProcessStrip.razor` (the strip above the composer).

## 1. RPCs (both need a live runtime session, `live_session=True`)

| RPC | Params | Answer | Source |
|---|---|---|---|
| `process.list` | `session_id` (runtime id; `profile` on a sibling profile, like every chat RPC) | `{processes: Entry[]}` | `tui_gateway/methods_tools.py:284-285` (handler), `tui_gateway/methods_tools_processes.py:20-34` (`_session_processes`) |
| `process.kill` | `session_id`, `process_id` | the registry's kill result; error 4012 without `process_id`, 4044 `no such process` when the id is not this session's | `tui_gateway/methods_tools.py:288-298` |

Not used: `process.stop` (`methods_tools.py:268`) kills every process on the gateway; `agents.list` (`:277`) is not session-scoped.

### `process.list` entry

Built by `terminal_backends/process_registry.py:1872-1935` (`list_sessions`), plus `output_tail` added at
`methods_tools_processes.py:31`.

| Field | Notes |
|---|---|
| `session_id` | the process id (`proc_…`); the row key |
| `command` | first 200 chars (`process_registry.py:1907`); Mercury shows its first line |
| `status` | `running` or `exited` (`:1913`) |
| `uptime_seconds` | int, counts on after an exit (`:1912`), so it is no run time for a finished process |
| `exit_code`, `exited_at` | only when exited (`:1930-1933`); `exited_at` is epoch seconds |
| `output_tail` | last 4000 chars of the output buffer (`methods_tools_processes.py:31`); this is the output view, no separate log RPC |
| `output_preview`, `cwd`, `pid`, `started_at` (local, no zone), `notify_on_complete`, … | present, unused |

The list carries no step label, so the row's text is the command's first line (`D/store/composer-status.ts:466-477`
`toBackgroundItem` does the same, falling back to `background process`).

## 2. How the reference learns a process started or exited

There is no process-lifecycle event: it **re-reads `process.list`** (`D/store/composer-status.ts:643-690`
`refreshBackgroundProcesses`) at these moments, and Mercury does the same (`ChatSession.MayAffectProcessesLocked`,
`OpenAsync`, the poll):

| Trigger | Reference | Mercury |
|---|---|---|
| a `tool.complete` for `terminal`, `process`, `process_manage`, `delegate_task` (or a `tool_call` wrapping one) | `D/app/session/hooks/use-message-stream/gateway-event/tools.ts:104-116, 231-238` | same set; the tool's name comes from the payload or the matching `tool.start` |
| `status.update` with `kind: "process"` (the gateway's notification poller announces a completion or watch match) | `.../gateway-event/status.ts:260-263`; emitted at `tui_gateway/session_notifications.py:613, 723` | same |
| a turn ends (`message.complete`, and a recovered turn) | `.../message-stream.ts:530`, `.../session-info.ts:791` | `message.complete` |
| session open / gateway reconnect | `D/app/chat/composer/status-stack/use-background-process-sync.ts:27-60` | after the chat attaches (`OpenAsync`) |
| slow safety-net poll, **only while a running row is on screen** (processes without `notify_on_complete` exit silently) | `use-background-process-sync.ts:11, 104-120` (5 s) | 5 s timer armed only while a row is running, stopped when none is or when the gateway refuses the list |

Reference extras Mercury does not copy: the `agent.terminal.output` discovery probe (`D/app/session/hooks/use-message-stream/gateway-event/desktop-bridge.ts:12-18`),
the live-work roster backstop, focus/visibility refreshes, native notifications, and the rewind kill-all (`composer-status.ts:760-790`).

## 3. Row rules (`D/store/composer-status.ts`)

- Rows keep their place; a status flip is in place; new ones append (`reconcileBackgroundProcesses`, `:489-585`).
- `exit_code` non-zero = failed; a missing code on an exited process is not a failure (`:466-477`).
- A finished row clears itself: 4 s after a clean exit, 12 s after a failure so its code stays readable (`:253-254`, armed `:555-575`).
- A dismissed id (clear or kill) stays gone while the registry still lists it, and is forgotten once the registry stops listing it (`:248, :536-545`).
- Kill drops the row only after `process.kill` answers; on an error the row stays (`stopBackgroundProcess`, `:711-745`).

## 4. Mercury specifics

- **Remote gateways:** every RPC goes through the chat's own `IGatewayRpc`, so a remote chat asks its own machine; no global gateway is used.
- **Elapsed:** a running row counts from `now - uptime_seconds` at first sight and keeps that start (later uptimes only drift by the poll delay). The run time of a finished row is known only when Mercury saw it run (`now at exit - start`); a process first met already exited shows no time.
- **Output:** the strip reads `output_tail` from the same list; an open row also triggers a read every 2 s.
- **Kill:** inline confirm drawn like the permission prompt (`.pc-confirm`), not a modal.
- **Not verified live:** the list and kill shapes are from source and unit-tested against the fake gateway; no real gateway was asked.
