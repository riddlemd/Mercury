using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Groups;
using Mercury.Core.Shell;
using Mercury.Core.Tabs;
using Riftway;

namespace Mercury.App;

/// <summary>
/// The self-check for the short-conversation tracker (kind chips, folded acknowledgements, the exchange meter, the loop alert with
/// its actions, the red dot on the group's row, the two Collab settings). It runs on an in-memory store group with stand-in Bot Chats, and
/// every send goes through <see cref="GroupsService.CheckSender"/> (recorded, never delivered). Nothing here touches a real machine
/// or the real layout file.
/// </summary>
internal static class SelfCheckChatter
{
    public static async Task RunAsync(BrowserWindow window, GroupsService groups, TabStore tabs, ShellLayoutStore layout, SelfCheckGroups world, string localAgent,
        Func<string, Func<string, bool>?, int, Task<string>> js, Action<bool, string> check)
    {
        Task<string> Q(string expr, Func<string, bool>? done = null, int tries = 100) => js(expr, done, tries);
        var host = GroupMembership.ShortHost(GroupsService.LocalNames[0]);
        var put = await world.PutAsync("chatter", $"---\ngroup: Chatter Check\ngoal: Check the tracker.\nmax_exchanges: 6\nmembers:\n  - profile: {localAgent}\n    reach: Ann\n    machine: This device\n  - profile: {localAgent}\n    reach: Bo\n    machine: {host}\n---\n# Chatter Check\n\n## Board\n").ConfigureAwait(false);
        if (put is not null) { check(false, $"the check group could not be put in the in-memory store ({put})"); return; }
        var sends = new List<(string Member, string Text)>();
        var chats = new Dictionary<string, IReadOnlyList<ChatMessage>?>();
        GroupsService.CheckSender = (view, text) => { lock (sends) sends.Add((view.Member.Label, text)); return Task.FromResult<string?>(null); };
        GroupsService.CheckTranscripts = view => Task.FromResult(chats.GetValueOrDefault(view.Member.Label));
        var before = tabs.ActiveId;
        var oldCollab = layout.Layout.Collab;
        const string View = ".tabpane.active [data-group-view=chatter]";
        const string Thread = View + " [data-thread-kind=bots]";
        string Click(string selector) => "(async () => { const t = performance.now(); let e; while (!(e = document.querySelector('" + selector + ":not(:disabled)')) && performance.now() - t < 5000) await new Promise(r => setTimeout(r, 50)); e?.click(); return e ? 'ok' : 'missing'; })()";
        async Task Reload(Func<Task<bool>> done)
        {
            for (var attempt = 0; attempt < 15 && !await done().ConfigureAwait(false); attempt++)
            {
                await groups.ReloadAsync("chatter").ConfigureAwait(false);
                await Task.Delay(300).ConfigureAwait(false);
            }
        }
        JsonObject Call(string target, string message, long at, string id) => new()
        {
            ["role"] = "tool", ["name"] = "message_agent", ["tool_call_id"] = id, ["timestamp"] = at,
            ["args"] = new JsonObject { ["target"] = target, ["message"] = message },
            ["content"] = "{\"status\":\"queued\",\"delivery_id\":\"d-" + id + "\",\"to\":\"@" + target + "\"}",
        };
        // Ann and Bo trade letters a minute apart, Ann sending the even ones.
        void Talk(long start, params string[] texts)
        {
            var ann = new List<JsonObject>();
            var bo = new List<JsonObject>();
            for (var i = 0; i < texts.Length; i++)
                (i % 2 == 0 ? ann : bo).Add(i % 2 == 0 ? Call("Bo", texts[i], start + i * 60, $"a{i}") : Call("Ann", texts[i], start + i * 60, $"b{i}"));
            chats["Ann"] = TranscriptBuilder.Build(ann);
            chats["Bo"] = TranscriptBuilder.Build(bo);
        }
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 900;
        string[] loopTalk = ["Please run the smoke test on the Windows build.", "Smoke test is green, 12 of 12 pass.", "Thanks!", "You're welcome", "Great, thanks", "Agreed", "Sounds good 👍"];
        try
        {
            await Q("(async () => { const t = performance.now(); let e; while (!(e = document.querySelector('.group-row[data-group=chatter]')) && performance.now() - t < 8000) await new Promise(r => setTimeout(r, 50)); e?.click(); return e ? 'ok' : 'missing'; })()", v => v == "ok", 1).ConfigureAwait(false);

            // 1. A Result followed by five acknowledgements: chips, the fold line, the Loop pill, the meter, the banner and the red dot.
            Talk(now, loopTalk);
            await Reload(async () => await Q($"document.querySelectorAll('{Thread}').length + ''", null, 1).ConfigureAwait(false) == "1").ConfigureAwait(false);
            var chips = await Q($"[...document.querySelectorAll('{Thread} [data-kind]')].map(c => c.dataset.kind).join(',')", v => v.Length > 0, 100).ConfigureAwait(false);
            check(chips == "request,result", $"a bot-to-bot thread shows a kind chip on its first letter and on the Result, the acks folded away ('{chips}')");
            var chipTip = await Q($"document.querySelector('{Thread} [data-kind=result]')?.title ?? ''", null, 1).ConfigureAwait(false);
            check(chipTip.Contains("pass", StringComparison.OrdinalIgnoreCase) && chipTip.Contains("can be wrong", StringComparison.Ordinal), $"a chip says on hover why it was given ('{chipTip}')");
            var fold = await Q($"(() => {{ const f = document.querySelector('{Thread} [data-ack-fold]'); return f ? f.dataset.count + '|' + f.textContent.replace(/\\s+/g, ' ').trim() + '|' + f.classList.contains('loop') : ''; }})()", v => v.Length > 0, 100).ConfigureAwait(false);
            check(fold.StartsWith("5|⋯ 5 acknowledgements in 4 min", StringComparison.Ordinal) && fold.Contains("“Thanks!”", StringComparison.Ordinal) && fold.Contains("no new work · show", StringComparison.Ordinal) && fold.EndsWith("|true", StringComparison.Ordinal),
                $"five acks fold into one red line with samples, 'no new work' and show ('{fold}')");
            var pills = await Q($"(() => {{ const t = document.querySelector('{Thread}'); return [t.querySelector('[data-loop-pill]')?.textContent, t.querySelector('[data-folded-pill]')?.textContent, t.classList.contains('loop'), t.dataset.threadOpen].join('|'); }})()", null, 1).ConfigureAwait(false);
            check(pills == "Loop · 5 acks in 4 min|5 acks folded|true|true", $"the thread gets the Loop pill, '5 acks folded', a red border and stays open ('{pills}')");
            var meter = await Q($"(() => {{ const m = document.querySelector('{Thread} [data-thread-meter]'); return m ? m.querySelector('.th-meter-label').textContent + ' ' + m.querySelector('[data-meter-count]').textContent + '|' + m.dataset.level + '|' + m.querySelector('i').style.width : ''; }})()", null, 1).ConfigureAwait(false);
            check(meter == "Exchanges 7/6|over|100%", $"the meter reads 7/6 and is red past the limit ('{meter}')");
            var banner = await Q($"[...document.querySelectorAll('{Thread} [data-loop-banner] button')].map(b => b.textContent).join('|')", null, 1).ConfigureAwait(false);
            check(banner == "Ask them to stop…|Open both chats|Not a loop", $"the banner offers the three ways out ('{banner}')");
            var dot = await Q("document.querySelector('.group-row[data-group=chatter] [data-group-loop]')?.title ?? ''", v => v.Length > 0, 100).ConfigureAwait(false);
            var pill = await Q($"document.querySelector('{View} [data-group-loop-pill]')?.textContent.replace(/\\s+/g, ' ').trim() ?? ''", null, 1).ConfigureAwait(false);
            check(dot == "1 thread looping" && pill == "1 thread looping · jump to it", $"the group's row has the red dot and its header the jump pill ('{dot}' / '{pill}')");
            if (Environment.GetEnvironmentVariable("MERCURY_CHECK_SHOTS") is { } shots) await SelfCheckConnections.ShotAsync(window, shots, "group-loop.png").ConfigureAwait(false);

            // 2. Showing the run lists each ack with its chip; hiding folds it again, and the choice is remembered through a reload.
            await Q(Click($"{Thread} [data-action=fold-toggle]"), null, 1).ConfigureAwait(false);
            var acks = await Q($"document.querySelectorAll('{Thread} [data-kind=ack]').length + ''", v => v == "5", 100).ConfigureAwait(false);
            await groups.ReloadAsync("chatter").ConfigureAwait(false);
            await Task.Delay(400).ConfigureAwait(false);
            var kept = await Q($"document.querySelectorAll('{Thread} [data-kind=ack]').length + ''", null, 1).ConfigureAwait(false);
            check(acks == "5" && kept == "5", $"'show' lists the five acks with Ack chips and the run stays open through a reload ({acks}/{kept})");
            await Q(Click($"{Thread} [data-action=fold-toggle]"), null, 1).ConfigureAwait(false);

            // 3. Ask them to stop…: the confirm lists exactly what goes where; nothing is sent until it is confirmed.
            lock (sends) sends.Clear();
            await Q(Click($"{Thread} [data-action=loop-stop]"), null, 1).ConfigureAwait(false);
            var confirm = await Q($"(() => {{ const c = document.querySelector('{Thread} [data-loop-confirm]'); return c ? [...c.querySelectorAll('li')].map(l => l.dataset.stopTo + '=' + l.querySelector('pre').textContent).join('|') : ''; }})()", v => v.Length > 0, 100).ConfigureAwait(false);
            const string Stop = "[Via Chatter Check group]\nStop this exchange: it has no new work. End your turn with NO_REPLY; don't reply to this.";
            int sentBefore;
            lock (sends) sentBefore = sends.Count;
            check(confirm == $"Ann={Stop}|Bo={Stop}" && sentBefore == 0, $"the confirm lists the two recipients and their text, and nothing was sent yet ('{confirm.Replace("\n", "⏎", StringComparison.Ordinal)}', {sentBefore} sent)");
            await Q(Click($"{Thread} [data-action=loop-stop-confirm]"), null, 1).ConfigureAwait(false);
            for (var i = 0; i < 100 && sends.Count < 2; i++) await Task.Delay(50).ConfigureAwait(false);
            string[] recorded;
            lock (sends) recorded = [.. sends.Select(s => s.Member + "=" + s.Text)];
            var result = await Q($"document.querySelector('{View} [data-loop-result]')?.textContent ?? ''", v => v.Length > 0, 100).ConfigureAwait(false);
            check(recorded.Order().SequenceEqual([$"Ann={Stop}", $"Bo={Stop}"]) && result.Contains("Sent to Ann", StringComparison.Ordinal) && result.Contains("Sent to Bo", StringComparison.Ordinal),
                $"confirming records exactly two sends through the check sender, one per member ({recorded.Length}: '{result}')");

            // 4. Not a loop: the alert goes (pill, banner, dot, header pill) while the chatter stays folded.
            await Q(Click($"{Thread} [data-action=loop-dismiss]"), null, 1).ConfigureAwait(false);
            var cleared = await Q($"(() => {{ const t = document.querySelector('{Thread}'); return [t.querySelector('[data-loop-pill]') ? 'pill' : '', t.querySelector('[data-loop-banner]') ? 'banner' : '', t.classList.contains('loop') ? 'red' : '', document.querySelector('{View} [data-group-loop-pill]') ? 'header' : '', t.querySelector('[data-ack-fold]') ? '' : 'unfolded'].join('') || 'clear'; }})()", v => v == "clear", 100).ConfigureAwait(false);
            var gone = await Q("document.querySelector('.group-row[data-group=chatter] [data-group-loop]') ? 'dot' : 'gone'", v => v == "gone", 100).ConfigureAwait(false);
            check(cleared == "clear" && gone == "gone", $"'Not a loop' clears the pill, banner, red border, header pill and the row's dot, keeping the fold ('{cleared}', {gone})");

            // 5. Fold off: each acknowledgement is listed on its own and nothing says 'folded'.
            layout.Update(l => l with { Collab = l.Collab with { FoldAcks = false } });
            var listed = await Q($"(() => {{ const t = document.querySelector('{Thread}'); return t.querySelectorAll('[data-kind=ack]').length + '|' + t.querySelectorAll('[data-ack-fold]').length + '|' + t.querySelectorAll('[data-folded-pill]').length; }})()", v => v == "5|0|0", 100).ConfigureAwait(false);
            check(listed == "5|0|0", $"with 'Fold acknowledgements' off the five acks are listed one by one ('{listed}')");
            layout.Update(l => l with { Collab = l.Collab with { FoldAcks = true } });

            // 6. Two acks and a limit not yet reached: chatter only. The meter is amber at 4/6, nothing alerts outside.
            Talk(now, loopTalk[..4]);
            await Reload(async () => await Q($"document.querySelector('{Thread} [data-meter-count]')?.textContent ?? ''", null, 1).ConfigureAwait(false) == "4/6").ConfigureAwait(false);
            var calm = await Q($"(() => {{ const t = document.querySelector('{Thread}'); return [t.querySelector('[data-thread-meter]').dataset.level, t.querySelector('[data-ack-fold]')?.dataset.count, t.querySelector('[data-folded-pill]')?.textContent, t.querySelector('[data-loop-pill]') ? 'loop' : 'calm', document.querySelector('.group-row[data-group=chatter] [data-group-loop]') ? 'dot' : 'nodot'].join('|'); }})()", v => v.Length > 0, 100).ConfigureAwait(false);
            check(calm == "warn|2|2 acks folded|calm|nodot", $"4 of 6 exchanges is amber, two acks fold, and chatter alone raises nothing ('{calm}')");

            // 7. Settings › Collab Groups: both rows, with their defaults, and the number stays inside 2..20.
            layout.Update(l => l with { Section = ShellSection.Settings });
            await Q(Click("[data-area=collab-groups]"), null, 1).ConfigureAwait(false);
            var rows = await Q("(() => { const f = document.querySelector('[data-row=collab-fold-acks] input'); const n = document.querySelector('[data-row=collab-loop-after] input'); return f && n ? f.checked + '|' + n.value + '|' + n.min + '-' + n.max : ''; })()", v => v.Length > 0, 100).ConfigureAwait(false);
            check(rows == "true|4|2-20", $"Settings › Collab Groups has both rows, folding on and a loop at 4 ('{rows}')");
            await Q("(() => { const n = document.querySelector('[data-row=collab-loop-after] input'); n.value = '99'; n.dispatchEvent(new Event('change', { bubbles: true })); return 'ok'; })()", null, 1).ConfigureAwait(false);
            for (var i = 0; i < 60 && layout.Layout.Collab.LoopAfter != 20; i++) await Task.Delay(50).ConfigureAwait(false);
            check(layout.Layout.Collab.LoopAfter == 20, $"typing 99 saves 20 ({layout.Layout.Collab.LoopAfter})");
        }
        finally
        {
            GroupsService.CheckSender = null;
            GroupsService.CheckTranscripts = null;
            layout.Update(l => l with { Collab = oldCollab, Section = ShellSection.Chats });
            await world.RemoveAsync("chatter").ConfigureAwait(false);
            if (tabs.Tabs.FirstOrDefault(t => t.Group == "chatter") is { } gone) tabs.Close(gone.Id);
            if (before is { } back) tabs.Activate(back);
            await Q("document.querySelector('.group-row[data-group=chatter]') ? '' : 'gone'", v => v == "gone", 100).ConfigureAwait(false);
        }
    }
}
