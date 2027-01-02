# Notifications

When a chat needs you and the Mercury window it lives in (the main window or a chat in its own window) isn't
focused, Mercury does what Hermes desktop does (`apps/desktop/electron/notification-ipc.ts`):

- shows a native notification (a toast on Windows, Notification Center on macOS, the desktop's notification service
  on Linux), with the system's notification sound unless **Play sound** is off;
- flashes that window: the taskbar button on Windows and the urgency hint on Linux (`BaseWindow.FlashFrame(true)`), and
  on macOS a Dock bounce that keeps going until Mercury is brought forward (`AppDock.Bounce(DockBounceType.Critical)`,
  through `DockAttention`; `FlashFrame` bounces only once there, which is easy to miss). It stops when the window gains
  focus (`FlashFrame(false)` / `AppDock.CancelBounce`), and a window that is already flashing is never flashed again.

Nothing happens while the chat's window has focus.

## Events

| Event | Title | Body |
| --- | --- | --- |
| Approval needed (`approval.request` event or `approval` request frame) | `<Agent> needs approval` | the command, or the description when there is no command (the card's text), on one line |
| Question (`clarify.request` event or `clarify` request frame) | `<Agent> has a question` | the question, on one line |
| Turn finished (`message.complete`, not interrupted) | `<Agent> finished` | the reply's first non-empty line, without a leading heading, quote or bullet marker; `Message complete.` when empty |
| Turn failed (`message.complete` with `status: error`) | `<Agent> hit an error` | the error's first line; `The turn failed.` when empty |
| A followed chat with no tab starts waiting | `<Agent> is waiting for you` | the chat's title |
| A scheduled run's result arrives in the agent's Inbox ([schedule-results.md](schedule-results.md)) | `<Agent> has a scheduled result` | `<job>: <preview>`, `<job> failed: <preview>`, or `N new results (k failed): <jobs>` |

Bodies are trimmed to one line and capped at 140 characters with `…` (Hermes desktop's `TURN_DONE_BODY_MAX`); the
agent's name is capped at 60. `<Agent>` is the agent's display name, with its machine added when two machines have
an agent of that name.

Never notified:

- a card or turn end that was already there when the chat opened (the snapshot's prompts and the replay ring are
  history), and a re-delivered completion;
- a turn the user stopped (`status: interrupted`);
- the end of a turn a gateway notice opened (a background process or subagent finishing, model switch,
  auto-continue) or a hidden turn: that is not the user's work finishing. Its failure still notifies;
- subagent events inside a turn, and background process notices themselves.

The decision logic lives in `Mercury.Core.Attention` (`AttentionCenter`, `AttentionText`, `WaitingWatch`); the
signals come from `ChatSession.NeedsUser`, forwarded per tab by `ChatHub.NeedsUser`.

## Followed chats

An agent's chats in the chats panel that aren't open in a tab have no live events, only their machine's status list
(`GatewaySessionSource.ParseActive`). `WaitingWatch` turns a chat's change to `waiting` into one notice. A machine's
first reading is its baseline, so chats already waiting at start or after a reconnect don't all notify at once. The
status can't say whether the chat waits on an approval or a question, so either switch lets it through. Only the
agent's own chats count (the panel's rows), not its messaging or scheduled chats, and finishing is not notified for
these: busy bots would otherwise notify on every scheduled run, as Hermes desktop avoids for unknown sessions.
Scheduled runs filed into an agent's Inbox are the exception: they notify once as results
([schedule-results.md](schedule-results.md)), with the agent's first Inbox listing as the baseline.

## Dedupe and replacement

The same chat and kind within 2 s is one event (Hermes desktop uses 1 s; a request frame can trail its event a
little). A newer notice for a chat closes the older one (`Notification.Close`), so a chat never has more than one
notice on screen. A chat's notice also closes once the person is looking at the chat: its tab in front of a window
that has focus, when the window gains focus or the tab comes forward in the focused main window
(`AttentionCenter.Viewed`; Hermes desktop does the same, db79080fe0). A chat in a background tab keeps its notice.

## Clicking a notice

The chat's window comes forward (shown and focused), then its tab is activated, then its waiting card (approval or
question) scrolls into view with its first button focused (`mercury.revealPrompt`); with no card, the composer gets
the keyboard. A followed chat opens in a tab first. A scheduled result opens its run as a chat and marks it read;
a notice for several results opens the Scheduled jobs page.

## Settings

Settings › Notifications, kept in `layout.json` (`Notifications`), all on by default:

- **Allow notifications**: off turns off every notification and the flash; the switches below grey out.
- **An agent needs approval**, **An agent has a question**, **An agent finished**, **An agent hit an error**.
  **An agent finished** also covers scheduled results.
- **Play sound**: off shows notifications silently (`Notification.Silent`).

When `Notification.IsSupported()` is false (e.g. a macOS build run outside its bundle), Mercury still flashes or
bounces and the Allow row says so in one line.

macOS asks once, on the first notification, whether Mercury may show notifications (Riftway requests alert, sound and
badge authorization); denying it there turns off the notices, not the Dock bounce.

## Headless runs

Headless, self-check and capture runs never post a real notification or flash a window (`SilentNotifier`, no
`FlashFrame`). The self-check's attention step swaps in a recording notifier and a stand-in window.

## The Windows taskbar flash before this feature

Before this feature Mercury had no notification or attention code: no `FlashFrame`, `Notification`, `Dock.Bounce`
or beep. Its only window-focus calls are `ChatWindows.TryFocus` and `ChatWindows.Open` (`window.Focus()`), and every
caller of those runs from a click or key inside Mercury (opening a chat that already has its own window), never
from a chat event. So no Mercury code asked for attention on Windows. A flash seen there would come from Windows
itself, which flashes a background window's taskbar button when it is refused the foreground: that needs a
foreground request from Riftway or Chromium rather than Mercury. A known path is Riftway's second-instance handling
(`RiftwayApp.OnSecondInstance` focuses every window when Mercury is started again while running). This is unverified
on Windows.
