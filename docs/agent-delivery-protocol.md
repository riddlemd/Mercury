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

## The sender's address (what the receiver sees)
Both tools deliver `Message from 🤖 <display name> (@<handle>): <body>`. Hermes's `message_agent` signs with the bare
profile handle (`tools/message_agent_tool.py` `signature`), and the peer route (`hermes peer dm`) carries nothing else
about the sender's machine, so a receiver on another machine that later messages `@<handle>` reaches its own same-named
profile.

- **`agent_message` to a peer** signs with the sender's `reach` from a group it shares with the target
  (`Message from 🤖 Scribe (@laptop/scribe): `): the reach that group file lists for the sender (its `machine/profile`
  fallback when the entry has none). If no shared group lists the sender on this machine, the bare handle stays.
- **`agent_message` to a profile on the same machine** keeps the bare handle: there it is the address `message_agent`
  resolves, while `<this machine>/<profile>` is refused as an unknown peer.
- Why `@machine/profile` and not `handle@machine`: the receiver's `agent_message` takes a reach as typed, and
  `message_agent` routes `<peer>/<agent>` to the peer (`bots/dm_delivery.py` `_PEER_TARGET_RE` and `_dispatch`'s peer
  branch); `handle@machine` goes to the Desktop relay roster there, which knows no peer names. Hermes's own stamp readers
  still work: `bots/delivery_status.py` `_preview` cuts at the first `"): "`; `bots/relay.py` `qualify_sender_stamp`
  rewrites only a slash-free handle (`_SENDER_STAMP_RE`) and leaves this stamp as it is, and only for Desktop-relayed DMs,
  a route `agent_message` never takes.
- **`message_agent` to a group member on a peer** gets a last line in its `message`, added by the Mercury plugin's
  `pre_tool_call` hook (Hermes shallow-merges a `{"action":"modify","args":{"message":…}}` directive into the call's
  arguments before dispatch, `hermes_cli/plugins.py` `_get_pre_tool_call_directive_details`; the signature itself is built
  inside the tool, after the hook, so it can't change):

  ```
  <message>

  Reply to: laptop/scribe
  ```

  The address is the sender's reach from a group it shares with the target. The line is added only when every target is a
  peer route (`<peer>/<agent>`, or a bare registered peer, which reaches that peer's `default`), every one shares a group
  with the sender and all of them know the sender by the same reach (a fan-out carries one body). It is never added to a
  local target (which gets the line below instead), a non-member, a `cancel` call, a message that already has a `Reply to:` line, or when the longer body would
  pass Hermes's `MESSAGE_MAX_CHARS`. Any error leaves the call untouched. Typed `constraints`/`expecting` still follow the
  message in the delivered body, so the line is the message's last line, not always the body's.
- **`message_agent` to agents on the sender's own machine** (plugin 0.7.1) gets a last line too, because a local stamp is
  only the bare handle (`(@scribe)`), and a person with a `scribe` profile on two machines can't tell from the stamp which
  one sent it:

  ```
  <message>

  Reply to: scribe (this machine)
  ```

  `<handle>` is the sender's routing handle in `message_agent`, from Hermes's own `_handle(profile, roster names)` (the
  default profile is `hermes`). The line says "the sender is on the same machine as the chat that got this", so it names no
  machine. It is added only when every target is local (no `<peer>/<agent>` shape, no bare registered peer); a mixed local+peer
  fan-out, a `cancel` call, an empty message, a message that already has a `Reply to:` line and a body that would pass
  `MESSAGE_MAX_CHARS` are skipped, and any error leaves the call untouched. Peer behaviour is unchanged. Mercury's own
  `agent_message` does the same for a member on this machine (its stamp is the bare handle there too): the line goes after the
  body (and after any `Reply needed:` text), before the `(ref …)` tail, and is dropped when it would pass the limit.
- **Mercury's card** reads the machine from either form, drops the `Reply to:` line from the shown body and shows
  `on <Machine>`; for `Reply to: <handle> (this machine)` the machine is the one the chat belongs to, shown by its label, and the
  click opens that machine's agent. Otherwise, for a bare handle that more than one connected machine lists, `machine unknown` with no Bot Chat link
  (`docs/chat-protocol.md` § C.2a). A bare stamp is what Hermes's `message_agent` and plugins older than 0.6.0 send, so it is
  read as a current form, not a migration.

## Same-machine status (bot_delivery.list)
For deliveries between members of a collab group on the same machine, the group tab also shows where each unsettled delivery
stands (queued, picked up, working, waiting on you, failed; `unknown_outcome` is never resent) from Hermes' `bot_delivery.list`,
polled only while the group tab is shown: `docs/collab-groups.md` § Waiting on teammates. The letter cards themselves are unchanged.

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
