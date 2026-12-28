# Bot Chat protocol

Every Hermes bot agent has ONE permanent chat: the session titled exactly `Bot Chat` on that agent's profile.
Read from Hermes desktop's Bot Mode (`apps/desktop/src/plugins/hermes-bots/`, `apps/desktop/src/AGENTS.md`
"Bot Mode") and the gateway (`tui_gateway/methods_profiles.py`, `tui_gateway/methods_session.py`). Mercury never
patches Hermes; this file is what Mercury relies on.

## Identity

- Identity is `(profile, title == "Bot Chat")`, nothing else. The state DB's `UNIQUE(title)` index makes it a
  registry of at most one row per profile. **Never store or pin a session id** (the old pointer design dangled
  and lost chats). Mercury keeps no id between launches: the id comes from the roster or a title lookup each time.
- The session is born hidden (`session.create {hidden: true}`) so the gateway's sidebar listings never return it.
  Desktop also filters any row titled `Bot Chat` out of its search hits (`use-simplified-session-search.ts`).
- Compression rotates the live tip: the registry row (`id`) stays the root, `resolved_id` is the current segment.
  Open the tip; a tab titled `Bot Chat` keyed to an older segment is stale and is re-pointed
  (`isStaleBotChatTile` in `canonical-chat.ts`).
