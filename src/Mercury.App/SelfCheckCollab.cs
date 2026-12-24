using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Groups;
using Mercury.Core.Groups.Store;
using Mercury.Core.Peers;
using Mercury.Core.Shell;
using Mercury.Core.Tabs;
using Riftway;

namespace Mercury.App;

/// <summary>
/// The self-check's collaboration-settings steps, on an in-memory group store only: a group's settings page (General and Group
/// options written into the group, Rules and the members' instructions against RECORDING souls that never reach a machine, the
/// confirm's request read before anything is sent), the panel's row menu, New group, dragging the rows, and the Settings page's
/// Collab Groups area. Nothing here touches a real machine or the real layout.
/// </summary>
internal static class SelfCheckCollab
{
    /// <summary>Souls held in memory: reads answer <see cref="Soul"/>, writes are recorded.</summary>
    internal sealed class RecordingSouls : ISoulStore
    {
        public List<(string Host, string Profile, string Text)> Saved { get; } = [];

        /// <summary>What every read answers (a step sets a group's block here to stage a SOUL.md left from before the plugin).</summary>
        public string Soul { get; set; } = "I am a check agent.\n";

        public Task<string> ReadAsync(string hostId, string profile, CancellationToken ct) => Task.FromResult(Soul);

        public Task WriteAsync(string hostId, string profile, string text, CancellationToken ct)
        {
            Saved.Add((hostId, profile, text));
            return Task.CompletedTask;
        }
    }

    private const string Pane = ".tabpane.active ";

