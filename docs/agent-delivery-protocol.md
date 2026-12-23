# Agent delivery protocol (message_agent, agent_message)

How Mercury shows a bot's message to a teammate bot as a letter card, with the teammate's answer attached.
Code: `src/Mercury.Core/Chat/AgentDelivery.cs`, card `src/Mercury.App/AgentLetterCard.razor`.

## The call
Assistant tool call `message_agent` (Hermes, Bot Chat only) or `agent_message` (the Mercury plugin's twin for any chat,
`docs/mercury-plugin.md` § agent_message: same arguments without `cancel`, same ack and notices), arguments
`{target, message, constraints?, expecting?, expects_reply?, cancel?}`.
`target` may hold several names separated by commas (one card lists them all); a name may be `@handle`, `handle@connection`
or `peer/handle` (Mercury reads the last path part, `@`-suffix removed, lowercased). A call with a non-empty `cancel` is a
withdrawal, not a message: it stays an ordinary tool step.
`expects_reply: false` (or the string `"false"`) means no answer will come: the card says "No reply expected".

## The ack (tool result)
JSON, one of:
- `{"status":"queued","delivery_id","to","process_id","reply_delivery","target_state","detail"}` for one target.
- `{"status":"queued"|"failed","fan_out":[{"to","delivery_id"|"error"}],"process_id"?,"detail"}` for several (an entry
  with `error` queued nothing; a failed runner start can mark entries failed under a `queued` top level).
- A refusal: `{"error","reason","teammates"?}` with **no `status`**.
- `status` `failed` or `cancelled`: nothing queued. `ambiguous` may have landed, so it counts as sent (as in Electron's
  `agent-delivery.tsx`). `reply_delivery: "poll"` means the answer comes from `process(wait)`, not a notice (not drawn).

Card status: Sending (no result yet) → Queued → Answered (every sent target settled) / Not answered (`pending`) /
Failed (refusal, every target unsent, or the answer was `failed`/`cancelled`/`ambiguous`). A refusal shows its `error` text.

## The answer
Delivered later as a USER row, `display_kind: process_complete`, content
`[IMPORTANT: Background process <proc_id> completed … Command: …\nOutput:\n<json>\n]` + an internal-notification footer.
`<json>` is `{"outcome","reply","status","delivery_id"}` for one target, or
`{"outcome","replies":[{"to","delivery_id","status","reply"|"error"|"detail"}],"settled","of"}` for a fan-out.
Runner statuses: `settled`, `pending`, `failed`, `cancelled`, `ambiguous`.
A peer target's runner (`… peer dm <peer>/<agent>` on the Command line) prints `hermes peer dm`'s plain text instead: the
answer (exit code 0, read as `settled`), the failure (other exit codes, `failed`), or "The reply cannot come back on this
call" when the peer kept the message in its own Bot Chat; that one is no answer, the card keeps waiting and the notice stays.
For `agent_message`, the plugin's reply keeper then sends a later notice with the usual `{outcome,status,reply|error,
delivery_id,to}` JSON under the same `delivery_id`; the newest answer for a delivery wins.

## Pairing and folding
- Key: `delivery_id` (a fan-out entry's own id), else the `process_id` the ack named.
- The gateway's `session.transcript` projection **omits the tool result** of `message_agent` (only `write_file`, `patch`,
  `skill_manage`, `clarify` keep theirs), so a stored chat has no ack. Then an answer goes to the earliest earlier
  ack-less call that expects a reply and still waits, preferring the one sent to the teammate the answer names (the outcome
  line `@handle …` or the runner's `-p <profile>`; `default` names nobody). Fan-out entries name their target in `to`.
- Live, `tool.complete` carries the full ack, so the exact id pairing applies.
- The notice arrives live through `message.start` (`display_kind` + `text`) and from the pending queue as
  `automation: true`; both end in the same notice message. `AgentDelivery.Attach` runs after a notice is added and after
  history pages join; it attaches answers to the call's `ToolPart.Replies` (touching the bubble so the card repaints) and
  sets `ChatMessage.Folded` on a notice whose every answer found its card (a batch with an unrelated process stays visible).
  `ChatView` does not draw folded notices.