- Source of an existing Bot Chat is `local` or `gui`, never a messaging platform, so Mercury's messaging send
  guard (`ChatSession.MessagingPlatform`, keyed on the session's `source`) does not apply to it.

## Which profiles are bots

Hermes desktop draws no line: with the Bot Mode plugin loaded, every agent row in its sidebar opens that agent's
Bot Chat (`simplified-bot-chat-row.tsx`, `portal-agent-groups.tsx`); the default agent included. `profiles.list`
has no `is_bot` flag, and Mercury draws no line either: every listed agent, on this device and on every remote,
gets the pinned Bot Chat row, whether or not Bot Mode ever touched it (`ui_meta["hermes-bots"]` and
`canonical_session` only decorate it: title/colour, and the existing chat's preview). The first click on an agent
without a Bot Chat creates it (see below), through that agent's own machine. The row stays visible while the
agent's card is collapsed (it is the agent's main chat); collapsing hides only the other chats.

Profiles with `ui_meta["hermes-bots"].hidden == true` are not listed at all (unchanged).

## Roster call

`profiles.list {include_sessions?: true}` (JSON-RPC; Mercury already sends `{}`; default includes sessions), on
each machine's own gateway. Row fields Mercury reads: `name`, `path`, `is_default`, `display_name`, `has_avatar`,
`ui_meta`, and

```
canonical_session: null | {
  id,            // registry row (root of the lineage)
  resolved_id,   // compression tip: the session to open
  root_title, title,
  preview,       // latest message text (the second line of the row)
  started_at, last_active (unix s), message_count, live_message_count
}
```

`canonical_session` is resolved server-side by title (`_canonical_session_row`); archived rows read as absent
except accidental reaper archives, which the gateway resurrects. Remote machines answer the same call; each
`GatewayHost` has its own catalog, so remote bots get the row with no extra code.

## Lookup (when the roster hint is missing or stale)

`session.list {profile, title: "Bot Chat", include_hidden: true, limit: 200}`; the row with
`root_title == "Bot Chat"` (or, without `root_title`, `title == "Bot Chat"`) is the registry row, `resolved_id` its tip.
If rows came back but none match, the gateway ignored the `title` filter: scan again with `limit: 10000`.
If still nothing and the roster named an id, probe `session.info {session_id}`: a live (not archived) row titled
`Bot Chat` is the chat; `not_found` is absence; any other failure is NOT absence.
**Fail closed**: a failed lookup throws, it never reads as "no Bot Chat" (the one way to fork the forever-chat).

## Creation (first click, no row)

1. Look up (above). Found: open it.
2. `session.create {profile, title: "Bot Chat", hidden: true, follow_profile_config: true}` → `session_id`
   (runtime) + `stored_session_id`.
3. `session.title {session_id: runtime, title: "Bot Chat"}` materialises the lazy row and takes the title.
4. Adopt-before-mint: a title rejection matching `already in use` means another writer won. Re-run the lookup,
   else take the holder id named in the message (`already in use by session <id>`, verified by `session.info`),
   and open that; the stray lazy row is abandoned (the gateway prunes it). Never prompt into the stray.
5. Any other `session.title` failure (an old gateway) fails closed in Mercury. Desktop falls back to sending
   the intro prompt `Hey, tell me about yourself!`; Mercury never sends a prompt on a click.
6. Creation is single-flight per (machine, profile): a double click mints once.
7. Then open `stored_session_id` as a normal stored chat.

`profile` is omitted for the launch profile (`default`), as for every other Mercury call.

## Every agent has one

When a machine's roster is read (connect, reconnect, the agent list changing, an agent created) and its Mercury plugin
gate is open, Mercury runs the creation above for each listed agent whose roster row names no Bot Chat
(`BotChatDefaults`, the same `BotChatClient.EnsureAsync`: title lookup first, so a Bot Chat that REST `/api/sessions`
hides is found, never doubled). It only creates: no prompt, so no turn starts. An agent is tried once per machine per
run, success or failure; the pinned row's click stays the retry. An offline machine waits for its connection, and a
self-check or headless run creates nothing (they reach real machines). Each outcome is a line in the peer-links log:
`machine=<label> bot-chat <profile> Created|Exists|Failed <reason>`.

## Failed deliveries and sign-in

Everything that reaches an agent's Bot Chat (a `deliver: bot-chat` cron job, `message_agent`, a group hand-off) is a delivery
receipt: `<profile home>/runtime/bot_live_delivery/<delivery id>.json` (`gateway/session_bot.py`,
`gateway/session_bot_mailbox.py`, `bots/live_delivery.py`). Mercury reads them, read-only, through the machine's files API
(`/api/fs/list`, `/api/fs/stat`, `/api/fs/read-text`; the profile homes come from the roster's `path`):

- `status` is `queued`, `claimed`, `ambiguous` (waiting), `settled` (the turn ran), `cancelled` (withdrawn) or `failed`.
  A `failed` receipt carries `error` (the provider's own text, e.g. "No Anthropic credentials found") and a `reason` code.
  A retried delivery's receipt follows the retry's outcome, so `status` is the final word.
- The receipt has no timestamp: the file's change time (`/api/fs/stat` `mtimeMs`) is its time.
- A problem is the newest `failed` receipt that no later `settled` receipt followed (a tie stays shown). Only the newest is
  shown, so dismissing it clears the notice and older failures never resurface. Finished receipts never change and are read
  once; waiting ones are re-read only when their change stamp moves; at most 100 are fetched per agent per pass.
- A failed delivery whose error is about signing in (missing, expired, revoked or rejected credentials, per
  `AgentProblemWording`) is dropped, not dismissed, once the agent's model options report its current provider
  `authenticated` and not `reauth_required`: it is fixed. Other failures (rate limit, unknown) need a later settled receipt
  or Dismiss. A lookup that fails or a row that doesn't say keeps the failure.
- Dismissals are kept in `layout.json` (`DismissedDeliveries`): a failed delivery by its id, a sign-in problem by
  `sign-in:<machine>:<agent>:<provider>:<missing|expired>` (it returns when the problem changes). They apply on every
  machine and in every place the notice shows.
- Sign-in: `GET /api/model/options?profile=<name>` (Hermes's picker payload) lists providers with `is_current` and
  `authenticated` (and `reauth_required`). A current provider that says `authenticated: false`, or that the list omits, is
  "Not signed in to <provider>" (or "Sign-in expired for <provider>" on `reauth_required`).
- Shown as a warning mark on the agent's card (one line) and on its group-settings row; its popover gives the plain reason,
  the fix command (`hermes -p <profile> auth add <provider>`) and Copy / Open agent / Dismiss. The raw error is only under
  "Show details". An open sign-in failure says the message won't re-run by itself.
- Polled when a machine connects (and its agents arrive), then every 2 minutes, connected machines only; a machine that refuses
  the files API (older Hermes) or a lookup that fails is skipped quietly (a pass that times out is logged once per outage).
  A self-check reads none.

## Context menu

Desktop's tab menu omits only Rename on a Bot Chat (`workspaceSessionRenameable`); the roster row's own menu
carries the agent verbs (Edit, Duplicate, New chat with, Open recent session). Mercury's Bot Chat row menu follows
the user's pick: Open in new tab, New window, Open in terminal (local only), Appearance, Copy ID, Branch,
Export; no Rename, Archive, Delete, Pin or Mark as unread (the row is pinned by design, the identity is its
title, and the hidden chat has no server read mark: Mercury's unread dot is its own, per run). Agent verbs stay on the agent header's menu.

## Not carried over

- Avatar images: `has_avatar` / `profiles.get_asset` (data URL) exist, but Mercury's cards and tabs draw the agent's
  colour and initial everywhere; the Bot Chat row and its tab use the same orb.
- Desktop's intro kickoff on New Agent creation and its compat kickoff on old gateways.