    /// <summary>
    /// All members, on a temp group of three members (two resolve to this Mac's agent, one is on a machine Mercury doesn't know).
    /// Sends go to a RECORDING sender and the members' Bot Chats are stand-ins, so nothing reaches a real agent or machine.
    /// </summary>
    public static async Task BroadcastAsync(BrowserWindow window, GroupsService groups, TabStore tabs, ShellLayoutStore layout, SelfCheckGroups world, string localAgent,
        Func<string, Func<string, bool>?, int, Task<string>> js, Action<bool, string> check)
    {
        var page = window.WebContents;
        Task<string> Q(string expr, Func<string, bool>? done = null, int tries = 100) => js(expr, done, tries);
        var put = await world.PutAsync("broadcast", $"---\ngroup: Broadcast Check\ngoal: Check all-members sends.\nmembers:\n  - profile: {localAgent}\n    reach: Ann\n    machine: This device\n  - profile: {localAgent}\n    reach: Bo\n    machine: This device\n  - profile: scribe\n    reach: Cy\n    machine: Nowhere\n---\n# Broadcast Check\n\n## Board\n").ConfigureAwait(false);
        if (put is not null) { check(false, $"the check group could not be put in the in-memory store ({put})"); return; }
        var sends = new List<(string Member, string Text)>();
        var chats = new Dictionary<string, IReadOnlyList<ChatMessage>?>();
        GroupsService.CheckSender = (view, text) => { lock (sends) sends.Add((view.Member.Label, text)); return Task.FromResult<string?>(null); };
        GroupsService.CheckTranscripts = view => Task.FromResult(chats.GetValueOrDefault(view.Member.Label));
        var before = tabs.ActiveId;
        var tabsBefore = tabs.Tabs.Count;
        try
        {
            await Q("(async () => { const t = performance.now(); let e; while (!(e = document.querySelector('.group-row[data-group=broadcast]')) && performance.now() - t < 8000) await new Promise(r => setTimeout(r, 50)); e?.click(); return e ? 'ok' : 'missing'; })()", v => v == "ok", 1).ConfigureAwait(false);
            const string View = ".tabpane.active [data-group-view=broadcast]";
            var options = await Q($"document.querySelector('{View} [data-group-to]') ? [...document.querySelectorAll('{View} [data-group-to] option')].map(o => (o.disabled ? 'x' : 'o')).join('') : ''", v => v.Length >= 4, 200).ConfigureAwait(false);
            check(options == "oooo", $"the group's Message list has each member and a selectable All members ('{options}')");
            var first = await Q($"document.querySelector('{View} [data-group-to]').value", null, 1).ConfigureAwait(false);
            check(first.StartsWith(localAgent + "@", StringComparison.Ordinal), $"the first member is chosen by default ('{first}')");

            string Compose(string text) => $$"""
                (() => { const v = document.querySelector('{{View}}'); const to = v.querySelector('[data-group-to]'); to.value = '*'; to.dispatchEvent(new Event('change', { bubbles: true }));
                  const box = v.querySelector('[data-group-input]'); box.value = '{{text}}'; box.dispatchEvent(new Event('input', { bubbles: true })); return 'ok'; })()
                """;
            string SendClick() => "(async () => { const t = performance.now(); let e; while (!(e = document.querySelector('" + View + " [data-group-send]:not(:disabled)')) && performance.now() - t < 5000) await new Promise(r => setTimeout(r, 50)); e?.click(); return e ? 'ok' : 'missing'; })()";
            const string Rows = "[...document.querySelectorAll('" + View + " [data-broadcast-card]')].map(c => [...c.querySelectorAll('.gb-row')].map(r => r.dataset.member + ':' + r.dataset.status).join(',')).join('|')";
            await Q(Compose("Status check please"), null, 1).ConfigureAwait(false);
            await Task.Delay(300).ConfigureAwait(false);
            var placeholder = await Q($"document.querySelector('{View} [data-group-input]').placeholder", null, 1).ConfigureAwait(false);
            check(placeholder == "Message all members", $"All members changes the placeholder ('{placeholder}')");
            await Q(SendClick(), null, 1).ConfigureAwait(false);
            var rows = await Q(Rows, v => v.Contains("Cy:skipped", StringComparison.Ordinal) && !v.Contains("sending", StringComparison.Ordinal), 200).ConfigureAwait(false);
            check(rows == "Ann:waiting,Bo:waiting,Cy:skipped", $"one broadcast card with a row per member: two waiting, the one that isn't online skipped ('{rows}')");
            var detail = await Q($"document.querySelector('{View} [data-broadcast-card] .gb-row[data-member=Cy] .gb-detail')?.textContent ?? ''", null, 1).ConfigureAwait(false);
            check(detail.Contains("not connected", StringComparison.Ordinal), $"the skipped row says why ('{detail}')");
            var note = await Q($"document.querySelector('{View} [data-broadcast-note]')?.textContent ?? ''", null, 1).ConfigureAwait(false);
            check(note.StartsWith("Not sent to Cy", StringComparison.Ordinal), $"the composer names who was skipped ('{note}')");
            string[] expectedMembers;
            lock (sends) expectedMembers = [.. sends.Select(s => s.Member).Order()];
            const string Sent = "[To all members of Broadcast Check]\nStatus check please";
            check(expectedMembers.SequenceEqual(["Ann", "Bo"]) && sends.All(s => s.Text == Sent), $"each online member got one send with the group-wide line first ({sends.Count} sends)");
            var group = tabs.Tabs.First(t => t.Group == "broadcast");
            check(tabs.ActiveId == group.Id && tabs.Tabs.Count == tabsBefore + 1, "the group tab stayed in front: no member's chat came forward");
            var kept = await Q($"document.querySelector('{View} [data-group-to]').value", null, 1).ConfigureAwait(false);
            check(kept == "*", $"the All members choice is kept after sending ('{kept}')");
            // A member's Bot Chat gets the user message; Ann's answers.
            var stamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 1;
            JsonObject Row(string role, string text, long at, long id) => new() { ["role"] = role, ["row_id"] = id, ["timestamp"] = at, ["text"] = text };
            chats["Ann"] = TranscriptBuilder.Build([Row("user", Sent, stamp, 1), Row("assistant", "Build is green.\nAll 12 checks passed.\nNothing else to report.\nSigned off.", stamp + 5, 2)]);
            chats["Bo"] = TranscriptBuilder.Build([Row("user", Sent, stamp + 1, 1)]);
            var answered = "";
            for (var attempt = 0; attempt < 12 && !answered.StartsWith("Ann:answered", StringComparison.Ordinal); attempt++)
            {
                await groups.ReloadAsync("broadcast").ConfigureAwait(false);
                answered = await Q(Rows, null, 1).ConfigureAwait(false);
                if (!answered.StartsWith("Ann:answered", StringComparison.Ordinal)) await Task.Delay(400).ConfigureAwait(false);
            }
            check(answered == "Ann:answered,Bo:waiting,Cy:skipped", $"Ann's reply turns her row to Answered while Bo's still waits ('{answered}')");
            var links = await Q($"[...document.querySelectorAll('{View} [data-broadcast-card] .gb-row')].map(r => r.querySelectorAll('.group-source').length).join(',')", null, 1).ConfigureAwait(false);
            check(links == "1,1,0", $"each row that got the message links to its member's Bot Chat ('{links}')");
            var clamped = await Q($"document.querySelector('{View} .gb-answer .al-text')?.classList.contains('clamp3') + '|' + (document.querySelector('{View} .gb-answer .al-more')?.textContent ?? '')", null, 1).ConfigureAwait(false);
            check(clamped == "true|Show all", $"a long answer is cut to about three lines with Show all ('{clamped}')");
            if (Environment.GetEnvironmentVariable("MERCURY_CHECK_SHOTS") is { } shots) await SelfCheckConnections.ShotAsync(window, shots, "group-broadcast-card.png").ConfigureAwait(false);
            await Q($"document.querySelector('{View} .gb-answer .al-more').click()", null, 1).ConfigureAwait(false);
            var opened = await Q($"document.querySelector('{View} .gb-answer .al-text')?.classList.contains('clamp3') + '|' + (document.querySelector('{View} .gb-answer .al-more')?.textContent ?? '')", v => v.StartsWith("false", StringComparison.Ordinal), 40).ConfigureAwait(false);
            check(opened == "false|Show less", $"Show all opens the whole answer ('{opened}')");
            // What a restart leaves: no record of the send, only the Bot Chats.
            groups.ForgetBroadcasts("broadcast");
            var rebuilt = "";
            for (var attempt = 0; attempt < 12 && rebuilt != "Ann:answered,Bo:waiting,Cy:skipped"; attempt++)
            {
                await groups.ReloadAsync("broadcast").ConfigureAwait(false);
                rebuilt = await Q(Rows, null, 1).ConfigureAwait(false);
                if (rebuilt != "Ann:answered,Bo:waiting,Cy:skipped") await Task.Delay(400).ConfigureAwait(false);
            }
            check(rebuilt == "Ann:answered,Bo:waiting,Cy:skipped", $"after forgetting the send, the card is rebuilt from the Bot Chats alone ('{rebuilt}')");
            // The marker is a setting: off sends the text alone.
            layout.Update(l => l with { Collab = l.Collab with { MarkBroadcast = false } });
            await Q(Compose("Second note"), null, 1).ConfigureAwait(false);
            await Task.Delay(300).ConfigureAwait(false);
            await Q(SendClick(), null, 1).ConfigureAwait(false);
            await Q(Rows, v => v.Split('|').Length == 2, 200).ConfigureAwait(false);
            string plain;
            lock (sends) plain = sends.Count == 4 ? sends[2].Text + "/" + sends[3].Text : $"{sends.Count} sends";
            check(plain == "Second note/Second note", $"with the marker off each member gets the text alone ('{plain}')");
        }
        finally
        {
            layout.Update(l => l with { Collab = l.Collab with { MarkBroadcast = true } });
            GroupsService.CheckSender = null;
            GroupsService.CheckTranscripts = null;
            await world.RemoveAsync("broadcast").ConfigureAwait(false);
            if (tabs.Tabs.FirstOrDefault(t => t.Group == "broadcast") is { } gone) tabs.Close(gone.Id);
            if (before is { } back) tabs.Activate(back);
            await Q("document.querySelector('.group-row[data-group=broadcast]') ? '' : 'gone'", v => v == "gone", 100).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Threads, on a temp group of two members that share this Mac's agent (the second written by host name, so the composer lists them
    /// apart) and one that is offline. Sends go to a RECORDING sender and the members' Bot Chats are stand-ins: a send to one member opens
    /// a thread, the bot-to-bot letters and the answer nest under it, an older finished thread folds and opens again on a click.
    /// </summary>
    public static async Task ThreadsAsync(BrowserWindow window, GroupsService groups, TabStore tabs, SelfCheckGroups world, string localAgent,
        Func<string, Func<string, bool>?, int, Task<string>> js, Action<bool, string> check)
    {
        Task<string> Q(string expr, Func<string, bool>? done = null, int tries = 100) => js(expr, done, tries);
        var host = GroupMembership.ShortHost(GroupsService.LocalNames[0]);
        var put = await world.PutAsync("threads", $"---\ngroup: Threads Check\ngoal: Check threads.\nmembers:\n  - profile: {localAgent}\n    reach: Ann\n    machine: This device\n  - profile: {localAgent}\n    reach: Bo\n    machine: {host}\n  - profile: scribe\n    reach: Cy\n    machine: Nowhere\n---\n# Threads Check\n\n## Board\n").ConfigureAwait(false);
        if (put is not null) { check(false, $"the check group could not be put in the in-memory store ({put})"); return; }
        var sends = new List<(string Member, string Text)>();
        var chats = new Dictionary<string, IReadOnlyList<ChatMessage>?>();
        GroupsService.CheckSender = (view, text) => { lock (sends) sends.Add((view.Member.Label, text)); return Task.FromResult<string?>(null); };
        GroupsService.CheckTranscripts = view => Task.FromResult(chats.GetValueOrDefault(view.Member.Label));
        var before = tabs.ActiveId;
        const string View = ".tabpane.active [data-group-view=threads]";
        const string Threads = View + " [data-thread]";
        try
        {
            await Q("(async () => { const t = performance.now(); let e; while (!(e = document.querySelector('.group-row[data-group=threads]')) && performance.now() - t < 8000) await new Promise(r => setTimeout(r, 50)); e?.click(); return e ? 'ok' : 'missing'; })()", v => v == "ok", 1).ConfigureAwait(false);
            string Compose(string to, string text) => $$"""
                (() => { const v = document.querySelector('{{View}}'); const sel = v.querySelector('[data-group-to]'); sel.value = '{{to}}'; sel.dispatchEvent(new Event('change', { bubbles: true }));
                  const box = v.querySelector('[data-group-input]'); box.value = '{{text}}'; box.dispatchEvent(new Event('input', { bubbles: true })); return 'ok'; })()
                """;
            string SendClick() => "(async () => { const t = performance.now(); let e; while (!(e = document.querySelector('" + View + " [data-group-send]:not(:disabled)')) && performance.now() - t < 5000) await new Promise(r => setTimeout(r, 50)); e?.click(); return e ? 'ok' : 'missing'; })()";
            const string Head = "[...document.querySelectorAll('" + Threads + "')].map(t => [...t.querySelectorAll('.th-line > b')].map(x => x.textContent).join(' → ')).join('|')";
            async Task Reload(Func<Task<bool>> done)
            {
                for (var attempt = 0; attempt < 15 && !await done().ConfigureAwait(false); attempt++)
                {
                    await groups.ReloadAsync("threads").ConfigureAwait(false);
                    await Task.Delay(300).ConfigureAwait(false);
                }
            }

            // 1. A send to one member is a thread of its own: You → Ann, with the status pill.
            await Q($"document.querySelector('{View} [data-group-to]') ? 'ok' : ''", v => v == "ok", 100).ConfigureAwait(false);
            var annKey = await Q($"document.querySelector('{View} [data-group-to]').value", null, 1).ConfigureAwait(false);
            await Q(Compose(annKey, "Please check the build"), null, 1).ConfigureAwait(false);
            await Task.Delay(300).ConfigureAwait(false);
            await Q(SendClick(), null, 1).ConfigureAwait(false);
            var head = await Q(Head, v => v.Length > 0, 200).ConfigureAwait(false);
            string[] sentTo;
            lock (sends) sentTo = [.. sends.Select(x => x.Member + ":" + x.Text)];
            check(head.StartsWith("You → Ann", StringComparison.Ordinal) && !head.Contains('|', StringComparison.Ordinal), $"a send to one member opens a thread 'You → Ann' ('{head}')");
            check(sentTo.SequenceEqual(["Ann:[Via Threads Check group]\nPlease check the build"]), $"the send opens with the via-the-group line ({string.Join(" / ", sentTo)})");
            var pill = await Q($"document.querySelector('{Threads} [data-thread-status-pill]')?.textContent ?? ''", v => v.Length > 0, 40).ConfigureAwait(false);
            check(pill == "Waiting for answer", $"the new thread says it waits for the answer ('{pill}')");

            // 2. The bot-to-bot letters and Ann's answer arrive in the Bot Chats: they nest under the thread.
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            JsonObject Row(string role, string text, long at, long id) => new() { ["role"] = role, ["row_id"] = id, ["timestamp"] = at, ["text"] = text };
            JsonObject Call(string target, string message, long at, string id) => new()
            {
                ["role"] = "tool", ["name"] = "message_agent", ["tool_call_id"] = id, ["timestamp"] = at,
                ["args"] = new JsonObject { ["target"] = target, ["message"] = message },
                ["content"] = "{\"status\":\"queued\",\"delivery_id\":\"d-" + id + "\",\"to\":\"@" + target + "\"}",
            };
            const string First = "[Via Threads Check group]\nPlease check the build";
            chats["Ann"] = TranscriptBuilder.Build([Row("user", First, now - 60, 1), Call("Bo", "Run the smoke test on the Windows build.", now - 50, "c1"),
                Row("assistant", "Bo ran it: all green.\nThe Windows build passes 12 of 12 smoke tests.", now - 10, 3)]);
            chats["Bo"] = TranscriptBuilder.Build([Row("user", "Message from 🤖 Ann (@ann): Run the smoke test on the Windows build.", now - 48, 1), Call("Ann", "Smoke test is green, 12 of 12.", now - 30, "c2")]);
            // What a restart leaves: no record of the send, so the thread is rebuilt from the Bot Chats alone.
            groups.ForgetBroadcasts("threads");
            await Reload(async () => await Q($"document.querySelectorAll('{Threads} [data-thread-child]').length + ''", null, 1).ConfigureAwait(false) == "3").ConfigureAwait(false);
            var kids = await Q($"[...document.querySelectorAll('{Threads} [data-thread-child]')].map(k => k.dataset.threadChild + ':' + [...k.querySelectorAll('.th-line > b')].map(x => x.textContent).join(' → ')).join('|')", v => v.Length > 0, 100).ConfigureAwait(false);
            check(kids.StartsWith("message:Ann → Bo", StringComparison.Ordinal) && kids.Contains("|message:Bo → Ann", StringComparison.Ordinal) && kids.Contains("|answer:Ann → You", StringComparison.Ordinal),
                $"the letters between the bots and Ann's answer nest under the thread, oldest first ('{kids}')");
            var answer = await Q($"(() => {{ const a = document.querySelector('{Threads} .th-answer'); return a ? (a.querySelector('[data-answer-pill]')?.textContent ?? '') + '|' + (a.querySelector('.th-open')?.textContent ?? '') : ''; }})()", v => v.Length > 0, 40).ConfigureAwait(false);
            check(answer == "Answer|Open in Ann's Bot Chat ↗", $"the answer to the person is marked and links to the member's Bot Chat ('{answer}')");
            var links = await Q($"[...document.querySelectorAll('{Threads} .th-kid .th-open')].map(b => b.dataset.source).join(',')", null, 1).ConfigureAwait(false);
            var arrived = await Q($"document.querySelectorAll('{Threads} .th-kid .group-source:not(.th-open)').length + ''", null, 1).ConfigureAwait(false);
            check(links == "0,1,0" && arrived == "1", $"each child keeps its link to the Bot Chat it came from, and a delivered letter links where it arrived ('{links}', {arrived} arrival)");
            var hint = await Q($"[...document.querySelectorAll('{Threads} .th-kid')].map(k => k.dataset.inferred + (k.querySelector('.th-inferred') ? '+hint' : '')).join(',')", null, 1).ConfigureAwait(false);
            check(hint == "true+hint,true+hint,false", $"bot messages grouped by time carry the hover hint, the answer doesn't ('{hint}')");
            var done = await Q($"document.querySelector('{Threads} [data-thread-status-pill]')?.textContent ?? ''", v => v.StartsWith("Done", StringComparison.Ordinal), 100).ConfigureAwait(false);
            check(done.StartsWith("Done · ", StringComparison.Ordinal), $"the thread is Done with its duration ('{done}')");

            // 3. A second send: the first, finished, folds into one line; the newest stays open.
            var boKey = $"{localAgent}@{host}";
            await Q(Compose(boKey, "Now update the notes"), null, 1).ConfigureAwait(false);
            await Task.Delay(300).ConfigureAwait(false);
            await Q(SendClick(), null, 1).ConfigureAwait(false);
            var states = await Q($"[...document.querySelectorAll('{Threads}')].map(t => t.dataset.threadOpen).join(',')", v => v.Split(',').Length == 2, 200).ConfigureAwait(false);
            check(states == "false,true", $"the older finished thread is folded and the newest stays open ('{states}')");
            var folded = await Q($"document.querySelector('{Threads}[data-thread-open=false] .th-collapsed')?.textContent.replace(/\\s+/g, ' ').trim() ?? ''", null, 1).ConfigureAwait(false);
            check(folded == "▸ 1 reply, 2 bot-to-bot messages · expand", $"the folded thread says what it holds ('{folded}')");
            var secondHead = await Q(Head, null, 1).ConfigureAwait(false);
            check(secondHead.Contains("|You → Bo", StringComparison.Ordinal), $"the second thread is You → Bo ('{secondHead}')");

            // 4. Bo works on it: a letter to Ann and Bo's answer fill the newest thread; a picture of both.
            var later = now + 300;
            const string Second = "[Via Threads Check group]\nNow update the notes";
            chats["Bo"] = TranscriptBuilder.Build([Row("user", "Message from 🤖 Ann (@ann): Run the smoke test on the Windows build.", now - 48, 1), Call("Ann", "Smoke test is green, 12 of 12.", now - 30, "c2"),
                Row("user", Second, later, 3), Call("Ann", "Please send me your notes for the board.", later + 20, "c3"), Row("assistant", "Notes merged into the board.", later + 50, 5)]);
            chats["Ann"] = TranscriptBuilder.Build([Row("user", First, now - 60, 1), Call("Bo", "Run the smoke test on the Windows build.", now - 50, "c1"),
                Row("assistant", "Bo ran it: all green.\nThe Windows build passes 12 of 12 smoke tests.", now - 10, 3),
                Row("user", "Message from 🤖 Bo (@" + localAgent + "): Please send me your notes for the board.", later + 22, 4)]);
            await Reload(async () => await Q($"document.querySelectorAll('{Threads}[data-thread-open=true] [data-thread-child]').length + ''", null, 1).ConfigureAwait(false) == "2").ConfigureAwait(false);
            var second = await Q($"(() => {{ const t = document.querySelectorAll('{Threads}')[1]; return t.dataset.threadStatus + ':' + [...t.querySelectorAll('[data-thread-child]')].map(k => k.dataset.threadChild).join(','); }})()", null, 1).ConfigureAwait(false);
            check(second == "done:message,answer", $"the newest thread holds Bo's letter and Bo's answer ('{second}')");
            if (Environment.GetEnvironmentVariable("MERCURY_CHECK_SHOTS") is { } shots) await SelfCheckConnections.ShotAsync(window, shots, "group-threads.png").ConfigureAwait(false);

            // 5. Expanding the folded thread, and the choice is kept through a reload.
            await Q($"document.querySelector('{Threads}[data-thread-open=false] [data-action=thread-expand]').click()", null, 1).ConfigureAwait(false);
            var opened = await Q($"document.querySelectorAll('{Threads}[data-thread-open=true] [data-thread-child]').length + ''", v => v == "5", 100).ConfigureAwait(false);
            check(opened == "5", $"clicking the folded line opens the thread's messages ('{opened}' children shown)");
            await Q($"document.querySelectorAll('{Threads}')[0].querySelector('[data-action=thread-collapse]').click()", null, 1).ConfigureAwait(false);
            await groups.ReloadAsync("threads").ConfigureAwait(false);
            await Task.Delay(500).ConfigureAwait(false);
            var kept = await Q($"[...document.querySelectorAll('{Threads}')].map(t => t.dataset.threadOpen).join(',')", null, 1).ConfigureAwait(false);
            check(kept == "false,true", $"a thread the person closed stays closed after the conversation reloads ('{kept}')");

            // 6. An exchange nobody's send explains is a thread of its own, without 'You'.
            var far = now + 5000;
            chats["Bo"] = TranscriptBuilder.Build([.. new[] { Row("user", "Message from 🤖 Ann (@ann): Run the smoke test on the Windows build.", now - 48, 1) }, Call("Ann", "Smoke test is green, 12 of 12.", now - 30, "c2"),
                Row("user", Second, later, 3), Call("Ann", "Please send me your notes for the board.", later + 20, "c3"), Row("assistant", "Notes merged into the board.", later + 50, 5),
                Call("Ann", "FYI the nightly job failed again.", far, "c4")]);
            await Reload(async () => await Q(Head, null, 1).ConfigureAwait(false) is { } h && h.Split('|').Length == 3).ConfigureAwait(false);
            var botHead = await Q($"[...document.querySelectorAll('{Threads}[data-thread-kind=bots] .th-line > b')].map(x => x.textContent).join(' → ')", v => v.Length > 0, 100).ConfigureAwait(false);
            check(botHead.StartsWith("Bo → Ann", StringComparison.Ordinal) && !botHead.Contains("You", StringComparison.Ordinal), $"an exchange nobody started becomes its own thread, without 'You' ('{botHead}')");
        }
        finally
        {
            GroupsService.CheckSender = null;
            GroupsService.CheckTranscripts = null;
            await world.RemoveAsync("threads").ConfigureAwait(false);
            if (tabs.Tabs.FirstOrDefault(t => t.Group == "threads") is { } gone) tabs.Close(gone.Id);
            if (before is { } back) tabs.Activate(back);
            await Q("document.querySelector('.group-row[data-group=threads]') ? '' : 'gone'", v => v == "gone", 100).ConfigureAwait(false);
        }
    }

    public static async Task GroupPageAsync(BrowserWindow window, GroupsService groups, SelfCheckGroups world, Func<string> groupText, string localAgent, RecordingSouls souls, Func<string, Func<string, bool>?, int, Task<string>> js, Action<bool, string> check)
    {
        var page = window.WebContents;
        Task Run(string script) => page.ExecuteJavaScriptAsync(script);
        Task<string> Q(string expr, Func<string, bool>? done = null, int tries = 100) => js(expr, done, tries);
        string Click(string selector) => $"(async () => {{ const t = performance.now(); let e; while (!(e = document.querySelector('{selector}:not(:disabled)')) && performance.now() - t < 5000) await new Promise(r => setTimeout(r, 50)); e?.click(); return e ? 'ok' : 'missing'; }})()";
        string Set(string selector, string value) => $$"""
            (() => { const e = document.querySelector('{{selector}}'); e.value = '{{value}}'; e.dispatchEvent(new Event('input', { bubbles: true })); e.dispatchEvent(new Event('change', { bubbles: true })); return 'ok'; })()
            """;
        async Task Section(string key)
        {
            await Q(Click($"{Pane}[data-gs-section={key}]"), null, 1).ConfigureAwait(false);
            await Q($"document.querySelector('{Pane}[data-group-settings]')?.dataset.section ?? ''", v => v == key, 100).ConfigureAwait(false);
        }

        // The gear opens the settings in the same tab, with the five sections down the left.
        await Q(Click($"{Pane}[data-action=group-settings]"), null, 1).ConfigureAwait(false);
        var rail = await Q($"[...document.querySelectorAll('{Pane}[data-group-settings] [data-gs-section]')].map(b => b.dataset.gsSection).join(',')", v => v.Length > 0, 100).ConfigureAwait(false);
        var inTab = await Q($"document.querySelector('{Pane}[data-group-view] [data-group-settings]') && !document.querySelector('.agents-dialog-backdrop') ? 'in-tab' : ''", v => v.Length > 0, 20).ConfigureAwait(false);
        check(rail == "general,members,connections,rules,options,board,activity" && inTab == "in-tab", $"the gear opens Group settings in the same tab with its sections (Board included), not a modal ('{rail}')");

        // General: edit the goal and save; only that line of the file changes.
        var before = groupText();
        await Q(Set($"{Pane}[data-field=goal]", "Ship it everywhere"), null, 1).ConfigureAwait(false);
        await Task.Delay(200).ConfigureAwait(false);
        await Q(Click($"{Pane}[data-action=save-general]"), null, 1).ConfigureAwait(false);
        var msg = await Q($"document.querySelector('{Pane}[data-gs-msg=general]')?.textContent ?? ''", v => v.Length > 0, 100).ConfigureAwait(false);
        var after = groupText();
        check(msg == "Saved." && after == before.Replace("goal: Ship the app.", "goal: Ship it everywhere"), $"General saves the goal into the front matter and nothing else moves ('{msg}')");

        // Group options: leader, hand-off, limit and approvals go into the front matter and the rules block.
        await Section("options").ConfigureAwait(false);
        await Q($$"""
            (() => {
              const root = document.querySelector('{{Pane}}[data-group-settings]');
              const lead = root.querySelector('[data-field=leader]'); lead.value = 'laptop/{{localAgent}}'; lead.dispatchEvent(new Event('change', { bubbles: true }));
              const h = root.querySelector('[data-field=handoff]'); h.checked = true; h.dispatchEvent(new Event('change', { bubbles: true }));
              const m = root.querySelector('[data-field=max-exchanges]'); m.value = '6'; m.dispatchEvent(new Event('change', { bubbles: true }));
              const a = root.querySelector('[data-approval=merge]'); a.checked = true; a.dispatchEvent(new Event('change', { bubbles: true }));
              const o = root.querySelector('[data-approval-other]'); o.value = 'send invoices'; o.dispatchEvent(new Event('change', { bubbles: true }));
              return 'ok';
            })()
            """, null, 1).ConfigureAwait(false);
        await Task.Delay(300).ConfigureAwait(false);
        var previewGone = await Q($"document.querySelector('{Pane}[data-options-block]') || [...document.querySelectorAll('{Pane}[data-gs-panel=options] .gs-note')].some(n => n.textContent.includes('What the members will read')) ? 'shown' : 'gone'", null, 1).ConfigureAwait(false);
        await Q(Click($"{Pane}[data-action=save-options]"), null, 1).ConfigureAwait(false);
        await Q($"document.querySelector('{Pane}[data-gs-msg=options]')?.textContent ?? ''", v => v == "Saved.", 100).ConfigureAwait(false);
        var withOptions = groupText();
        check(withOptions.Contains($"leader: laptop/{localAgent}\n", StringComparison.Ordinal) && withOptions.Contains($"- Leader: laptop/{localAgent}.", StringComparison.Ordinal) && withOptions.Contains("handoff: on\n", StringComparison.Ordinal)
            && withOptions.Contains("max_exchanges: 6\n", StringComparison.Ordinal) && withOptions.Contains("needs_approval: [merge, send invoices]\n", StringComparison.Ordinal)
            && withOptions.Contains("<!-- collab-options -->", StringComparison.Ordinal) && withOptions.Contains("## Group options", StringComparison.Ordinal)
            && withOptions.Contains("6 messages", StringComparison.Ordinal) && previewGone == "gone",
            $"Group options write leader, handoff, max_exchanges and needs_approval, and the generated block into the rules; the page shows no preview of that block ('{previewGone}')");

        // Rules: no push any more; every save writes the members' rules files. Long rules warn, naming the member.
        await Section("rules").ConfigureAwait(false);
        var follow = await Q($"(document.querySelector('{Pane}[data-field=rules]') ? 'rules' : '') + '|' + document.querySelectorAll('{Pane}[data-rules-follow], {Pane}[data-gs-panel=member-rules], {Pane}[data-action=update-instructions], {Pane}[data-gs-soul]').length", v => v.StartsWith("rules", StringComparison.Ordinal), 100).ConfigureAwait(false);
        check(follow == "rules|0", $"Rules shows the rules editor with no Members' rules section, Update members' instructions button or SOUL list ('{follow}')");
        await Q($$"""
            (() => { const e = document.querySelector('{{Pane}}[data-field=rules]'); e.value = '# Long rules\n\n' + 'Keep every note short. '.repeat(180); e.dispatchEvent(new Event('input', { bubbles: true })); return 'ok'; })()
            """, null, 1).ConfigureAwait(false);
        await Task.Delay(200).ConfigureAwait(false);
        await Q(Click($"{Pane}[data-action=save-rules]"), null, 1).ConfigureAwait(false);
        var warning = await Q($"document.querySelector('{Pane}[data-rules-warning]')?.textContent ?? ''", v => v.Length > 0, 100).ConfigureAwait(false);
        check(warning.StartsWith($"Would be cut for laptop/{localAgent}", StringComparison.Ordinal), $"rules longer than the plugin serves warn in Group settings, naming the member ('{warning}')");

        // Back on the group page: the same warning, and the members still carrying the group's block in SOUL.md (found on first
        // contact) are listed in one confirm; nothing is written before Move.
        souls.Soul = "I am a check agent.\n\n<!-- collab-group:studio -->\nOld rules.\n<!-- /collab-group:studio -->\n";
        await Q(Click($"{Pane}[data-action=settings-back]"), null, 1).ConfigureAwait(false);
        // The rules warnings and the SOUL.md move sit with the members, on the Members tab.
        await Q(Click($"{Pane}[data-group-tab=members]"), null, 1).ConfigureAwait(false);
        await groups.ScanLeftoversAsync("studio").ConfigureAwait(false);
        var move = await Q($"[...document.querySelectorAll('{Pane}[data-rules-move] [data-move-agent]')].map(a => a.dataset.moveAgent).join(',') + '|' + (document.querySelector('{Pane}[data-group-rules-warning]') ? 'warn' : '')", v => v.Contains(localAgent, StringComparison.Ordinal), 100).ConfigureAwait(false);
        check(move == $"{localAgent}|warn" && souls.Saved.Count == 0, $"the group view lists the agents whose SOUL.md still carries the group's block in one confirm, beside the rules warning, and writes nothing yet ('{move}')");
        if (Environment.GetEnvironmentVariable("MERCURY_CHECK_SHOTS") is { } shots) await SelfCheckConnections.ShotAsync(window, shots, "group-rules-warning.png").ConfigureAwait(false);
        await Q(Click($"{Pane}[data-action=confirm-rules-move]"), null, 1).ConfigureAwait(false);
        var moved = await Q($"[...document.querySelectorAll('{Pane}[data-move-result]')].map(r => r.dataset.moveResult + '=' + r.dataset.outcome).join(',')", v => v.Contains('=', StringComparison.Ordinal), 100).ConfigureAwait(false);
        var groupId = groups.Shared.Find("studio")?.Id ?? "";
        var rulesFile = world.Local.Read(MemberRulesFiles.Rules(world.Local.Home, groupId, localAgent)) ?? "";
        check(moved == $"{localAgent}=moved" && souls.Saved.Count == 1 && souls.Saved[0].Text == "I am a check agent.\n" && rulesFile.Contains("Keep every note short.", StringComparison.Ordinal),
            $"Move writes the member's rules file, then removes only the group's block from its SOUL.md ('{moved}', {souls.Saved.Count} soul writes)");
        souls.Soul = "I am a check agent.\n";
        await groups.ScanLeftoversAsync("studio").ConfigureAwait(false);
        await Q(Click($"{Pane}[data-action=dismiss-rules-move]"), null, 1).ConfigureAwait(false);

        // Rules edit and Reset to default.
        await Q(Click($"{Pane}[data-action=group-settings]"), null, 1).ConfigureAwait(false);
        await Section("rules").ConfigureAwait(false);
        await Q(Click($"{Pane}[data-action=reset-rules]"), null, 1).ConfigureAwait(false);
        var reset = await Q($"document.querySelector('{Pane}[data-field=rules]')?.value ?? ''", v => v.Contains("How to work together", StringComparison.Ordinal), 100).ConfigureAwait(false);
        check(reset.Contains("# Collaboration group: Studio", StringComparison.Ordinal) && !reset.Contains("collab-options", StringComparison.Ordinal), "Reset to default fills the rules from the template with the group's own name, without the options block");
        var rulesPreview = await Q($"document.querySelectorAll('{Pane}[data-gs-panel=rules] .markdown').length + ''", null, 1).ConfigureAwait(false);
        check(rulesPreview == "0", $"the group's rules are a markdown box only, with no rendered preview beside it ({rulesPreview})");
        await Q(Click($"{Pane}[data-action=save-rules]"), null, 1).ConfigureAwait(false);
        await Q($"document.querySelector('{Pane}[data-gs-msg=rules]')?.textContent ?? ''", v => v.StartsWith("Saved", StringComparison.Ordinal), 100).ConfigureAwait(false);
        var saved = groupText();
        var cleared = await Q($"document.querySelectorAll('{Pane}[data-rules-warning]').length + ''", v => v == "0", 100).ConfigureAwait(false);
        check(saved.Contains("## How to work together", StringComparison.Ordinal) && saved.Contains("<!-- collab-options -->", StringComparison.Ordinal) && saved.Contains("### Local Member\n- Now: testing", StringComparison.Ordinal) && cleared == "0",
            "saving the rules replaces the text above the board, keeps the options block, leaves the board alone and clears the warning");

        // Back returns to the group's page.
        await Q(Click($"{Pane}[data-action=settings-back]"), null, 1).ConfigureAwait(false);
        var back = await Q($"document.querySelector('{Pane}[data-group-settings]') ? 'settings' : (document.querySelector('{Pane}[data-group-page]') ? 'group' : '')", v => v == "group", 100).ConfigureAwait(false);
        check(back == "group", "Back returns to the group page");

        // The panel row's menu: right-click opens it with the group's items.
        await Run("document.querySelector('.group-row[data-group=studio]').dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 140, clientY: 160, button: 2 }))").ConfigureAwait(false);
        var items = await Q("[...document.querySelectorAll('.group-actions-menu [role=menuitem]')].map(b => b.dataset.action + (b.getAttribute('aria-disabled') === 'true' ? '!' : '')).join(',')", v => v.Length > 0, 100).ConfigureAwait(false);
        check(items.StartsWith("open,settings,members,connections,rules,options,add-member,", StringComparison.Ordinal) && items.EndsWith("move-up!,move-down!,new-group", StringComparison.Ordinal),
            $"right-clicking a group row opens its menu ('{items}')");
        await Run("document.querySelector('.group-actions-menu [data-action=rules]').click()").ConfigureAwait(false);
        var jumped = await Q($"document.querySelector('{Pane}[data-group-settings]')?.dataset.section ?? ''", v => v.Length > 0, 100).ConfigureAwait(false);
        var menuGone = await Q("document.querySelector('.group-actions-menu') ? 'open' : 'closed'", v => v == "closed", 50).ConfigureAwait(false);
        check(jumped == "rules" && menuGone == "closed", $"a quick jump in the menu opens the group's settings at that section ('{jumped}')");
        await Q(Click($"{Pane}[data-action=settings-back]"), null, 1).ConfigureAwait(false);
    }

    public static async Task PanelAsync(WebContents page, GroupsService groups, ShellLayoutStore layout, TabStore tabs, SelfCheckGroups world, Func<string, Func<string, bool>?, int, Task<string>> js, Action<bool, string> check)
    {
        Task Run(string script) => page.ExecuteJavaScriptAsync(script);
        Task<string> Q(string expr, Func<string, bool>? done = null, int tries = 100) => js(expr, done, tries);
        string Click(string selector) => $"(async () => {{ const t = performance.now(); let e; while (!(e = document.querySelector('{selector}:not(:disabled)')) && performance.now() - t < 5000) await new Promise(r => setTimeout(r, 50)); e?.click(); return e ? 'ok' : 'missing'; }})()";
        string Type(string selector, string value) => $$"""
            (async () => { const t = performance.now(); let e; while (!(e = document.querySelector('{{selector}}')) && performance.now() - t < 5000) await new Promise(r => setTimeout(r, 50)); if (!e) return 'missing'; e.value = '{{value}}'; e.dispatchEvent(new Event('input', { bubbles: true })); return 'ok'; })()
            """;

        // New group from the panel's + : the dialog names where the group would live and has made nothing yet; creating it writes the
        // group into the store (in memory here) from the defaults and opens it.
        var filesBefore = world.Local.Paths.Count;
        await Q(Click(".groups-header [data-action=new-group]"), null, 1).ConfigureAwait(false);
        await Q("document.querySelector('[data-group-new]') ? 'open' : ''", v => v == "open", 100).ConfigureAwait(false);
        await Q(Type("[data-group-new] [data-field=name]", "Fresh Group"), null, 1).ConfigureAwait(false);
        await Q(Type("[data-group-new] [data-field=goal]", "Try things"), null, 1).ConfigureAwait(false);
        var request = await Q("document.querySelector('[data-group-new]')?.dataset.request ?? ''", v => v.Contains("Fresh Group", StringComparison.Ordinal) && v.Contains("Try things", StringComparison.Ordinal), 100).ConfigureAwait(false);
        var homeNote = await Q("document.querySelector('[data-group-new] [data-role=store-home]')?.textContent ?? ''", null, 1).ConfigureAwait(false);
        check(request.Contains("\"goal\":\"Try things\"", StringComparison.Ordinal) && request.Contains("\"home\":\"This device\"", StringComparison.Ordinal) && homeNote.Contains("This device", StringComparison.Ordinal)
            && world.Local.Paths.Count == filesBefore, $"the New group dialog says which machine would hold the group and has written nothing yet ('{request}')");
        await Q(Click("[data-group-new] [data-action=submit-new-group]"), null, 1).ConfigureAwait(false);
        var made = await Q("document.querySelector('.tabpane.active [data-group-view] .group-header h2')?.textContent ?? ''", v => v == "Fresh Group", 150).ConfigureAwait(false);
        var fresh = groups.Shared.Engine.Groups.FirstOrDefault(g => g.Group?.Name == "Fresh Group");
        var text = fresh is null ? "" : world.Local.Read(StorePaths.GroupFile(world.Local.Home, fresh.Id)) ?? "";
        var acts = fresh is null ? [] : await groups.Shared.ActivityAsync(fresh.Key).ConfigureAwait(false);
        check(made == "Fresh Group" && fresh is not null && text.Contains("group: Fresh Group\n", StringComparison.Ordinal) && text.Contains("members: []", StringComparison.Ordinal) && text.Contains("## How to work together", StringComparison.Ordinal)
            && text.Contains("handoff: on", StringComparison.Ordinal) && text.Contains("needs_approval: [merge, push, release, issue]", StringComparison.Ordinal) && text.Contains($"id: {fresh.Id}\n", StringComparison.Ordinal)
            && acts.Any(a => a.Action == "create"),
            "creating the group writes it into the group store from the default template and options, logs 'create', then opens it");

        // No machine can hold the store: the dialog says so and refuses (nothing falls back to a folder).
        await Q(Click("[data-action=new-group]"), null, 1).ConfigureAwait(false);
        await Q("document.querySelector('[data-group-new]') ? 'open' : ''", v => v == "open", 100).ConfigureAwait(false);
        var writesBefore = world.Local.Writes.Count;
        world.Online = false;
        await Q(Type("[data-group-new] [data-field=name]", "Nowhere Group"), null, 1).ConfigureAwait(false);
        var refused = await Q("document.querySelector('[data-group-new] [data-role=no-store]')?.textContent ?? ''", v => v.Length > 0, 100).ConfigureAwait(false);
        var disabled = await Q("document.querySelector('[data-group-new] [data-action=submit-new-group]')?.disabled + ''", v => v is "true" or "false", 20).ConfigureAwait(false);
        check(refused.StartsWith("No machine can hold the group store", StringComparison.Ordinal) && disabled == "true" && world.Local.Writes.Count == writesBefore,
            $"with no machine able to hold the store the New group dialog refuses, and writes nothing ('{refused}')");
        world.Online = true;
        await Q(Click("[data-group-new] [data-action=cancel-new-group]"), null, 1).ConfigureAwait(false);
        await groups.Shared.RefreshAsync().ConfigureAwait(false);

        // Drag: the first row down past the second reorders them, saves the file keys, and opens nothing.
        var drag = await Q("""
            (async () => {
              const list = document.querySelector('.groups-rows[data-sort="groups"]');
              const ids = () => [...list.children].map(c => c.dataset.sortItem).join(',');
              const first = list.children[0], r = first.getBoundingClientRect();
              const before = ids(), active = document.querySelector('.tabpane.active')?.dataset.tab ?? '';
              const o = y => ({ bubbles: true, cancelable: true, clientX: r.left + 20, clientY: y, button: 0, pointerId: 1, isPrimary: true });
              first.dispatchEvent(new PointerEvent('pointerdown', o(r.top + 5)));
              for (let i = 1; i <= 20; i++) { window.dispatchEvent(new PointerEvent('pointermove', o(r.top + 5 + i * 8))); await new Promise(z => setTimeout(z, 16)); }
              window.dispatchEvent(new PointerEvent('pointerup', o(r.top + 165)));
              first.click();
              await new Promise(z => setTimeout(z, 400));
              const leftover = [...list.children].filter(c => c.style.transform).length;
              return before + '>' + ids() + '|' + ((document.querySelector('.tabpane.active')?.dataset.tab ?? '') === active) + '|' + leftover;
            })()
            """, v => v.Length > 0, 100).ConfigureAwait(false);
        var parts = drag.Split('|');
        var orders = parts[0].Split('>');
        check(parts.Length == 3 && orders.Length == 2 && orders[0] != orders[1] && string.Join(",", layout.Layout.GroupOrder) == orders[1] && parts[1] == "true" && parts[2] == "0",
            $"dragging a group row reorders the list, saves the order and opens nothing ('{drag}')");

        // Keyboard alternative: the menu's Move up on the second row.
        var second = orders[1].Split(',')[1];
        await Run($"document.querySelector('.group-row[data-group={second}]').dispatchEvent(new MouseEvent('contextmenu', {{ bubbles: true, cancelable: true, clientX: 140, clientY: 200, button: 2 }}))").ConfigureAwait(false);
        await Q("document.querySelector('.group-actions-menu') ? 'open' : ''", v => v == "open", 100).ConfigureAwait(false);
        await Q(Click(".group-actions-menu [data-action=move-up]"), null, 1).ConfigureAwait(false);
        await Task.Delay(300).ConfigureAwait(false);
        check(string.Join(",", layout.Layout.GroupOrder) == $"{second},{orders[1].Split(',')[0]}", "Move up in the menu swaps the row with the one above and saves it");
        await Q("[...document.querySelectorAll('.groups-rows .group-row')].map(r => r.dataset.group).join(',')", v => v == $"{second},{orders[1].Split(',')[0]}", 100).ConfigureAwait(false);

        // Settings › Collab Groups: its own area with the moved folder row and the new defaults.
        layout.Update(l => l with { Section = ShellSection.Settings });
        await Q(Click("[data-area=collab-groups]"), null, 1).ConfigureAwait(false);
        var rows = await Q("[...document.querySelectorAll('.settings-area[data-area=collab-groups] [data-row]')].map(r => r.dataset.row).join(',')", v => v.Contains("collab-peer-bind", StringComparison.Ordinal), 100).ConfigureAwait(false);
        var folderRow = await Q("document.querySelector('[data-row=groups-folder]') ? 'there' : ''", null, 1).ConfigureAwait(false);
        check(folderRow == "" && rows.StartsWith("new-group,group-store,collab-rules-template,collab-identity,collab-handoff", StringComparison.Ordinal) && rows.EndsWith("collab-peer-bind,collab-peer-restart", StringComparison.Ordinal),
            $"Settings has a Collab Groups area with New group, the store and the defaults, and no groups folder ('{rows}')");
        var bind = await Q("document.querySelector('[data-row=collab-peer-bind] select')?.value ?? ''", v => v.Length > 0, 50).ConfigureAwait(false);
        var template = await Q("document.querySelector('[data-template] textarea')?.value ?? ''", v => v.Length > 0, 50).ConfigureAwait(false);
        check(bind == nameof(PeerBindMode.Tailscale) && template.Contains("How to work together", StringComparison.Ordinal) && !template.Contains("/Users/", StringComparison.Ordinal),
            $"peer links default to Tailscale only and the rules template starts as the built-in rules ('{bind}')");
        var templatePreview = await Q("document.querySelectorAll('[data-template] .markdown').length + ''", null, 1).ConfigureAwait(false);
        check(templatePreview == "0", $"the rules template is a markdown box only, with no rendered preview beside it ({templatePreview})");
        await Q("(() => { const s = document.querySelector('[data-row=collab-peer-bind] select'); s.value = 'AllNetworks'; s.dispatchEvent(new Event('change', { bubbles: true })); return 'ok'; })()", null, 1).ConfigureAwait(false);
        await Task.Delay(300).ConfigureAwait(false);
        var bound = layout.Layout.Collab.PeerBind;
        layout.Update(l => l with { Collab = l.Collab with { PeerBind = PeerBindMode.Tailscale }, Section = ShellSection.Chats });
        check(bound == PeerBindMode.AllNetworks, $"choosing All networks is saved in the layout (and put back here) ({bound})");
    }
}
