using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;
using Mercury.Core.Tabs;

namespace Mercury.App;

/// <summary>
/// The self-check's agent-message steps: another agent's message arriving under the gateway's notification kind, and the
/// answer to a message we sent arriving as a finished background process, each drawn through the real message view on a
/// session-less tab (no gateway involved). Both must read as a card with the sender's name and the body already open.
/// </summary>
internal static class SelfCheckAgentMessages
{
    private const string Incoming = "Message from 🤖 Scribe (@scribe): [no reply needed] Release notes are drafted.\n\n- three fixes\n- one **breaking** change\n\nConstraints: read only.";

    public static async Task RunAsync(TabStore tabs, ChatHub hub, Guid back, Func<string, Func<string, bool>?, int, Task<string>> js, Action<bool, string> check)
    {
        var tab = tabs.NewChat(tabs.Tabs[0].Profile);
        await js("document.querySelector('.tabpane.active')?.dataset.tab", v => v == tab.Id.ToString(), 100).ConfigureAwait(false);
        if (hub.Get(tab.Id) is not { } chat)
        {
            check(false, "the agent-message check found its new chat's session");
            return;
        }
        var reply = new JsonObject { ["outcome"] = "@scribe answered.", ["reply"] = "Both files are updated.", ["status"] = "settled", ["delivery_id"] = "d1" }.ToJsonString();
        chat.ApplySynthetic(
        [
            Start("t-in", "internal_notification", Incoming),
            new("message.complete", "agent-check", new JsonObject { ["text"] = "Noted." }),
            Start("t-reply", "process_complete", $"[IMPORTANT: Background process proc_aa11bb22cc33 completed normally (exit code 0).\nCommand: python3 dm_delivery.py --run-delivery query-file /tmp/x hermes -p scribe\nOutput:\n{reply}\n]"),
            new("message.complete", "agent-check", new JsonObject { ["text"] = "Thanks." }),
        ]);

        var cards = await js("""
            (() => {
              const cards = [...document.querySelectorAll('.tabpane.active [data-agent-message]')];
              if (cards.length < 2) return '';
              return cards.map(c => [c.querySelector('.agent-msg-title')?.textContent.trim(), c.querySelector('.agent-msg-tag')?.textContent.trim() ?? '-',
                c.querySelector('.agent-msg-body')?.textContent.replace(/\s+/g, ' ').trim(), c.querySelector('.agent-msg-body')?.classList.contains('clamped') ? 'clamped' : 'open',
                c.querySelector('.agent-msg-body li') ? 'list' : 'flat'].join('|')).join('\n') + '\n' + document.querySelectorAll('.tabpane.active .gateway-notice').length;
            })()
            """, v => v.Length > 0, 100).ConfigureAwait(false);
        var lines = cards.Split('\n');
        check(lines.Length == 3 && lines[0].StartsWith("Message from Scribe|No reply needed|Release notes are drafted.", StringComparison.Ordinal)
                && lines[0].EndsWith("|open|list", StringComparison.Ordinal), $"another agent's message is a card with its sender, a no-reply tag and the body open and rendered ('{lines[0]}')");
        check(lines.Length == 3 && lines[1] == "Reply from scribe|-|Both files are updated.|open|flat", $"an answer to a message we sent is a card titled Reply from the agent (its handle when no roster lists it) ('{(lines.Length > 1 ? lines[1] : cards)}')");
        check(lines.Length == 3 && lines[2] == "0", "neither shows as a quiet notice line");

        tabs.Close(tab.Id);
        tabs.Activate(back);
        await js($"document.querySelector('.tabpane.active')?.dataset.tab", v => v == back.ToString(), 100).ConfigureAwait(false);
    }

