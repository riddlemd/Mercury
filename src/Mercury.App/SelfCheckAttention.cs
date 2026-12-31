using System.Text.Json.Nodes;
using Mercury.Core.Attention;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;
using Mercury.Core.Tabs;
using Riftway;

namespace Mercury.App;

/// <summary>
/// The self-check's attention steps (docs/notifications.md), on a recording notifier and a stand-in window that is never
/// focused: an approval arriving in a background tab gives one notice with the agent's title and asks for one flash;
/// focusing the window stops it; the same event again is dropped; clicking the notice activates the tab and puts the
/// keyboard on its approval card. The approval is applied locally to a session-less tab: nothing reaches a gateway,
/// the OS's notification centre or the Dock.
/// </summary>
internal static class SelfCheckAttention
{
    private sealed class Recorder : IAttentionNotifier
    {
        public List<(AttentionNotice Notice, Action Click)> Shown { get; } = [];
        public bool IsSupported => true;
        public IShownNotice? Show(AttentionNotice notice, Action clicked) { lock (Shown) Shown.Add((notice, clicked)); return null; }
    }

    private sealed class StandIn : IAttentionWindow
    {
        public List<bool> Flashes { get; } = [];
        public bool IsFocused => false;
        public void Flash(bool on) { lock (Flashes) Flashes.Add(on); }
    }

    public static async Task RunAsync(BrowserWindow window, AttentionService attention, TabStore tabs, ChatHub hub,
        Func<string, Func<string, bool>?, int, Task<string>> js, Action<bool, string> check)
    {
        // Settings › Notifications: the master switch, one per event and Play sound, all on by default (opened and closed, nothing saved).
        var rows = await js("""
            (async () => {
              const wait = async (f, ms) => { const s = performance.now(); while (performance.now() - s < ms) { const v = f(); if (v) return v; await new Promise(r => setTimeout(r, 50)); } return null; };
              document.querySelector('#rail-settings')?.click();
              const nav = await wait(() => [...document.querySelectorAll('.settings-page nav button, .settings-page [aria-current], .settings-page button')].find(b => b.textContent.trim() === 'Notifications'), 4000);
              nav?.click();
              const allow = await wait(() => document.querySelector('.settings-page input[aria-label="Allow notifications"]'), 4000);
              const labels = ['Allow notifications', 'An agent needs approval', 'An agent has a question', 'An agent finished', 'An agent hit an error', 'Play sound'];
              const state = labels.map(l => document.querySelector(`.settings-page input[aria-label="${l}"]`)?.checked ?? 'missing').join(',');
              const note = document.querySelector('[data-notify-unsupported]') ? 'note' : 'no note';
              document.querySelector('#settings-close')?.click();
              return `${allow ? 'found' : 'no row'}|${state}|${note}`;
            })()
            """, null, 1).ConfigureAwait(false);
        check(rows == "found|true,true,true,true,true,true|no note",
            $"attention: Settings › Notifications lists Allow notifications, the four events and Play sound, all on by default ({rows})");

        var recorder = new Recorder();
        var stand = new StandIn();
        var real = attention.UseForCheck(recorder, _ => stand);
        var back = tabs.ActiveId;
        var tab = tabs.NewChat(ChatHub.LaunchProfile, "Attention check");
        // The approval lands in a tab the person isn't looking at, so the click has a tab to bring forward.
        var other = tabs.NewChat(ChatHub.LaunchProfile, "Attention check (front)");
        try
        {
            var session = hub.Get(tab.Id);
            check(session is not null, "attention: a background tab has a chat session to signal from");
            if (session is null) return;
            static GatewayEvent Approval(string id) => new("approval.request", null,
                JsonNode.Parse($$"""{"kind":"approval","prompt_id":"{{id}}","command":"echo attention-check","choices":["once","deny"]}"""), null);

            session.ApplySynthetic([Approval("attention-1")]);
            var shown = recorder.Shown.ToList();
            check(shown.Count == 1 && shown[0].Notice == new AttentionNotice($"{ChatHub.LaunchProfile} needs approval", "echo attention-check", false),
                $"attention: an approval in an unfocused window shows one notice with the agent's title and the command ({string.Join(" | ", shown.Select(n => n.Notice))})");
            check(stand.Flashes.SequenceEqual([true]) && ReferenceEquals(attention.AdapterOf(window), stand),
                $"attention: the main window is asked to flash once ({string.Join(",", stand.Flashes)})");

            attention.Center.WindowFocused(attention.AdapterOf(window)!);
            check(stand.Flashes.SequenceEqual([true, false]), $"attention: focusing the window stops the flash ({string.Join(",", stand.Flashes)})");

            session.ApplySynthetic([Approval("attention-2")]);
            check(recorder.Shown.Count == 1, $"attention: a second approval for the same chat within a moment is not a second notice ({recorder.Shown.Count})");

            if (shown.Count == 1) shown[0].Click();
            var focus = await js("""
                (async () => {
                  const s = performance.now();
                  while (performance.now() - s < 4000) {
                    const card = document.activeElement?.closest('.tabpane.active .prompt-card');
                    if (card) {
                      // The tab switch's own focus handling arrives a moment later: the card must still hold the keyboard after it.
                      await new Promise(r => setTimeout(r, 1000));
                      const still = document.activeElement?.closest('.tabpane.active .prompt-card');
                      return still ? 'card:' + still.dataset.prompt : 'lost to ' + (document.activeElement?.className || document.activeElement?.tagName);
                    }
                    await new Promise(r => setTimeout(r, 50));
                  }
                  const pane = document.querySelector('.tabpane.active');
                  return 'focus on ' + (document.activeElement?.className || document.activeElement?.tagName) + ', cards in front tab ' + (pane?.querySelectorAll('.prompt-card').length ?? 'no pane');
                })()
                """, null, 1).ConfigureAwait(false);
            check(tabs.ActiveId == tab.Id && focus.StartsWith("card:attention-", StringComparison.Ordinal),
                $"attention: clicking the notice brings its tab forward and puts the keyboard on the approval card ({focus})");
        }
        finally
        {
            attention.UseForCheck(real, null);
            tabs.Close(other.Id);
            tabs.Close(tab.Id);
            if (back is { } id) tabs.Activate(id);
        }
    }
}