    /// <summary>Incoming cards state the sender's machine honestly: from the stamp's reach, from a <c>Reply to:</c> line, a <c>Reply to: … (this machine)</c> line (the chat's own machine), and
    /// "machine unknown" (no Bot Chat link) for a bare handle that two machines list. Fake machines, so no real roster counts.</summary>
    public static async Task RunMachinesAsync(TabStore tabs, ChatHub hub, GatewayPool pool, Guid back, Func<string, Func<string, bool>?, int, Task<string>> js, Action<bool, string> check)
    {
        IReadOnlyList<(string, Mercury.Core.Sessions.ProfileInfo)> agents =
        [
            ("sc-laptop", new Mercury.Core.Sessions.ProfileInfo("scribe", "/none/1", "Scribe", "#3366cc", false, false)),
            ("sc-studio", new Mercury.Core.Sessions.ProfileInfo("scribe", "/none/2", "Scribe", "#cc6633", false, false)),
            (GatewayPool.LocalId, new Mercury.Core.Sessions.ProfileInfo("scribe", "/none/3", "Scribe", "#33cc66", false, false)),
        ];
        // The new chat lives on This device, so a "(this machine)" sender resolves to it by its label.
        var here = pool.Find(GatewayPool.LocalId)?.Label ?? "This device";
        IReadOnlyList<SenderMachine> machines = [new("sc-laptop", "Laptop", ["Laptop"]), new("sc-studio", "Studio", ["Studio", "studio-mac"]), new(GatewayPool.LocalId, here, [here])];
        pool.SenderPlaces = () => (agents, machines);
        var tab = tabs.NewChat(tabs.Tabs[0].Profile);
        try
        {
            await js("document.querySelector('.tabpane.active')?.dataset.tab", v => v == tab.Id.ToString(), 100).ConfigureAwait(false);
            if (hub.Get(tab.Id) is not { } chat)
            {
                check(false, "the sender-machine check found its new chat's session");
                return;
            }
            chat.ApplySynthetic(
            [
                Start("t-a", "internal_notification", "Message from 🤖 Scribe (@laptop/scribe): From the stamp."),
                new("message.complete", "agent-check", new JsonObject { ["text"] = "Noted." }),
                Start("t-b", "internal_notification", "Message from 🤖 Scribe (@scribe): From the line.\n\nReply to: studio-mac/scribe"),
                new("message.complete", "agent-check", new JsonObject { ["text"] = "Noted." }),
                Start("t-c", "internal_notification", "Message from 🤖 Scribe (@scribe): Bare handle."),
                new("message.complete", "agent-check", new JsonObject { ["text"] = "Noted." }),
                Start("t-d", "internal_notification", "Message from 🤖 Scribe (@scribe): From this machine.\n\nReply to: scribe (this machine)"),
                new("message.complete", "agent-check", new JsonObject { ["text"] = "Noted." }),
            ]);
            var cards = await js("""
                (() => {
                  const cards = [...document.querySelectorAll('.tabpane.active [data-agent-message]')];
                  if (cards.length < 4) return '';
                  return cards.map(c => [c.querySelector('.agent-msg-title')?.textContent.trim(), c.querySelector('.agent-msg-machine')?.textContent.trim() ?? '-',
                    c.querySelector('button.agent-msg-who') ? 'link' : 'plain', c.querySelector('.agent-msg-who')?.title ? 'tip' : 'notip',
                    c.querySelector('.agent-orb')?.textContent.trim(), c.querySelector('.agent-msg-body')?.textContent.replace(/\s+/g, ' ').trim()].join('|')).join('\n');
                })()
                """, v => v.Length > 0, 100).ConfigureAwait(false);
            var lines = cards.Split('\n');
            string Line(int i) => i < lines.Length ? lines[i] : cards;
            check(lines.Length == 4 && lines[0] == "Message from Scribe|on Laptop|link|tip|S|From the stamp.", $"a stamp with the sender's reach shows 'on Laptop' and opens that machine's agent ('{Line(0)}')");
            check(lines.Length == 4 && lines[1] == "Message from Scribe|on Studio|link|tip|S|From the line.", $"a Reply to line names the machine by its label and leaves the body ('{Line(1)}')");
            check(lines.Length == 4 && lines[3] == $"Message from Scribe|on {here}|link|tip|S|From this machine.", $"a 'Reply to: scribe (this machine)' line shows 'on {here}', opens this machine's agent and is hidden from the body ('{Line(3)}')");
            check(lines.Length == 4 && lines[2] == "Message from Scribe|machine unknown|plain|tip|S|Bare handle.", $"a bare handle two machines list reads 'machine unknown' with no Bot Chat link ('{Line(2)}')");
        }
        finally
        {
            pool.SenderPlaces = null;
            tabs.Close(tab.Id);
            tabs.Activate(back);
            await js($"document.querySelector('.tabpane.active')?.dataset.tab", v => v == back.ToString(), 100).ConfigureAwait(false);
        }
    }

    private static GatewayEvent Start(string turn, string kind, string text) =>
        new("message.start", "agent-check", new JsonObject { ["turn_id"] = turn, ["display_kind"] = kind, ["text"] = text });
}
