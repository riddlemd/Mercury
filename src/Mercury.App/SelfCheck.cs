using System.Diagnostics;
using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;
using Mercury.Core.Shell;
using Mercury.Core.Tabs;
using Riftway;

namespace Mercury.App;

/// <summary>--self-check: drives the real window, prints PASS/FAIL per behaviour and returns the exit code.</summary>
internal static class SelfCheck
{
    // This device's agent cards only: a --remotes run lists each remote's cards too.
    private const string LocalCards = "'.device-group:has(> .device-header[data-device=local]) .profile-card'";

    public static async Task<int> RunAsync(BrowserWindow window, GatewayService gateway, TabStore tabs, ShellLayoutStore layout, ChatHub hub, bool expectGateway, bool liveTurn = false, bool liveApproval = false, ChatWindows? windows = null,
        GatewayPool? pool = null, Mercury.Core.Preview.PreviewPaneState? preview = null, GroupsService? groups = null, MercuryPluginService? plugins = null, BoardTabService? boards = null, CollabRequestService? requests = null, GatewayHealthService? health = null, AgentFolderService? agentFolders = null, AttentionService? attention = null)
    {
        // Never update the person's real board watches from a check run; the board step turns it on for its own fake agent only.
        GroupsService.AutoUpgradeBoards = false;
        var page = window.WebContents;
        var failures = 0;
        void Check(bool ok, string name)
        {
            Console.WriteLine($"{(ok ? "PASS" : "FAIL")} {name}");
            if (!ok) failures++;
        }
        Task<string> Js(string expression, Func<string, bool>? done = null, int tries = 100) => Poll(page, expression, done ?? (_ => true), tries);

        var shell = await Js("document.querySelector('.shell .rail') && document.querySelector('.chats-panel') ? 'ok' : ''", v => v == "ok").ConfigureAwait(false);
        Check(shell == "ok", "the shell renders the rail and the chats panel");
        if (shell != "ok")
        {
            Console.WriteLine(await Js("location.href + ' | ' + document.body.innerHTML.slice(0, 600)").ConfigureAwait(false));
            return 1;
        }
        var empty = await Js("document.querySelector('#no-tabs') ? 'shown' : ''", v => v == "shown").ConfigureAwait(false);
        Check(empty == "shown", "with no tabs the chat area shows its empty state");

        // New chats from the panel's button.
        await page.ExecuteJavaScriptAsync("document.querySelector('.tab-new').click()").ConfigureAwait(false);
        await page.ExecuteJavaScriptAsync("document.querySelector('.tab-new').click()").ConfigureAwait(false);
        var count = await Js("String(document.querySelectorAll('.tab').length) + '/' + document.querySelectorAll('.tabpane').length", v => v == "2/2").ConfigureAwait(false);
        Check(count == "2/2", $"two New chat clicks open two tabs, each with its pane (tabs/panes = {count})");
        var first = tabs.Tabs[0].Id;
        var second = tabs.Tabs[1].Id;
        var activeShown = await Js($"document.querySelector('.tab.active')?.dataset.tab + '|' + document.querySelector('.tabpane.active')?.dataset.tab", v => v == $"{second}|{second}").ConfigureAwait(false);
        Check(activeShown == $"{second}|{second}", "the newest tab is active and its pane is the one shown");

        // The command palette (⌘K): opens focused on recent chats and actions, filters as typed, Escape gives focus back, and
        // Enter on "New chat" opens a tab. Local data only here: the content search is covered by Core tests and the capture proof.
        await page.ExecuteJavaScriptAsync("document.querySelector('.tabpane.active .composer-input')?.focus()").ConfigureAwait(false);
        await page.ExecuteJavaScriptAsync("mercuryPalette.toggle()").ConfigureAwait(false);
        var unfolded = await Js("document.querySelector('.palette .palette-row') ? document.activeElement.id + '|' + [...document.querySelectorAll('.palette-heading')].map(h => h.textContent).join(',') : ''", v => v.Length > 0).ConfigureAwait(false);
        Check(unfolded.StartsWith("palette-input|", StringComparison.Ordinal) && unfolded.Contains("Actions", StringComparison.Ordinal), $"the command palette opens with its box focused and the actions listed ('{unfolded}')");
        await page.ExecuteJavaScriptAsync("(() => { const i = document.querySelector('#palette-input'); i.value = 'settings'; i.dispatchEvent(new Event('input', { bubbles: true })); })()").ConfigureAwait(false);
        var paletteFiltered = await Js("document.querySelector('.palette-row.active .palette-title')?.textContent ?? ''", v => v == "Settings").ConfigureAwait(false);
        Check(paletteFiltered == "Settings", $"typing filters it and highlights the best match ('{paletteFiltered}')");
        await page.ExecuteJavaScriptAsync("document.querySelector('#palette-input').dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }))").ConfigureAwait(false);
        var escaped = await Js("document.querySelector('.palette') ? '' : document.activeElement.className", v => v.Length > 0).ConfigureAwait(false);
        Check(escaped.Contains("composer-input", StringComparison.Ordinal), $"Escape closes it and returns focus to the composer ('{escaped}')");
        var paletteTabsBefore = tabs.Tabs.Count;
        await page.ExecuteJavaScriptAsync("mercuryPalette.toggle()").ConfigureAwait(false);
        await Js("document.querySelector('#palette-input') ? 'on' : ''", v => v == "on").ConfigureAwait(false);
        await page.ExecuteJavaScriptAsync("(() => { const i = document.querySelector('#palette-input'); i.value = 'new chat'; i.dispatchEvent(new Event('input', { bubbles: true })); })()").ConfigureAwait(false);
        await Js("document.querySelector('.palette-row.active .palette-title')?.textContent ?? ''", v => v == "New chat").ConfigureAwait(false);
        await page.ExecuteJavaScriptAsync("document.querySelector('#palette-input').dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }))").ConfigureAwait(false);
        var madeTab = await PollStore(() => tabs.Tabs.Count == paletteTabsBefore + 1).ConfigureAwait(false);
        var gone = await Js("document.querySelector('.palette') ? '' : 'gone'", v => v == "gone").ConfigureAwait(false);
        Check(madeTab && gone == "gone", "Enter on New chat opens a tab and closes the palette");
        if (madeTab) tabs.Close(tabs.Active!.Id);
        tabs.Activate(second);

        // Tab 1: a long transcript scrolled to the middle, and a half-typed draft.
        await page.ExecuteJavaScriptAsync($"document.querySelector('.tab[data-tab=\"{first}\"]').click()").ConfigureAwait(false);
        await Js($"document.querySelector('.tabpane.active')?.dataset.tab", v => v == first.ToString()).ConfigureAwait(false);
        // The pane swaps "Connecting to Hermes…" for the chat's own body once its session binds, and that swap re-renders
        // the transcript's children around the filler injected below (the placeholder above it goes, the new body lands
        // after it), moving the scroll position under the test. Wait for the bound body so the step measures only the
        // tab switch; a cold start (no cached endpoint) binds seconds later than a warm one.
        await Js("document.querySelector('.tabpane.active .transcript-content .empty-state.muted') ? '' : 'bound'", v => v == "bound", tries: 300).ConfigureAwait(false);
        await page.ExecuteJavaScriptAsync($$"""
            (() => {
              const pane = document.querySelector('.tabpane[data-tab="{{first}}"]');
              const filler = document.createElement('div');
              filler.style.height = '5000px';
              pane.querySelector('.transcript-content').appendChild(filler);
              pane.querySelector('.transcript').scrollTop = 1234;
              const input = pane.querySelector('.composer-input');
              input.focus();
              input.value = 'half typed';
              input.dispatchEvent(new Event('input', { bubbles: true }));
            })()
            """).ConfigureAwait(false);
        var draft = await PollStore(() => tabs.Find(first)?.Draft == "half typed").ConfigureAwait(false);
        Check(draft, "a draft typed in the composer reaches the tab store after the typing pause");

        // Switch away and back, timing the switch from the click to the pane being painted.
        var switchMs = await Js($$"""
            new Promise(done => {
              const t0 = performance.now();
              document.querySelector('.tab[data-tab="{{second}}"]').click();
              const wait = () => document.querySelector('.tabpane.active')?.dataset.tab === '{{second}}'
                ? requestAnimationFrame(() => done(String(Math.round(performance.now() - t0))))
                : requestAnimationFrame(wait);
              wait();
            })
            """).ConfigureAwait(false);
        // The target is 150 ms: headless frames land every ~37 ms and a busy machine adds a frame or two, so a 100 ms
        // bar failed runs where nothing had regressed (typical is 26–70 ms).
        Check(int.TryParse(switchMs, out var ms) && ms < 150, $"switching tabs paints the other pane quickly ({switchMs} ms)");
        await page.ExecuteJavaScriptAsync($"document.querySelector('.tab[data-tab=\"{first}\"]').click()").ConfigureAwait(false);
        var back = await Js($$"""
            (() => {
              const pane = document.querySelector('.tabpane.active');
              if (pane?.dataset.tab !== '{{first}}') return '';
              return pane.querySelector('.transcript').scrollTop + '|' + pane.querySelector('.composer-input').value;
            })()
            """, v => v.Length > 0).ConfigureAwait(false);
        Check(back == "1234|half typed", $"switching back keeps the transcript's scroll position and the draft ('{back}')");
        var focused = await Js($"document.activeElement?.dataset?.draftTab ?? ''", v => v == first.ToString()).ConfigureAwait(false);
        Check(focused == first.ToString(), "the shown tab's composer has focus after a switch");

        // Bridge tool steps: a bridged background-process wait and a two-call batch read as the tools they ran, not "Tool call".
        var bridgeTab = tabs.NewChat(tabs.Tabs[0].Profile);
        await Js($"document.querySelector('.tabpane.active')?.dataset.tab", v => v == bridgeTab.Id.ToString()).ConfigureAwait(false);
        if (hub.Get(bridgeTab.Id) is { } bridgeChat)
        {
            bridgeChat.ApplySynthetic(BridgeEvents());
            await Js("""
                (() => {
                  const pane = document.querySelector('.tabpane.active');
                  pane.querySelector('.step-head:not([aria-expanded=true])')?.click();
                  return pane.querySelectorAll('.tool-card').length >= 2 ? 'cards' : '';
                })()
                """, v => v == "cards").ConfigureAwait(false);
            await page.ExecuteJavaScriptAsync("document.querySelectorAll('.tabpane.active .tool-card .tool-head').forEach(h => h.click())").ConfigureAwait(false);
            var bridged = await Js("""
                (() => {
                  const cards = [...document.querySelectorAll('.tabpane.active .tool-card')];
                  if (cards.length < 2 || !cards.every(c => c.classList.contains('open'))) return '';
                  const t = (c, sel) => c.querySelector(sel)?.textContent.trim() ?? '';
                  return cards.map(c => [t(c, '.tool-head .tool-title'), t(c, '.tool-head .tool-target'), t(c, '.tool-head .tool-meta'), c.querySelectorAll('.tool-sub').length,
                    [...c.querySelectorAll('.tool-sub')].map(r => t(r, '.tool-title') + '=' + (t(r, '.tool-error') || t(r, '.tool-output').replace(/\s+/g, ' ').slice(0, 24))).join(';'),
                    t(c, '.terminal-output')].join('|')).join('\n');
                })()
                """, v => v.Contains('\n', StringComparison.Ordinal)).ConfigureAwait(false);
            var rows = bridged.Split('\n');
            Check(rows.Length == 2 && rows[0].StartsWith("Waited for a background process|proc_a38…|finished, exit 0|0||", StringComparison.Ordinal) && rows[0].EndsWith("all green", StringComparison.Ordinal),
                $"a bridged process wait shows as the wait, with the short id, outcome and output ('{(rows.Length > 0 ? rows[0] : bridged)}')");
            Check(rows.Length == 2 && rows[1].StartsWith("GitHub · create issue +1||1 failed|2|", StringComparison.Ordinal) && rows[1].Contains("GitHub · list issues=repo missing", StringComparison.Ordinal),
                $"a two-call bridge is one step with a row per call and each call's own error ('{(rows.Length > 1 ? rows[1] : bridged)}')");
            if (Environment.GetEnvironmentVariable("MERCURY_CAPTURE_DIR") is { Length: > 0 } bridgeDir)
            {
                var shot = await window.CapturePageAsync().ConfigureAwait(false);
                await File.WriteAllBytesAsync(Path.Combine(bridgeDir, "bridge-steps.png"), shot.ToPng(2.0)).ConfigureAwait(false);
            }
        }
        else Check(false, "the bridge-step check found its new chat's session");
        tabs.Close(bridgeTab.Id);
        tabs.Activate(first);
        await Js($"document.querySelector('.tabpane.active')?.dataset.tab", v => v == first.ToString()).ConfigureAwait(false);

        await SelfCheckAgentMessages.RunAsync(tabs, hub, first, (e, d, t) => Js(e, d, t), Check).ConfigureAwait(false);
        if (pool is not null) await SelfCheckAgentMessages.RunMachinesAsync(tabs, hub, pool, first, (e, d, t) => Js(e, d, t), Check).ConfigureAwait(false);

        // Background processes: a seeded running process shows as a row above the composer with a live elapsed time, opens to
        // its output and asks before a kill, then flips to exited with its code when the list says it ended.
        var procTab = tabs.NewChat(tabs.Tabs[0].Profile);
        await Js($"document.querySelector('.tabpane.active')?.dataset.tab", v => v == procTab.Id.ToString()).ConfigureAwait(false);
        if (hub.Get(procTab.Id) is { } procChat)
        {
            procChat.ApplySyntheticProcesses((JsonArray)JsonNode.Parse("""[{"session_id":"proc_a38aa0808bba","command":"npm run dev -- --port 4000\nsecond line","status":"running","uptime_seconds":75,"output_tail":"ready on :4000\nGET / 200"}]""")!);
            var running = await Js("""
                (() => {
                  const row = document.querySelector('.tabpane.active [data-process][data-state=running]');
                  if (!row) return '';
                  const t = s => row.querySelector(s)?.textContent.trim() ?? '';
                  return [t('.process-id'), t('.subagent-goal'), t('.elapsed')].join('|');
                })()
                """, v => v.Length > 0).ConfigureAwait(false);
            Check(running.StartsWith("proc_a38…|npm run dev -- --port 4000|1m ", StringComparison.Ordinal), $"a running background process shows its short id, first command line and elapsed time ('{running}')");
            var ticked = await Js("""
                new Promise(done => setTimeout(() => done(document.querySelector('.tabpane.active [data-process] .elapsed')?.textContent.trim() ?? ''), 2300))
                """, v => v.Length > 0).ConfigureAwait(false);
            Check(ticked != running.Split('|')[2], $"the elapsed time counts up while it runs ('{running.Split('|')[2]}' -> '{ticked}')");
            await page.ExecuteJavaScriptAsync("document.querySelector('.tabpane.active [data-process] .subagent-line').click()").ConfigureAwait(false);
            var tail = await Js("document.querySelector('.tabpane.active [data-process] .subagent-tail-text')?.textContent ?? ''", v => v.Length > 0).ConfigureAwait(false);
            Check(tail == "ready on :4000\nGET / 200", $"opening the row shows the output tail ('{tail}')");
            await page.ExecuteJavaScriptAsync("document.querySelector('.tabpane.active [data-action=kill-process]').click()").ConfigureAwait(false);
            var asked = await Js("document.querySelector('.tabpane.active .process-confirm .pc-confirm-title')?.textContent ?? ''", v => v.Length > 0).ConfigureAwait(false);
            Check(asked == "Kill proc_a38…?", $"Kill asks first, inline ('{asked}')");
            if (Environment.GetEnvironmentVariable("MERCURY_CAPTURE_DIR") is { Length: > 0 } procDir)
            {
                var shot = await window.CapturePageAsync().ConfigureAwait(false);
                await File.WriteAllBytesAsync(Path.Combine(procDir, "background-processes.png"), shot.ToPng(2.0)).ConfigureAwait(false);
            }
            await page.ExecuteJavaScriptAsync("document.querySelector('.tabpane.active [data-choice=keep-process]').click()").ConfigureAwait(false);
            var kept = await Js("document.querySelector('.tabpane.active .process-confirm') ? '' : 'closed'", v => v == "closed").ConfigureAwait(false);
            Check(kept == "closed", "Cancel keeps the process and closes the question");
            procChat.ApplySyntheticProcesses((JsonArray)JsonNode.Parse("""[{"session_id":"proc_a38aa0808bba","command":"npm run dev","status":"exited","exit_code":3,"uptime_seconds":80,"output_tail":"crashed"}]""")!);
            var exited = await Js("document.querySelector('.tabpane.active [data-process][data-state=exited] .process-exit.failed')?.textContent ?? ''", v => v.Length > 0).ConfigureAwait(false);
            Check(exited == "exited 3", $"the row flips to exited with its code ('{exited}')");
            var cleared = await Js("document.querySelector('.tabpane.active [data-process]') ? '' : 'gone'", v => v == "gone", tries: 400).ConfigureAwait(false);
            Check(cleared == "gone", "a finished row clears by itself after its linger");
        }
        else Check(false, "the background-process check found its new chat's session");
        tabs.Close(procTab.Id);
        tabs.Activate(first);
        await Js($"document.querySelector('.tabpane.active')?.dataset.tab", v => v == first.ToString()).ConfigureAwait(false);

        // The preview pane: a page unfolded in it runs in a sandboxed frame that can't reach this page, the pane's width
        // follows its grip and is recorded, opening it leaves the transcript alone, and tabs still switch fast beside it.
        if (preview is not null)
        {
            var previewDir = Path.Combine(Path.GetTempPath(), $"mercury-selfcheck-preview-{Environment.ProcessId}");
            Directory.CreateDirectory(previewDir);
            var pagePath = Path.Combine(previewDir, "page.html");
            File.WriteAllText(pagePath, "<p>hello</p><script>var r;try{r=typeof parent.document.body}catch(e){r='blocked:'+e.name}parent.postMessage({kind:'iso',r:r},'*')</script>");
            await page.ExecuteJavaScriptAsync("""
                (() => {
                  window.__iso = null; window.__mutations = 0;
                  addEventListener('message', e => { if (e.data && e.data.kind === 'iso') window.__iso = e.data.r; });
                  new MutationObserver(l => { window.__mutations += l.length; }).observe(document.querySelector('.tabpane.active .transcript-content'), { childList: true, subtree: true, characterData: true, attributes: true });
                })()
                """).ConfigureAwait(false);
            preview.Open(new Mercury.Core.Preview.PreviewTarget(Mercury.Core.Preview.PreviewKind.Html, pagePath, "page.html", pagePath), first);
            var sandbox = await Js("document.querySelector('.preview-pane iframe.pv-frame')?.getAttribute('sandbox') ?? ''", v => v.Length > 0).ConfigureAwait(false);
            var isolated = await Js("window.__iso ?? ''", v => v.Length > 0).ConfigureAwait(false);
            Check(sandbox == "allow-scripts" && isolated == "blocked:SecurityError", $"a page unfolded in the preview pane runs sandboxed and can't reach the app's page (sandbox '{sandbox}', parent.document: '{isolated}')");
            var untouched = await Js("String(window.__mutations)").ConfigureAwait(false);
            Check(untouched == "0", $"opening the pane leaves the transcript alone ({untouched} changes)");
            var paneSwitchMs = await Js($$"""
                new Promise(done => {
                  const t0 = performance.now();
                  document.querySelector('.tab[data-tab="{{second}}"]').click();
                  const wait = () => document.querySelector('.tabpane.active')?.dataset.tab === '{{second}}'
                    ? requestAnimationFrame(() => done(String(Math.round(performance.now() - t0))))
                    : requestAnimationFrame(wait);
                  wait();
                })
                """).ConfigureAwait(false);
            var hiddenForOther = await Js("document.querySelector('.preview-pane .pv-tab') ? 'shown' : 'none'", v => v == "none").ConfigureAwait(false);
            Check(int.TryParse(paneSwitchMs, out var pms) && pms < 150 && hiddenForOther == "none", $"with the pane open, switching tabs is still quick and the other chat shows none of its pages ({paneSwitchMs} ms, {hiddenForOther})");
            await page.ExecuteJavaScriptAsync($"document.querySelector('.tab[data-tab=\"{first}\"]').click()").ConfigureAwait(false);
            await Js($"document.querySelector('.preview-pane .pv-tab') ? 'shown' : ''", v => v == "shown").ConfigureAwait(false);
            var widthBefore = preview.Width;
            await page.ExecuteJavaScriptAsync("""
                (() => {
                  const s = document.querySelector('#preview-splitter');
                  const r = s.getBoundingClientRect();
                  const opts = x => ({ bubbles: true, pointerId: 1, button: 0, clientX: x, clientY: 300 });
                  s.dispatchEvent(new PointerEvent('pointerdown', opts(r.left)));
                  s.dispatchEvent(new PointerEvent('pointermove', opts(r.left - 40)));
                  s.dispatchEvent(new PointerEvent('pointerup', opts(r.left - 40)));
                })()
                """).ConfigureAwait(false);
            var widened = await PollStore(() => preview.Width == widthBefore + 40).ConfigureAwait(false);
            Check(widened, $"dragging the pane's grip widens it and records the width ({widthBefore} -> {preview.Width})");
            // ---- Preview drive: the agent acts on a page in the pane through the same driver the gateway's preview.act frames reach ----
            var drivePath = Path.Combine(previewDir, "drive.html");
            File.WriteAllText(drivePath, "<!doctype html><title>Drive</title><body><label for=name>Your name</label><input id=name type=text>"
                + "<input id=pw type=password aria-label=Secret><button id=go onclick=\"document.querySelector('#out').textContent='hi '+document.querySelector('#name').value\">Say hi</button><p id=out></p></body>");
            var driveTab = preview.Open(new Mercury.Core.Preview.PreviewTarget(Mercury.Core.Preview.PreviewKind.Html, drivePath, "drive.html", drivePath), first);
            var driver = new Mercury.Core.Preview.PreviewDriver(preview, new PageSurface(page), _ => true);
            async Task<System.Text.Json.Nodes.JsonObject> Drive(string method, string json)
            {
                var frame = new Mercury.Core.Gateway.GatewayServerRequest(JsonValue.Create("srq-check"), method, (JsonObject)JsonNode.Parse(json)!);
                var answer = await driver.AnswerAsync(first, frame, CancellationToken.None).ConfigureAwait(false);
                var value = answer?["value"]?.GetValue<string>() ?? "";
                return value.Length == 0 ? new JsonObject() : (JsonObject)JsonNode.Parse(value)!;
            }
            await Js("document.querySelector('iframe[data-pv-frame]') ? 'ok' : ''", v => v == "ok").ConfigureAwait(false);
            var inventory = await Drive("preview.act", """{"action":"elements"}""").ConfigureAwait(false);
            var refs = string.Join(",", inventory["elements"]?.AsArray().Select(e => e?["ref"]?.GetValue<string>()) ?? []);
            Check(refs.Contains("btn-say-hi", StringComparison.Ordinal) && refs.Contains("inp-your-name", StringComparison.Ordinal), $"drive: elements lists the page's controls by legible ref ('{refs}')");
            var typed = await Drive("preview.act", """{"action":"type","ref":"inp-your-name","text":"Ada"}""").ConfigureAwait(false);
            var clicked = await Drive("preview.act", """{"action":"click","ref":"btn-say-hi"}""").ConfigureAwait(false);
            var read = await Drive("preview.read", "{}").ConfigureAwait(false);
            Check(typed["success"]?.GetValue<bool>() == true && clicked["success"]?.GetValue<bool>() == true && (read["text"]?.GetValue<string>() ?? "").Contains("hi Ada", StringComparison.Ordinal),
                $"drive: typing and a click act on the page and a read sees the result ('{typed["acted"]}' / '{clicked["acted"]}' / '{read["text"]?.GetValue<string>()?.Replace("\n", " ")}')");
            await Drive("preview.act", """{"action":"type","selector":"#pw","text":"hunter2-secret"}""").ConfigureAwait(false);
            var after = await Drive("preview.act", """{"action":"elements","full":true}""").ConfigureAwait(false);
            var readAfter = await Drive("preview.read", "{}").ConfigureAwait(false);
            Check(!after.ToJsonString().Contains("hunter2", StringComparison.Ordinal) && !readAfter.ToJsonString().Contains("hunter2", StringComparison.Ordinal) && after.ToJsonString().Contains("filled", StringComparison.Ordinal),
                "drive: a password typed into the page is never reported back (it reads 'filled')");
            var stillWalled = await Js("(() => { const f = document.querySelector('iframe[data-pv-frame]'); try { f.contentWindow.document; return 'reachable'; } catch (e) { return 'blocked:' + e.name; } })()", v => v.Length > 0).ConfigureAwait(false);
            var wallSandbox = await Js("document.querySelector('iframe[data-pv-frame]').getAttribute('sandbox')", v => v.Length > 0).ConfigureAwait(false);
            Check(stillWalled == "blocked:SecurityError" && wallSandbox == "allow-scripts", $"drive: a driven page is still walled off from the app (app reaching in: {stillWalled}, sandbox '{wallSandbox}')");
            preview.Close(driveTab.Id);
            preview.SetCollapsed(true);
            var folded = await Js("document.querySelector('.preview-pane') ? 'shown' : 'gone'", v => v == "gone").ConfigureAwait(false);
            Check(folded == "gone", "folding the pane removes it and gives the chat its width back");
            preview.Close(preview.Tabs.First().Id);
            try { Directory.Delete(previewDir, recursive: true); } catch (IOException) { }
        }

        // The Overview tab: the tab bar's button opens the preview pane on it, with the agent header, Schedules and Items
        // (Needs you only while the chat waits on the person), and the button closes it again. It reads only: it never
        // pauses or resumes a schedule, and the pane is left as it was found.
        if (preview is not null)
        {
            var paneWasCollapsed = preview.Collapsed;
            var tabsBefore = preview.Tabs.Count;
            await Js("(document.querySelector('.tab-overview')?.click(), 'clicked')", _ => true).ConfigureAwait(false);
            var overviewShown = await Js("""
                (() => {
                  const pane = document.querySelector('.preview-pane .ov-pane');
                  if (!pane) return '';
                  const ids = [...pane.querySelectorAll('[data-section]')].map(e => e.dataset.section).join(',');
                  const first = document.querySelector('.preview-pane .pv-tabs .pv-tab')?.dataset.pvTab;
                  const active = document.querySelector('.preview-pane .pv-tab.active')?.dataset.pvTab;
                  const lit = document.querySelector('.tab-overview')?.classList.contains('on');
                  const label = document.querySelector('.preview-pane .pv-tab-overview .pv-tab-title')?.textContent;
                  return `${ids}|${first}|${active}|${lit}|${label}`;
                })()
                """, v => v.Length > 0).ConfigureAwait(false);
            Check(overviewShown == "agent,schedules,items|overview|overview|true|Overview", $"the Overview button opens the pane on a first, active Overview tab with the agent, schedules and items sections and no needs-you for a chat that waits on nothing ('{overviewShown}')");
            var schedulesRead = await Js("""
                (async () => {
                  const sec = () => document.querySelector('.ov-pane [data-section="schedules"]');
                  const t0 = performance.now();
                  while (performance.now() - t0 < 15000 && sec()?.dataset.phase === 'Loading') await new Promise(z => setTimeout(z, 100));
                  const note = sec()?.querySelector('[data-note]')?.textContent ?? '';
                  return `${sec()?.dataset.phase}|${note.length < 100}|${sec()?.querySelector('[data-action="open-schedules"]') ? 'link' : 'nolink'}`;
                })()
                """, v => v.Length > 0, tries: 200).ConfigureAwait(false);
            Check(schedulesRead.EndsWith("|true|link", StringComparison.Ordinal) && !schedulesRead.StartsWith("Loading", StringComparison.Ordinal), $"the Schedules section settles on rows, an empty line or a one-line note, with its link to the Schedules page ('{schedulesRead}')");
            var itemsLine = await Js("document.querySelector('.ov-pane [data-section=\"items\"] [data-note=\"items\"]')?.textContent ?? ''", _ => true, tries: 5).ConfigureAwait(false);
            var firstItem = await Js("""
                (() => {
                  const ok = ['HTML', 'PNG', 'JPG', 'JPEG', 'GIF', 'PDF'];
                  const row = [...document.querySelectorAll('.ov-pane .ov-open:not(:disabled)')].find(r => ok.includes(r.querySelector('.ov-tag')?.textContent));
                  if (!row) return 'none';
                  row.click();
                  return 'clicked';
                })()
                """).ConfigureAwait(false);
            if (firstItem == "clicked")
            {
                var itemOpened = await Js("(document.querySelector('.preview-pane .pv-tab.active:not(.pv-tab-overview)') && document.querySelector('.preview-pane .pv-tab-overview')) ? 'beside' : ''", v => v == "beside").ConfigureAwait(false);
                Check(itemOpened == "beside", "clicking an item opens it as a preview tab beside Overview");
            }
            else
            {
                Check(itemsLine == "Files from this chat show up here" || firstItem == "none", $"with nothing to open, the Items section says where files will show up ('{itemsLine}')");
            }
            foreach (var extra in preview.Tabs.Skip(tabsBefore).ToList()) preview.Close(extra.Id);
            await Js("(document.querySelector('.tab-overview')?.classList.contains('on') ? (document.querySelector('.tab-overview').click(), 'closing') : 'already')", _ => true).ConfigureAwait(false);
            var overviewGone = await Js("document.querySelector('.ov-pane') ? 'shown' : 'gone'", v => v == "gone").ConfigureAwait(false);
            Check(overviewGone == "gone" && !preview.OverviewOpen(tabs.ActiveId), "pressing the Overview button again closes the Overview tab");
            preview.SetCollapsed(paneWasCollapsed);
            Check(preview.Collapsed == paneWasCollapsed && preview.Tabs.Count == tabsBefore, "the pane is left as it was found after the Overview step");
        }

        // A right click in the composer gets the edit menu, with a misspelled word's fixes first.
        var menuLabels = await ComposerMenuAsync(window).ConfigureAwait(false);
        Check(menuLabels.EndsWith("|Add to dictionary / Cut|Copy|Paste|Select all", StringComparison.Ordinal) && !menuLabels.StartsWith('|'),
            $"a right click in the composer offers spelling and the edit verbs ('{menuLabels}')");
        var tabMenu = await NativeMenuOnAsync(window, ".tab.active").ConfigureAwait(false);
        Check(!tabMenu, "a right click on a tab shows only Mercury's own menu, not the edit menu too");
        await page.ExecuteJavaScriptAsync("document.querySelector('[data-popup-close]')?.click(); 1").ConfigureAwait(false);

        // Opening a session that is already open focuses it rather than adding a tab.
        var session = new SessionRef("default", "self-check");
        tabs.OpenSession(session, "Session A");
        tabs.OpenSession(session, "Session A");
        var three = await Js("String(document.querySelectorAll('.tab').length)", v => v == "3").ConfigureAwait(false);
        Check(three == "3", $"opening the same session twice gives one tab ({three} tabs)");
        var title = await Js("document.querySelector('.tab.active .tab-title')?.textContent ?? ''", v => v == "Session A").ConfigureAwait(false);
        Check(title == "Session A", $"the session's tab is active with its title ('{title}')");

        // An ordinary chat of a non-default local agent shows that agent's orb on its tab and names it in the tooltip.
        var owned = pool?.Find(GatewayPool.LocalId)?.Chats?.Catalog?.Profiles.Select(p => p.Profile).FirstOrDefault(p => !p.IsDefault);
        if (owned is not null)
        {
            var ownedRef = new SessionRef(owned.Name, "self-check-owner");
            tabs.OpenSession(ownedRef, "Owner check");
            var ownedTab = tabs.FindBySession(ownedRef)!.Id;
            var orb = await Js($"(() => {{ const t = document.querySelector('.tab[data-tab=\"{ownedTab}\"]'); const o = t?.querySelector('.tab-face'); return o ? o.textContent + '|' + t.title : ''; }})()", v => v.Length > 0).ConfigureAwait(false);
            var expectInitial = Mercury.Core.Agents.AgentAppearance.Letter(owned.Glyph, owned.Label);
            Check(orb == $"{expectInitial}|Owner check — {owned.Label}", $"an ordinary chat tab of a non-default local agent shows its orb and 'title — agent' tooltip ('{orb}')");
            var footerOrder = await Js("(() => { const m = document.querySelector('.footer-item.machine'); const n = m?.querySelector('.machine-name'), o = m?.querySelector('.footer-owner'); return n && o ? String(!!(n.compareDocumentPosition(o) & Node.DOCUMENT_POSITION_FOLLOWING)) : ''; })()", v => v.Length > 0).ConfigureAwait(false);
            Check(footerOrder == "true", $"the footer names the machine first, then the chat's agent ('{footerOrder}')");
            tabs.Close(ownedTab);
        }
        else Check(true, "no non-default local agent here: the owner orb check is skipped");

        // Closing the active middle tab activates its right neighbour.
        var sessionTab = tabs.FindBySession(session)!.Id;
        await page.ExecuteJavaScriptAsync($"document.querySelector('.tab[data-tab=\"{sessionTab}\"] .tab-close').click()").ConfigureAwait(false);
        var afterClose = await Js("document.querySelector('.tab.active')?.dataset.tab + '|' + document.querySelectorAll('.tab').length", v => v.EndsWith("|2", StringComparison.Ordinal)).ConfigureAwait(false);
        Check(afterClose == $"{second}|2", $"closing the active middle tab activates its right neighbour ('{afterClose}')");
        var paneGone = await Js($"document.querySelector('.tabpane[data-tab=\"{sessionTab}\"]') ? 'present' : 'gone'", v => v == "gone").ConfigureAwait(false);
        Check(paneGone == "gone", "a closed tab's pane is removed");

        // The splitter: a drag moves the panel without .NET, and its end records the width.
        var before = layout.Layout.ChatsWidth;
        await page.ExecuteJavaScriptAsync("""
            (() => {
              const s = document.querySelector('#chats-splitter');
              const r = s.getBoundingClientRect();
              const opts = x => ({ bubbles: true, pointerId: 1, button: 0, clientX: x, clientY: 300 });
              s.dispatchEvent(new PointerEvent('pointerdown', opts(r.left)));
              s.dispatchEvent(new PointerEvent('pointermove', opts(r.left + 60)));
              s.dispatchEvent(new PointerEvent('pointerup', opts(r.left + 60)));
            })()
            """).ConfigureAwait(false);
        var resized = await PollStore(() => layout.Layout.ChatsWidth == before + 60).ConfigureAwait(false);
        var cssWidth = await Js("String(Math.round(document.querySelector('.chats-panel').getBoundingClientRect().width))", v => v == (before + 60).ToString()).ConfigureAwait(false);
        Check(resized && cssWidth == (before + 60).ToString(), $"dragging the splitter widens the panel and records it ({before} -> {layout.Layout.ChatsWidth}, panel {cssWidth}px)");

        layout.Update(l => l with { ChatsCollapsed = true });
        var collapsed = await Js("document.querySelector('.chats-panel') ? 'shown' : 'hidden'", v => v == "hidden").ConfigureAwait(false);
        var keptDraft = await Js($"document.querySelector('.tabpane[data-tab=\"{first}\"] .composer-input')?.value ?? ''").ConfigureAwait(false);
        Check(collapsed == "hidden" && keptDraft == "half typed", $"collapsing the panel hides it without disturbing open tabs (draft '{keptDraft}')");
        layout.Update(l => l with { ChatsCollapsed = false });

        if (expectGateway)
        {
            var state = await PollStore(() => gateway.State is GatewayState.Connected or GatewayState.Failed).ConfigureAwait(false) ? gateway.State.ToString().ToLowerInvariant() : "timeout";
            Check(state == "connected", $"the app connects to the gateway (state = '{state}', in {gateway.ConnectDuration?.TotalMilliseconds:0} ms{(gateway.Error is { } e ? $", error = {e}" : "")})");
            // Connected is the normal state: the footer says nothing about the gateway until something is wrong.
            var label = await Js("document.querySelector('#gateway-state') ? 'shown' : 'hidden'").ConfigureAwait(false);
            Check(label == "hidden", "a connected gateway shows nothing in the footer");
            if (gateway.Channel is { } channel)
            {
                var pong = await channel.RequestAsync("gateway.ping").ConfigureAwait(false);
                Check(pong?["ok"]?.GetValue<bool>() == true, $"a request round-trips over the app's connection (ping = {pong?.ToJsonString()})");
            }

            var cards = await Js("String(document.querySelectorAll(" + LocalCards + ").length)", v => v != "0", 150).ConfigureAwait(false);
            Check(cards != "0", $"the panel lists this device's profiles ({cards} cards)");
            // This device's header minimizes its group and brings it back.
            await page.ExecuteJavaScriptAsync("document.querySelector('.device-header[data-device=local]').click()").ConfigureAwait(false);
            var minimized = await Js("String(document.querySelectorAll(" + LocalCards + ").length)", v => v == "0", 30).ConfigureAwait(false);
            var stored = layout.Layout.IsDeviceCollapsed(ShellLayout.LocalDevice);
            await page.ExecuteJavaScriptAsync("document.querySelector('.device-header[data-device=local]').click()").ConfigureAwait(false);
            var reunfolded = await Js("String(document.querySelectorAll(" + LocalCards + ").length)", v => v == cards, 30).ConfigureAwait(false);
            Check(minimized == "0" && stored && reunfolded == cards && !layout.Layout.IsDeviceCollapsed(ShellLayout.LocalDevice),
                $"This device's header minimizes its profiles and expands them again ({cards} → {minimized} → {reunfolded})");
            // A card's count sits beside the chevron; the new-chat + takes its place on hover (shown here by focus).
            var slot = await Js("""
                (() => {
                  const head = [...document.querySelectorAll('.profile-head')].find(h => h.querySelector('.count, .working-badge')) ?? document.querySelector('.profile-head');
                  const end = head.querySelector('.profile-end'), chevron = head.querySelector('.chevron'), plus = head.querySelector('.profile-new');
                  const before = getComputedStyle(plus).opacity;
                  plus.focus();
                  const r = end.getBoundingClientRect(), p = plus.getBoundingClientRect(), c = chevron.getBoundingClientRect();
                  const out = before + '|' + getComputedStyle(plus).opacity + '|' + Math.round(c.left - r.right) + '|' + (Math.round(p.right) === Math.round(r.right) ? 'same-slot' : 'moved');
                  plus.blur();
                  return out;
                })()
                """).ConfigureAwait(false);
            Check(slot.StartsWith("0|1|", StringComparison.Ordinal) && slot.EndsWith("same-slot", StringComparison.Ordinal),
                $"a profile's + is hidden until wanted and then sits in the count's slot beside the chevron ('{slot}')");
            // Agent rows are flat like folder rows (30px, no border); an open agent and its chats form one muted block; the + replaces the count on hover/focus.
            var flat = await Js("""
                (async () => {
                  const wait = () => new Promise(z => setTimeout(z, 250));
                  const cards = [...document.querySelectorAll('.profile-card')];
                  let closed = cards.find(c => !c.classList.contains('open'));
                  if (!closed) { cards[0].querySelector('.profile-head').click(); await wait(); closed = cards.find(c => !c.classList.contains('open')); }
                  const head = closed.querySelector('.profile-head'), cs = getComputedStyle(head);
                  const folder = document.querySelector('.folder-head');
                  const sameAsFolder = folder ? Math.round(folder.getBoundingClientRect().height) === Math.round(head.getBoundingClientRect().height) : true;
                  const flatRow = Math.round(head.getBoundingClientRect().height) === 30 && cs.borderTopWidth === '0px' && cs.backgroundColor === 'rgba(0, 0, 0, 0)';
                  let open = document.querySelector('.profile-card.open');
                  if (!open) { cards[0].querySelector('.profile-head').click(); await wait(); open = document.querySelector('.profile-card.open'); }
                  const muted = getComputedStyle(document.documentElement).getPropertyValue('--muted').trim();
                  const probe = document.createElement('i'); probe.style.background = 'var(--muted)'; document.body.appendChild(probe);
                  const mutedRgb = getComputedStyle(probe).backgroundColor; probe.remove();
                  const block = getComputedStyle(open).backgroundColor === mutedRgb && getComputedStyle(open).borderTopLeftRadius === '9px';
                  const plus = head.querySelector('.profile-new'), before = getComputedStyle(plus).opacity;
                  plus.focus();
                  const after = getComputedStyle(plus).opacity;
                  plus.blur();
                  return [flatRow, sameAsFolder, block, before + '>' + after].join('|');
                })()
                """).ConfigureAwait(false);
            Check(flat == "true|true|true|0>1", $"a closed agent row is flat (30px, no border, a folder row's height), an open agent is a muted block, and the + replaces the count on focus ('{flat}')");
            // Dragging an agent's header down one place (past the next card) reorders the cards and saves the order; the drop opens nothing.
            var dragged = await Js("""
                (async () => {
                  const list = document.querySelector('.device-profiles[data-sort="profiles:local"]');
                  const ids = () => [...list.children].map(c => c.dataset.sortItem).join(',');
                  const first = list.children[0], head = first.querySelector('.profile-head');
                  const open = first.classList.contains('open'), before = ids(), r = head.getBoundingClientRect();
                  const o = y => ({ bubbles: true, cancelable: true, clientX: r.left + 20, clientY: y, button: 0, pointerId: 1, isPrimary: true });
                  head.dispatchEvent(new PointerEvent('pointerdown', o(r.top + 5)));
                  for (let i = 1; i <= 20; i++) { window.dispatchEvent(new PointerEvent('pointermove', o(r.top + 5 + i * 8))); await new Promise(z => setTimeout(z, 16)); }
                  window.dispatchEvent(new PointerEvent('pointerup', o(r.top + 165)));
                  head.click();
                  await new Promise(z => setTimeout(z, 400));
                  const leftover = [...list.children].filter(c => c.style.transform).length;
                  return before + '>' + ids() + '|' + (first.classList.contains('open') === open) + '|' + leftover;
                })()
                """).ConfigureAwait(false);
            var dragParts = dragged.Split('|');
            var orders = dragParts[0].Split('>');
            var savedOrder = string.Join(",", layout.Layout.OrderOf(ShellLayout.ProfilesList(ShellLayout.LocalDevice)));
            Check(dragParts.Length == 3 && orders.Length == 2 && orders[0] != orders[1] && savedOrder == orders[1] && dragParts[1] == "true" && dragParts[2] == "0",
                $"dragging an agent reorders the cards, saves the order and toggles nothing ('{dragged}')");
            layout.Update(l => l with { Orders = l.Orders.Remove(ShellLayout.ProfilesList(ShellLayout.LocalDevice)) });
            // A bot's card collapses with its Bot Chat row: the row shows only while the card is open, like its other chats.
            var botCollapse = await Js("""
                (async () => {
                  const card = [...document.querySelectorAll('.device-profiles[data-sort="profiles:local"] > *')].find(c => c.querySelector('[data-bot-chat]'));
                  if (!card) return 'no bot card';
                  const head = card.querySelector('.profile-head');
                  const wait = () => new Promise(z => setTimeout(z, 250));
                  const wasOpen = head.getAttribute('aria-expanded') === 'true';
                  if (!wasOpen) { head.click(); await wait(); }
                  const openRow = !!card.querySelector('[data-bot-chat]');
                  head.click(); await wait();
                  const closedRow = !!card.querySelector('[data-bot-chat]');
                  if (wasOpen) { head.click(); await wait(); }
                  return 'open:' + openRow + '|closed:' + closedRow;
                })()
                """).ConfigureAwait(false);
            Check(botCollapse is "open:true|closed:false" or "no bot card",
                $"a collapsed bot card hides its Bot Chat row with its other chats ('{botCollapse}')");
            // Right-clicking the footer lists every gauge; unticking one hides it, and the choice is saved.
            var footer = await Js("""
                (async () => {
                  const bar = document.querySelector('.statusbar'), r = bar.getBoundingClientRect();
                  bar.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: r.right - 300, clientY: r.top + 8, button: 2 }));
                  await new Promise(z => setTimeout(z, 250));
                  const menu = document.querySelector('.footer-menu');
                  if (!menu) return 'no menu';
                  const items = menu.querySelectorAll('[role=menuitemcheckbox]').length;
                  const inside = menu.getBoundingClientRect().bottom <= innerHeight;
                  menu.querySelector('[data-item=cache]').click();
                  await new Promise(z => setTimeout(z, 200));
                  document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
                  await new Promise(z => setTimeout(z, 150));
                  return items + '|' + inside + '|' + !!document.querySelector('.footer-menu');
                })()
                """).ConfigureAwait(false);
            Check(footer == $"{FooterItems.All.Count}|true|false" && !layout.Layout.FooterShown.Contains(FooterItems.Cache),
                $"right-clicking the footer lists its {FooterItems.All.Count} items inside the window; unticking hides one and Escape closes ('{footer}')");
            layout.Update(l => l with { Footer = null });
            // The machine item names the active chat's machine by its own name (the host name, not "This device", so it matches
            // the "· machine" tabs and cards add), at the footer's far left.
            var ownName = GroupsService.LocalNames.Count > 0 ? Mercury.Core.Groups.GroupMembership.ShortHost(GroupsService.LocalNames[0]) : "This device";
            var machine = await Js("""
                (() => {
                  const bar = document.querySelector('.statusbar'), m = bar?.querySelector('.footer-item.machine');
                  if (!m) return 'none';
                  return (m.querySelector('.machine-name')?.textContent.trim() ?? '') + '|' + (m.getBoundingClientRect().left - bar.getBoundingClientRect().left < 40) + '|' + m.title;
                })()
                """, v => v.StartsWith(ownName + "|", StringComparison.Ordinal)).ConfigureAwait(false);
            Check(machine.StartsWith($"{ownName}|true|{ownName} · ", StringComparison.Ordinal),
                $"the footer's far left names the chat's machine by its own name, agent in the tooltip ('{machine}')");
            // The Agents page lists this device's agents; the default agent opens in the Settings layout (its areas in the
            // rail, the shown area's panels as jumps), fills its rows from its own config (read only: the check never
            // writes an agent's settings), searches its own rows, and gives the chats back.
            var agentsPage = await Js("""
                (async () => {
                  const wait = (f, ms) => new Promise(res => { const s = performance.now(); const t = () => { const v = f(); if (v || performance.now() - s > ms) res(v); else setTimeout(t, 50); }; t(); });
                  const key = (el, k) => el.dispatchEvent(new KeyboardEvent('keydown', { key: k, bubbles: true, cancelable: true }));
                  const t0 = performance.now();
                  document.querySelector('#rail-agents').click();
                  if (!await wait(() => document.querySelector('.agents-machine[data-machine=local] .agent-card[data-agent=default]'), 15000)) return 'no directory';
                  const listed = Math.round(performance.now() - t0);
                  const cards = document.querySelectorAll('.agents-machine[data-machine=local] .agent-card[data-agent]').length;
                  document.querySelector('.agent-card[data-agent=default]').click();
                  const areas = (await wait(() => document.querySelectorAll('.agents-page .settings-area-btn').length, 5000)) || 0;
                  const soul = !!await wait(() => document.querySelector('#soul-text'), 15000);
                  document.querySelector('.agents-page .settings-area-btn[data-area="thinks"]').click();
                  const threshold = await wait(() => { const v = document.querySelector('[data-row="compression-threshold"] input')?.value; return v && /^\d+$/.test(v) ? v : null; }, 15000);
                  const models = !!await wait(() => document.querySelector('[data-row="default-model"] .model-field-button') && document.querySelector('[data-row="compression-model"] .model-field-button') && document.querySelector('[data-row="delegation-model"] .model-field-button'), 15000);
                  // Opened and closed only: picking would rewrite the real agent's default model.
                  document.querySelector('[data-row="default-model"] .model-field-button')?.click();
                  const picker = await wait(() => { const m = document.querySelector('[data-row="default-model"] .route-menu.models'); return m && m.querySelector('.route-group[data-vendor]') && m.querySelector('[data-model]') ? m.querySelectorAll('.route-group').length + ':' + (document.activeElement === m.querySelector('.route-search')) : null; }, 5000) || 'no menu';
                  key(document.querySelector('[data-row="default-model"] .route-search'), 'Escape');
                  const pickerClosed = !!await wait(() => !document.querySelector('[data-row="default-model"] .route-menu'), 3000);
                  // Compression's picker leads with its "Auto (main model)" row; unfolded and closed only.
                  document.querySelector('[data-row="compression-model"] .model-field-button')?.click();
                  const auto = await wait(() => document.querySelector('[data-row="compression-model"] .route-menu [data-model-auto]')?.textContent.trim(), 5000) || 'no auto row';
                  key(document.querySelector('[data-row="compression-model"] .route-search'), 'Escape');
                  const autoClosed = !!await wait(() => !document.querySelector('[data-row="compression-model"] .route-menu'), 3000);
                  const jumps = document.querySelectorAll('.agents-page .settings-jump').length;
                  const failed = [...document.querySelectorAll('.agents-page .setting-value.failed, .agents-page .setting-error')].map(v => v.closest('[data-row]')?.dataset.row).join(',');
                  const search = document.querySelector('#agent-search');
                  search.focus();
                  search.value = 'compaction';
                  search.dispatchEvent(new Event('input', { bubbles: true }));
                  const found = await wait(() => { const n = document.querySelectorAll('.agents-page .setting-row').length; return n === 4 ? n : 0; }, 3000);
                  key(search, 'Escape');
                  const cleared = !!await wait(() => !search.value && document.querySelectorAll('.agents-page .settings-area').length === 1, 3000);
                  search.value = 'personality';
                  search.dispatchEvent(new Event('input', { bubbles: true }));
                  const pers = await wait(() => { const s = document.querySelector('[data-row="personality"] select'); return s && s.options.length > 1 ? s.options[0].textContent + ':' + [...s.options].some(o => o.value === 'concise') + ':' + s.options.length : null; }, 5000) || 'no select';
                  key(search, 'Escape');
                  await wait(() => !search.value, 3000);
                  search.blur();
                  document.querySelector('#rail-chats').click();
                  await new Promise(z => setTimeout(z, 150));
                  return [cards, listed, areas, soul, threshold, models, jumps, failed || 'none', found, cleared, !document.querySelector('.agents-page'), pers, picker, pickerClosed && autoClosed, auto].join('|');
                })()
                """).ConfigureAwait(false);
            var ap = agentsPage.Split('|');
            Check(ap.Length == 15 && int.TryParse(ap[0], out var agentCards) && agentCards > 0 && ap[2] == "6" && ap[3] == "true" && ap[4].Length > 0 && ap[5] == "true"
                && ap[6] == "6" && ap[7] == "none" && ap[8] == "4" && ap[9] == "true" && ap[10] == "true",
                $"the Agents page lists this device's agents; an agent opens in the Settings layout, reads its rows, searches them and gives the chats back ('{agentsPage}')");
            var persParts = ap.Length == 15 ? ap[11].Split(':') : [];
            Check(persParts.Length == 3 && persParts[0] == "None" && persParts[1] == "true" && int.TryParse(persParts[2], out var persCount) && persCount >= 15,
                $"the agent's Personality is a dropdown: None, then the built-ins and any custom ones ('{(ap.Length == 15 ? ap[11] : agentsPage)}')");
            var pickerParts = ap.Length == 15 ? ap[12].Split(':') : [];
            Check(pickerParts.Length == 2 && int.TryParse(pickerParts[0], out var vendors) && vendors > 0 && pickerParts[1] == "true" && ap[13] == "true",
                $"the agent's Default model opens the composer's model picker (vendor headers, search focused) and Escape closes it ('{(ap.Length == 15 ? ap[12] + "|" + ap[13] : agentsPage)}')");
            // A machine header's + opens the Agents page with a blank New agent dialog for that machine. Cancelled, never created.
            var machineNew = await Js("""
                (async () => {
                  const wait = (f, ms) => new Promise(res => { const s = performance.now(); const t = () => { const v = f(); if (v || performance.now() - s > ms) res(v); else setTimeout(t, 50); }; t(); });
                  const plus = await wait(() => document.querySelector('.device-header[data-device=local] [data-device-new-agent=local]'), 5000);
                  if (!plus) return 'no plus';
                  const hidden = getComputedStyle(plus).opacity === '0';
                  plus.click();
                  const dialog = await wait(() => document.querySelector('.agents-page .agents-dialog'), 8000);
                  if (!dialog) return 'no dialog';
                  const what = [hidden, dialog.dataset.createMachine, dialog.querySelector('h2')?.textContent.trim(), !!dialog.querySelector('#new-agent-name'), document.activeElement?.id || ''].join(':');
                  [...dialog.querySelectorAll('button')].find(b => b.textContent.trim() === 'Cancel')?.click();
                  const closed = !!await wait(() => !document.querySelector('.agents-dialog'), 3000);
                  document.querySelector('#rail-chats').click();
                  const back = !!await wait(() => !document.querySelector('.agents-page'), 3000);
                  return what + '|' + closed + '|' + back;
                })()
                """).ConfigureAwait(false);
            Check(machineNew.StartsWith("true:local:New agent:true:", StringComparison.Ordinal) && machineNew.EndsWith("|true|true", StringComparison.Ordinal),
                $"a machine header's + (hidden until hovered) opens the Agents page with a blank New agent dialog for that machine; Cancel closes it ('{machineNew}')");
            Check(ap.Length == 15 && ap[14] == "Auto (main model)",
                $"the agent's Compression model uses the same picker with its Auto row first ('{(ap.Length == 15 ? ap[14] : agentsPage)}')");
            // Looks: a custom hex colour and a letter set on the default agent through its page show on the page's orb and on
            // its chats-panel card, bad input shows on the row, and a letter set then cleared at once ends cleared. The writes
            // land in SelfCheckAppearance's memory (never on the real agent) and are dropped when the step ends.
            var looks = await Js("""
                (async () => {
                  try {
                    const wait = (f, ms) => new Promise(res => { const s = performance.now(); const t = () => { const v = f(); if (v || performance.now() - s > ms) res(v); else setTimeout(t, 50); }; t(); });
                    const fire = (get, v) => { const el = get(); el.focus(); el.value = v; el.dispatchEvent(new Event('input', { bubbles: true })); el.dispatchEvent(new Event('change', { bubbles: true })); };
                    const change = async (get, v) => { let el = get(); el.focus(); el.value = v; el.dispatchEvent(new Event('input', { bubbles: true })); await new Promise(z => setTimeout(z, 100)); el = get() ?? el; el.dispatchEvent(new Event('change', { bubbles: true })); await new Promise(z => setTimeout(z, 150)); };
                    const preview = () => document.querySelector('.agents-page [data-role=glyph-preview]');
                    const avatar = () => document.querySelector('.profile-card[data-profile=default] .profile-head .avatar');
                    const picker = () => document.querySelector('[data-row=agent-color] [data-action=custom-color]');
                    const glyphBox = () => document.querySelector('[data-glyph-editor] [data-field=agent-glyph]');
                    // The letter is edited in a small editor the orb opens; a pick or Use closes it.
                    const editor = async () => { if (!glyphBox()) preview().click(); return !!await wait(glyphBox, 3000); };
                    const typeGlyph = async v => { await editor(); await change(glyphBox, v); glyphBox()?.closest('form')?.requestSubmit(); await new Promise(z => setTimeout(z, 150)); };
                    const openPage = async () => {
                      document.querySelector('#rail-agents').click();
                      // The page may reopen on the agent it showed last.
                      const first = await wait(() => document.querySelector('.agent-card[data-agent=default]') || document.querySelector('.agents-page .settings-area-btn'), 15000);
                      if (!first) return false;
                      if (first.classList.contains('agent-card')) first.click();
                      (await wait(() => document.querySelector('.agents-page .settings-area-btn[data-area="who"]'), 15000))?.click();
                      return !!await wait(() => picker() && preview(), 15000);
                    };
                    // The page being left is gone before the next visit starts: acting on it while it is torn down loses the edit.
                    const onChats = async (want, color) => { document.querySelector('#rail-chats').click(); return !!await wait(() => !document.querySelector('.agents-page') && avatar()?.textContent === want && (!color || /aabbcc|170, 187, 204/i.test(avatar().style.getPropertyValue('--avatar'))), 8000); };
                    if (!await openPage()) return 'no rows';
                    await editor(); const plain = glyphBox().placeholder;
                    const out = [!!document.querySelector('[data-row=agent-color] [data-action=custom-color]')];
                    await typeGlyph('abc');
                    out.push(!!await wait(() => document.querySelector('[data-glyph-editor] .ge-error'), 5000));
                    await typeGlyph('\u{1F642}');
                    out.push(!!await wait(() => preview()?.textContent === '\u{1F642}' && !glyphBox(), 8000));
                    await editor();
                    document.querySelector('[data-glyph-editor] [data-glyph="\u{1F916}"]').click();
                    out.push(!!await wait(() => preview()?.textContent === '\u{1F916}' && !glyphBox(), 8000));
                    await typeGlyph('\u{1F642}');
                    await change(picker, '#aabbcc');
                    out.push(!!await wait(() => document.querySelector('[data-action=custom-color].current'), 8000));
                    out.push(!!await wait(() => /aabbcc|170, 187, 204/i.test(preview()?.style.getPropertyValue('--orb') ?? ''), 8000));
                    out.push(await onChats('\u{1F642}', true));
                    if (!await openPage()) return out.join('|') + '|no rows after';
                    await editor(); out.push(glyphBox().value === '\u{1F642}');
                    document.querySelector('[data-glyph-editor] [data-action=glyph-initial]').click();
                    await wait(() => preview()?.textContent === plain && !preview().closest('[data-row]')?.querySelector('.setting-status.saving'), 8000);
                    await new Promise(z => setTimeout(z, 500));
                    // Set then clear in the same breath: the clear is not lost while the first save is still out.
                    await typeGlyph('Q');
                    await editor();
                    document.querySelector('[data-glyph-editor] [data-action=glyph-initial]').click();
                    out.push(!!await wait(() => preview()?.textContent === plain, 8000));
                    out.push(await onChats(plain, true));
                    return out.join('|');
                  } catch (e) { return 'error:' + e; }
                })()
                """).ConfigureAwait(false);
            var lk = looks.Split('|');
            Check(lk.Length == 10 && lk.All(v => v == "true"),
                $"the agent page sets a custom colour and a letter or emoji through the orb's editor (bad input is refused there), the page's orb and the chats-panel card show them, and a letter set then cleared at once ends cleared ('{looks}')");
            Check(SelfCheckAppearance.Current is { Kept: > 0 },
                "the agent page's appearance writes stayed in the check's memory and none reached the real agent");
            SelfCheckAppearance.Current?.Clear();
            if (pool?.Find(GatewayPool.LocalId)?.Chats is { } looksChats) await looksChats.ReloadAgentsAsync().ConfigureAwait(false);
            // Scheduled jobs: the rail opens the page over the chats and the machine's section appears. Read only: the
            // check never creates, edits, runs or deletes a real job.
            var schedulesPage = await Js("""
                (async () => {
                  const wait = (f, ms) => new Promise(res => { const s = performance.now(); const t = () => { const v = f(); if (v || performance.now() - s > ms) res(v); else setTimeout(t, 50); }; t(); });
                  document.querySelector('#rail-schedules').click();
                  const head = await wait(() => document.querySelector('.schedules-page h1')?.textContent.trim(), 5000);
                  const section = !!await wait(() => document.querySelector('.schedules-page .agents-machine[data-machine=local]'), 15000);
                  const settled = !!await wait(() => !document.querySelector('.schedules-page .agents-machine[data-machine=local] .agents-note')?.textContent.includes('Loading'), 15000);
                  const covers = getComputedStyle(document.querySelector('.shell > .main')).visibility === 'hidden';
                  const active = document.querySelector('#rail-schedules').classList.contains('active');
                  const local = () => document.querySelector('.schedules-page .agents-machine[data-machine=local]');
                  const fold = () => local().querySelector('[data-fold=machine]');
                  const body = () => local().querySelectorAll('.schedule-agent, .agents-note, .agents-error').length;
                  const before = body() > 0 && fold().getAttribute('aria-expanded') === 'true';
                  fold().click();
                  const folded = !!await wait(() => body() === 0 && fold().getAttribute('aria-expanded') === 'false', 3000);
                  fold().click();
                  const unfolded = !!await wait(() => body() > 0 && fold().getAttribute('aria-expanded') === 'true', 3000);
                  document.querySelector('#rail-chats').click();
                  await wait(() => !document.querySelector('.schedules-page'), 3000);
                  return [head, section, settled, covers, active, `${before}:${folded}:${unfolded}`, !document.querySelector('.schedules-page')].join('|');
                })()
                """).ConfigureAwait(false);
            Check(schedulesPage == "Scheduled jobs|true|true|true|true|true:true:true|true",
                $"the Scheduled jobs page opens from the rail over the chats, lists this device's section, folds and unfolds it, and gives the chats back ('{schedulesPage}')");
            // The Library: lists what the agents' recent chats made, counts per tab, a search narrows the rows (read only).
            var libraryPage = await Js(SelfCheckLibrary.Script).ConfigureAwait(false);
            Check(SelfCheckLibrary.Passed(libraryPage), $"the Library page shows its header and tabs with counts, reading ends, a search narrows the rows and the chats come back ('{libraryPage}')");
            // Settings: the gear opens the page over the chats; a footer switch saves to the layout at once; agent settings
            // are not here, only a pointer to the Agents page (a search for one finds it); Escape clears the search, then
            // closes the page.
            var settingsPage = await Js("""
                (async () => {
                  const wait = (f, ms) => new Promise(res => { const s = performance.now(); const t = () => { const v = f(); if (v || performance.now() - s > ms) res(v); else setTimeout(t, 50); }; t(); });
                  const key = (el, k) => el.dispatchEvent(new KeyboardEvent('keydown', { key: k, bubbles: true, cancelable: true }));
                  document.querySelector('#rail-settings').click();
                  const page = await wait(() => document.querySelector('.settings-page'), 5000);
                  if (!page) return 'no page';
                  const covers = page.clientHeight === document.querySelector('.shell').clientHeight && getComputedStyle(document.querySelector('.shell > .main')).visibility === 'hidden';
                  const sw = document.querySelector('[data-row="footer-cache"] input');
                  sw.click();
                  const saved = !!await wait(() => document.querySelector('[data-row="footer-cache"] .setting-status.saved'), 3000);
                  const jumps = document.querySelectorAll('.settings-jump').length;
                  const areas = [...document.querySelectorAll('.settings-area-btn')].map(b => b.dataset.area).join(',');
                  const search = document.querySelector('#settings-search');
                  search.focus();
                  search.value = 'compaction';
                  search.dispatchEvent(new Event('input', { bubbles: true }));
                  const found = await wait(() => { const r = [...document.querySelectorAll('.setting-row')]; return r.length === 1 && r[0].dataset.row === 'agent-settings' && r[0].querySelector('[data-action="open-agents"]') ? 1 : 0; }, 3000);
                  key(search, 'Escape');
                  const cleared = !!await wait(() => !search.value && document.querySelector('.settings-area[data-area="interface"]') && document.querySelectorAll('.settings-area').length === 1, 3000);
                  search.blur();
                  key(document.body, 'Escape');
                  const closed = !!await wait(() => !document.querySelector('.settings-page'), 3000);
                  return [covers, saved, jumps, areas, found, cleared, closed].join('|');
                })()
                """).ConfigureAwait(false);
            var sp = settingsPage.Split('|');
            var footerOff = !layout.Layout.FooterShown.Contains(FooterItems.Cache);
            layout.Update(l => l with { Footer = null });
            Check(sp.Length == 7 && sp[0] == "true" && sp[1] == "true" && sp[2] == "2" && sp[3] == "interface,notifications,collab-groups,boards,appearance,agents,machines,about" && sp[4] == "1" && sp[5] == "true" && sp[6] == "true" && footerOff
                && layout.Layout.Section == ShellSection.Chats,
                $"Settings opens over the chats, saves a footer switch, keeps agent settings on the agents' pages, searches by keyword, and Escape clears then closes ('{settingsPage}', footer saved {footerOff})");
            // Settings > Machines shows this device's real Hermes version from the gateway's own update check (read when the
            // machine connected; nothing is asked of the update routes but GETs here), and a waiting update also dots its
            // machine's header in the chats panel.
            var machineVersion = await Js("""
                (async () => {
                  const wait = (f, ms) => new Promise(res => { const s = performance.now(); const t = () => { const v = f(); if (v || performance.now() - s > ms) res(v); else setTimeout(t, 50); }; t(); });
                  document.querySelector('#rail-settings').click();
                  if (!await wait(() => document.querySelector('.settings-page'), 5000)) return 'no page';
                  document.querySelector('.settings-area-btn[data-area="machines"]').click();
                  const row = await wait(() => { const r = document.querySelector('.mver[data-machine-version="local"]'); return r && !['idle', 'checking'].includes(r.dataset.state) ? r : null; }, 20000);
                  const out = row ? [row.dataset.state, row.querySelector('.mver-line')?.textContent ?? '', row.querySelector('.mver-note')?.textContent ?? ''].join('~') : 'no answer';
                  const mark = document.querySelector('.device-header[data-device="local"] [data-update-mark]')
                  const dot = !mark ? 'nodot' : mark.dataset.mark === 'available' && mark.querySelector('svg') && getComputedStyle(mark).animationName === 'none' ? 'dot' : 'bad-mark';
                  document.body.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
                  await wait(() => !document.querySelector('.settings-page'), 3000);
                  return out + '|' + dot;
                })()
                """).ConfigureAwait(false);
            var mv = machineVersion.Split('|');
            var mvParts = mv[0].Split('~');
            Check(mv.Length == 2 && mvParts.Length == 3 && mvParts[0] is "uptodate" or "available" or "manual" && System.Text.RegularExpressions.Regex.IsMatch(mvParts[1], @"^v\d+\.\d+\.\d+")
                && (mvParts[0] == "available") == (mv[1] == "dot"),
                $"Settings > Machines shows this device's real Hermes version and update state, and the machine header's update arrow follows it ('{machineVersion}')");
            // The machine menu (⋯ or right-click on a header): This device lists its rows, and the update row is there exactly when
            // the check says an update is waiting. Nothing is run but "Machine settings", which only opens Settings > Machines at
            // that machine; Update/Cancel/Reconnect are never clicked.
            var machineMenu = await Js("""
                (async () => {
                  const wait = (f, ms) => new Promise(res => { const s = performance.now(); const t = () => { const v = f(); if (v || performance.now() - s > ms) res(v); else setTimeout(t, 50); }; t(); });
                  const header = document.querySelector('.device-header[data-device="local"]');
                  if (!header) return 'no header';
                  const waiting = !!header.querySelector('[data-update-mark][data-mark="available"]');
                  header.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: header.getBoundingClientRect().left + 40, clientY: header.getBoundingClientRect().bottom }));
                  const menu = await wait(() => document.querySelector('.machine-actions-menu'), 3000);
                  if (!menu) return 'no menu';
                  const labels = [...menu.querySelectorAll('[role=menuitem]')].map(b => b.textContent.trim());
                  const update = labels.find(l => l.startsWith('Update Hermes')) ?? '';
                  const unfolded = header.classList.contains('menu-open');
                  document.body.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
                  document.dispatchEvent(new MouseEvent('mousedown', { bubbles: true }));
                  const closed = await wait(() => !document.querySelector('.machine-actions-menu'), 3000);
                  header.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 60, clientY: 60, button: 2 }));
                  const again = await wait(() => document.querySelector('.machine-actions-menu'), 3000);
                  again?.querySelector('[data-action=settings]')?.click();
                  const row = await wait(() => document.querySelector('.settings-page .mver[data-machine-version="local"]'), 5000);
                  const shown = !!row && document.querySelector('.settings-area-btn[data-area="machines"]')?.getAttribute('aria-current') === 'true';
                  document.body.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
                  await wait(() => !document.querySelector('.settings-page'), 3000);
                  return [waiting, update, labels.includes('New chat on This device'), labels.at(-1), unfolded, !!closed, !!again, shown].join('|');
                })()
                """).ConfigureAwait(false);
            var mm = machineMenu.Split('|');
            Check(mm.Length == 8 && (mm[0] == "true") == mm[1].StartsWith("Update Hermes to v", StringComparison.Ordinal) && mm[2] == "true" && mm[3] == "Machine settings"
                && mm[4] == "true" && mm[5] == "true" && mm[6] == "true" && mm[7] == "true",
                $"The machine menu opens on This device (⋯ and right-click), lists the update row when the check says one is waiting, closes on Escape, and Machine settings opens Settings > Machines at that machine ('{machineMenu}')");
            // A pasted image becomes a chip with its thumbnail (held by the session, not the page); × takes it off.
            var paste = await Js("""
                (async () => {
                  const wait = (f, ms) => new Promise(res => { const s = performance.now(); const t = () => { const v = f(); if (v || performance.now() - s > ms) res(v); else setTimeout(t, 50); }; t(); });
                  const pane = document.querySelector('.tabpane.active .chat');
                  const input = pane?.querySelector('.composer-input');
                  if (!input || !pane._view) return 'no composer';
                  const canvas = document.createElement('canvas'); canvas.width = 40; canvas.height = 30;
                  canvas.getContext('2d').fillRect(0, 0, 40, 30);
                  const blob = await new Promise(r => canvas.toBlob(r, 'image/png'));
                  const dt = new DataTransfer(); dt.items.add(new File([blob], 'image.png', { type: 'image/png' }));
                  const t0 = performance.now();
                  input.dispatchEvent(new ClipboardEvent('paste', { clipboardData: dt, bubbles: true, cancelable: true }));
                  if (!await wait(() => pane.querySelector('.composer-file img'), 5000)) return 'no chip';
                  return Math.round(performance.now() - t0) + '|' + pane.closest('.tabpane').dataset.tab + '|' + input.dataset.attachments;
                })()
                """).ConfigureAwait(false);
            var pasted = paste.Split('|');
            var draftHeld = pasted.Length == 3 && Guid.TryParse(pasted[1], out var pasteTab) && hub.Get(pasteTab)?.DraftAttachments is [{ Kind: AttachmentKind.Image }];
            Check(draftHeld && pasted[2] == "1" && int.TryParse(pasted[0], out var pasteMs) && pasteMs < 1000,
                $"a pasted image becomes a thumbnail chip the session holds, within a second ('{paste}' ms|tab|count)");
            var removed = await Js("""
                (async () => {
                  const pane = document.querySelector('.tabpane.active .chat');
                  pane.querySelector('.composer-file-remove')?.click();
                  for (let i = 0; i < 60 && pane.querySelector('.composer-file'); i++) await new Promise(r => setTimeout(r, 50));
                  return String(pane.querySelectorAll('.composer-file').length);
                })()
                """).ConfigureAwait(false);
            Check(removed == "0" && pasted.Length == 3 && Guid.TryParse(pasted[1], out var removedTab) && hub.Get(removedTab)?.DraftAttachments.Count == 0,
                $"the chip's × takes the file back out of the message ('{removed}' left)");
            var firstRow = await Js("(() => { const r = document.querySelector('.session-row'); return r ? r.dataset.session + '|' + r.querySelector('.row-title').textContent : ''; })()", v => v.Length > 0, 150).ConfigureAwait(false);
            Check(firstRow.Length > 0, $"an expanded profile shows its sessions ('{firstRow}')");
            if (firstRow.Split('|') is [var sessionId, var rowTitle])
            {
                var tabsBefore = tabs.Tabs.Count;
                var clickRow = $"document.querySelector('.session-row[data-session=\"{sessionId}\"]').click()";
                var openMs = await Js($$"""
                    new Promise(done => {
                      const t0 = performance.now();
                      {{clickRow}};
                      const wait = () => document.querySelector('.tab.active .tab-title')?.textContent === {{System.Text.Json.JsonSerializer.Serialize(rowTitle)}}
                        ? requestAnimationFrame(() => done(String(Math.round(performance.now() - t0))))
                        : requestAnimationFrame(wait);
                      wait();
                    })
                    """).ConfigureAwait(false);
                Check(int.TryParse(openMs, out var oms) && oms < 150, $"clicking a session opens its tab, titled, quickly ({openMs} ms)");
                var transcriptMs = await Js($$"""
                    new Promise(done => {
                      const t0 = performance.now();
                      const wait = () => {
                        const pane = document.querySelector('.tabpane.active');
                        if (pane?.querySelector('.message')) return requestAnimationFrame(() => done(String(Math.round(performance.now() - t0)) + '|' + pane.querySelectorAll('.message').length));
                        if (performance.now() - t0 > 10000) return done('timeout|' + (pane?.querySelector('.transcript-content')?.innerText ?? '').slice(0, 120));
                        requestAnimationFrame(wait);
                      };
                      wait();
                    })
                    """).ConfigureAwait(false);
                Check(!transcriptMs.StartsWith("timeout", StringComparison.Ordinal), $"the unfolded chat's transcript paints its messages ({transcriptMs.Replace("|", " ms, ", StringComparison.Ordinal)} bubbles)");
                var atBottom = await Js("""
                    (() => { const s = document.querySelector('.tabpane.active .transcript'); return String(Math.abs(s.scrollHeight - s.scrollTop - s.clientHeight) < 4); })()
                    """, v => v == "true", 30).ConfigureAwait(false);
                Check(atBottom == "true", "a freshly unfolded transcript sits at its latest message");

                // Away and back: the transcript must still be there, untouched, with no skeleton or reload in between.
                var unfoldedTab = tabs.Active!.Id;
                var resumesBefore = hub.Get(unfoldedTab)?.State;
                await page.ExecuteJavaScriptAsync($"document.querySelector('.tab[data-tab=\"{first}\"]').click()").ConfigureAwait(false);
                await Js($"document.querySelector('.tabpane.active')?.dataset.tab", v => v == first.ToString()).ConfigureAwait(false);
                // Measured on the first frame that shows the unfolded tab's pane (its click is a round trip to .NET, which can
                // take two frames in headless runs; the paint time is bounded separately below), so a late switch can't read as a reload.
                var backAgain = await Js($$"""
                    new Promise(done => {
                      const before = document.querySelectorAll('.tabpane[data-tab="{{unfoldedTab}}"] .message').length;
                      const t0 = performance.now();
                      document.querySelector('.tab[data-tab="{{unfoldedTab}}"]').click();
                      const wait = () => {
                        const pane = document.querySelector('.tabpane.active');
                        if (pane?.dataset.tab === '{{unfoldedTab}}')
                          return requestAnimationFrame(() => done(pane.dataset.tab + '|' + before + '|' + pane.querySelectorAll('.message').length + '|' + (pane.querySelector('.transcript-skeleton') ? 'skeleton' : 'none') + '|' + Math.round(performance.now() - t0)));
                        if (performance.now() - t0 > 5000) return done('timeout');
                        requestAnimationFrame(wait);
                      };
                      wait();
                    })
                    """).ConfigureAwait(false);
                var parts = backAgain.Split('|');
                Check(parts.Length == 5 && parts[0] == unfoldedTab.ToString() && parts[1] == parts[2] && parts[1] != "0" && parts[3] == "none" && resumesBefore == ChatLoadState.Ready,
                    $"switching back to an unfolded chat shows the same bubbles once painted, no reload ('{backAgain}')");
                Check(parts.Length == 5 && int.TryParse(parts[4], out var backMs) && backMs < 150, $"switching back to an unfolded chat paints quickly ({(parts.Length == 5 ? parts[4] : backAgain)} ms)");
                var highlighted = await Js($"document.querySelector('.session-row.active')?.dataset.session ?? ''", v => v == sessionId).ConfigureAwait(false);
                Check(highlighted == sessionId, "the open tab's session is highlighted in the panel");
                await page.ExecuteJavaScriptAsync(clickRow).ConfigureAwait(false);
                await Task.Delay(300).ConfigureAwait(false);
                Check(tabs.Tabs.Count == tabsBefore + 1, $"clicking the same session again focuses its tab instead of adding one ({tabs.Tabs.Count - tabsBefore} added)");

                await page.ExecuteJavaScriptAsync("""
                    (() => { const i = document.querySelector('#chats-search'); i.value = 'zzzz-no-such-chat'; i.dispatchEvent(new Event('input', { bubbles: true })); })()
                    """).ConfigureAwait(false);
                var filtered = await Js("String(document.querySelectorAll('.session-row').length)", v => v == "0").ConfigureAwait(false);
                await page.ExecuteJavaScriptAsync("""
                    (() => { const i = document.querySelector('#chats-search'); i.value = ''; i.dispatchEvent(new Event('input', { bubbles: true })); })()
                    """).ConfigureAwait(false);
                var restored = await Js("String(document.querySelectorAll('.session-row').length)", v => v != "0").ConfigureAwait(false);
                Check(filtered == "0" && restored != "0", $"search filters the rows and clearing it brings them back ({filtered} -> {restored})");

                // A window of its own has a separate service container: a service its components inject but it lacks renders it empty.
                // Runs on the unfolded existing chat (no prompt sent), so the plain self-check catches that break.
                if (windows is not null && tabs.Find(unfoldedTab)?.Session is { } liveRef)
                {
                    var own = windows.Open(liveRef, "Self-check window");
                    var moved = await PollStore(() => tabs.FindBySession(liveRef) is null).ConfigureAwait(false);
                    var rendered = await Poll(own.WebContents, """
                        (() => document.querySelector('.shell.detached') && !document.querySelector('.chats-panel')
                          && document.querySelectorAll('.tabpane.active .message').length > 0 ? 'ok' : '')()
                        """, v => v == "ok").ConfigureAwait(false);
                    Check(moved && rendered == "ok" && windows.IsOpen(liveRef), $"New window moves the chat out of the tabs into a window that shows it alone (moved={moved}, page='{rendered}')");
                    own.Close();
                    var closed = await PollStore(() => !windows.IsOpen(liveRef)).ConfigureAwait(false);
                    Check(closed, "closing the chat's window lets it go");
                }
            }

            await SourceGroupsAsync(page, tabs, layout, hub, pool, Check).ConfigureAwait(false);
            await SelfCheckChatTypes.RunAsync(layout, pool, (e, d, t) => Js(e, d, t), Check).ConfigureAwait(false);
            await RunGroupsAsync(page, tabs, layout, pool, Check).ConfigureAwait(false);

            // MERCURY_LIVE_CONTINUE=<script file>: a real delegate_task spawn then action='continue' in a hidden chat, the page
            // script polling the subagent rows (it prints its snapshots, and the tracker's rows are printed beside them).
            if (Environment.GetEnvironmentVariable("MERCURY_LIVE_CONTINUE") is { Length: > 0 } continueScript && File.Exists(continueScript))
            {
                await page.ExecuteJavaScriptAsync("document.querySelector('.tab-new').click()").ConfigureAwait(false);
                var continueTab = await PollStore(() => tabs.Active is { Session: null }).ConfigureAwait(false) ? tabs.Active!.Id : Guid.Empty;
                await Js($"document.querySelector('.tabpane.active')?.dataset.tab", v => v == continueTab.ToString()).ConfigureAwait(false);
                using var watching = new CancellationTokenSource();
                _ = Capture.WatchSubagentsAsync(hub, tabs, watching.Token);
                var answer = await page.ExecuteJavaScriptAsync((await File.ReadAllTextAsync(continueScript).ConfigureAwait(false)).Replace("__TAB__", continueTab.ToString())).ConfigureAwait(false);
                watching.Cancel();
                Console.WriteLine($"LIVE-CONTINUE {(answer is JsonValue cv && cv.TryGetValue<string>(out var cs) ? cs : answer?.ToJsonString())}");
            }

            if (liveTurn)
            {
                // One tiny real turn, typed and sent through the page, in a hidden session.
                await page.ExecuteJavaScriptAsync("document.querySelector('.tab-new').click()").ConfigureAwait(false);
                var liveTab = await PollStore(() => tabs.Active is { Session: null }).ConfigureAwait(false) ? tabs.Active!.Id : Guid.Empty;
                await Js($"document.querySelector('.tabpane.active')?.dataset.tab", v => v == liveTab.ToString()).ConfigureAwait(false);
                var streamedTask = Js($$"""
                    new Promise(done => {
                      const pane = document.querySelector('.tabpane[data-tab="{{liveTab}}"]');
                      const input = pane.querySelector('.composer-input');
                      input.focus();
                      input.value = 'Use the terminal tool to run `sleep 2 && echo mercury-live-ok`, then reply with exactly the word it printed.';
                      const t0 = performance.now();
                      input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }));
                      let firstUser = 0, firstAssistant = 0;
                      const lines = [];
                      const tick = () => {
                        const user = pane.querySelector('.message.from-user');
                        const reply = pane.querySelector('.message.from-assistant');
                        const line = pane.querySelector('.turn-activity .activity-text')?.textContent;
                        if (line && lines[lines.length - 1] !== line) lines.push(line);
                        if (user && !firstUser) firstUser = performance.now() - t0;
                        if (reply && !firstAssistant) firstAssistant = performance.now() - t0;
                        if (reply && !reply.classList.contains('pending') && reply.textContent.includes('mercury-live-ok'))
                          return done(Math.round(firstUser) + '|' + Math.round(firstAssistant) + '|' + Math.round(performance.now() - t0) + '|' + input.value.length + '|' + (pane.querySelector('.composer-send') ? 'send' : 'stop') + '|' + lines.join(' > ') + '|' + (pane.querySelector('.turn-activity') ? 'line-left' : 'line-gone'));
                        if (performance.now() - t0 > 90000) return done('timeout|' + pane.querySelector('.transcript-content').innerText.slice(0, 200));
                        requestAnimationFrame(tick);
                      };
                      tick();
                    })
                    """, tries: 1);
                // Mid-turn picture: taken once the line says a tool is running.
                if (Environment.GetEnvironmentVariable("MERCURY_CAPTURE_DIR") is { Length: > 0 } dir)
                {
                    var mid = await Js("document.querySelector('.tabpane.active .turn-activity .activity-text')?.textContent ?? ''", v => v.StartsWith("Running", StringComparison.Ordinal), 300).ConfigureAwait(false);
                    var image = await window.CapturePageAsync().ConfigureAwait(false);
                    await File.WriteAllBytesAsync(Path.Combine(dir, "midturn.png"), image.ToPng(2.0)).ConfigureAwait(false);
                    Console.WriteLine($"     captured mid-turn at '{mid}'");
                }
                var streamed = await streamedTask.ConfigureAwait(false);
                var t = streamed.Split('|');
                Check(t.Length == 7 && t[0] != "timeout" && int.Parse(t[0], System.Globalization.CultureInfo.InvariantCulture) < 100,
                    $"Enter sends: the prompt bubble shows at once and the composer clears ('{string.Join('|', t.Take(5))}')");
                Check(t.Length == 7 && t[3] == "0" && t[4] == "send", "after the reply settles the composer is empty and offers Send again");
                Check(t.Length == 7 && t[5].Contains("Running command", StringComparison.Ordinal) && t[5].Contains("Reviewing tool output", StringComparison.Ordinal),
                    $"the activity line narrates the turn ('{(t.Length == 7 ? t[5] : "")}')");
                Check(t.Length == 7 && t[6] == "line-gone", "the activity line goes away when the turn ends");
                Check(tabs.Find(liveTab)?.Session is not null, $"the new chat's tab now holds its session ({tabs.Find(liveTab)?.Session?.SessionId})");
                if (t.Length == 7) Console.WriteLine($"     live turn: prompt shown {t[0]} ms, reply started {t[1]} ms, settled {t[2]} ms");

                // Model and effort pickers, on the same hidden chat: the gateway's own session.info must follow.
                var pane = $".tabpane[data-tab=\"{liveTab}\"]";
                var routeShown = await Js($"document.querySelector('{pane} .route-button[data-route=model]')?.textContent.trim() ?? ''", v => v.Length > 0 && v != "Model").ConfigureAwait(false);
                await page.ExecuteJavaScriptAsync($"document.querySelector('{pane} .route-button[data-route=model]').click()").ConfigureAwait(false);
                var listed = await Js($"String(document.querySelectorAll('{pane} .route-menu.models [data-model]').length)", v => v != "0", 200).ConfigureAwait(false);
                if (Environment.GetEnvironmentVariable("MERCURY_CAPTURE_DIR") is { Length: > 0 } menuDir)
                {
                    var shot = await window.CapturePageAsync().ConfigureAwait(false);
                    await File.WriteAllBytesAsync(Path.Combine(menuDir, "model-menu.png"), shot.ToPng(2.0)).ConfigureAwait(false);
                }
                Check(listed != "0" && routeShown.Length > 0, $"the model picker shows the chat's model ('{routeShown}') and lists {listed} models");
                var fold = (await page.ExecuteJavaScriptAsync($$"""
                    (async () => {
                      const menu = document.querySelector('{{pane}} .route-menu.models');
                      const head = menu?.querySelector('.route-group[data-vendor="anthropic"]');
                      if (!head) return 'no anthropic header';
                      const rows = () => menu.querySelectorAll('[data-model="claude-sonnet-5-5"]').length;
                      const before = rows();
                      head.click();
                      await new Promise(r => setTimeout(r, 200));
                      const folded = rows() + ':' + menu.querySelector('.route-group[data-vendor="anthropic"]').getAttribute('aria-expanded');
                      menu.querySelector('.route-group[data-vendor="anthropic"]').click();
                      await new Promise(r => setTimeout(r, 200));
                      return before + '|' + folded + '|' + rows();
                    })()
                    """).ConfigureAwait(false))?.ToString() ?? "";
                Check(fold == "1|0:false|1", $"a vendor header in the model picker folds its models and unfolds them ('{fold}')");
                await page.ExecuteJavaScriptAsync($"document.querySelector('{pane} .route-menu.models [data-model=\"claude-sonnet-5-5\"]')?.click()").ConfigureAwait(false);
                var liveSession = hub.Get(liveTab);
                var switched = await PollStore(() => liveSession?.Model == "claude-sonnet-5-5" && liveSession.Error is null).ConfigureAwait(false);
                var modelLabel = await Js($"document.querySelector('{pane} .route-button[data-route=model]')?.textContent.trim() ?? ''", v => v.Contains("Sonnet", StringComparison.Ordinal)).ConfigureAwait(false);
                Check(switched && modelLabel.Contains("Sonnet 5.5", StringComparison.Ordinal), $"picking a model switches the chat on the gateway (model = {liveSession?.Model}, label '{modelLabel}', error = {liveSession?.Error})");
                await page.ExecuteJavaScriptAsync($"document.querySelector('{pane} .route-button[data-route=effort]').click()").ConfigureAwait(false);
                await Js($"document.querySelector('{pane} .route-menu.effort [data-effort=low]') ? 'y' : ''", v => v == "y").ConfigureAwait(false);
                await page.ExecuteJavaScriptAsync($"document.querySelector('{pane} .route-menu.effort [data-effort=low]').click()").ConfigureAwait(false);
                var effortSet = liveSession is not null && liveSession.RuntimeId is { } rid && gateway.Channel is { } ch2
                    && await PollStore(() => liveSession.Effort == "low").ConfigureAwait(false)
                    && (await ch2.RequestAsync("config.get", new System.Text.Json.Nodes.JsonObject { ["session_id"] = rid, ["key"] = "reasoning" }).ConfigureAwait(false))?["value"]?.ToString() == "low";
                Check(effortSet, $"picking an effort sets it for the chat on the gateway (effort = {liveSession?.Effort}, error = {liveSession?.Error})");

                // Slash commands, on the same hidden chat: the menu lists completions, and a command's answer lands as a note.
                var menu = await Js($$"""
                    (() => {
                      const input = document.querySelector('{{pane}} .composer-input');
                      if (!window.__slashTyped) { input.focus(); input.value = '/us'; input.dispatchEvent(new Event('input', { bubbles: true })); window.__slashTyped = 1; }
                      return [...document.querySelectorAll('{{pane}} .slash-menu [data-slash]')].map(r => r.dataset.slash).join(',');
                    })()
                    """, v => v.Length > 0).ConfigureAwait(false);
                Check(menu.Split(',').Contains("usage"), $"typing a command shows the gateway's completions ('{menu}')");
                if (Environment.GetEnvironmentVariable("MERCURY_CAPTURE_DIR") is { Length: > 0 } slashDir)
                {
                    var shot = await window.CapturePageAsync().ConfigureAwait(false);
                    await File.WriteAllBytesAsync(Path.Combine(slashDir, "slash-menu.png"), shot.ToPng(2.0)).ConfigureAwait(false);
                }
                async Task<string> RunTyped(string typed) => await Js($$"""
                    (() => {
                      const pane = document.querySelector('{{pane}}');
                      const done = [...pane.querySelectorAll('.command-note')].find(n => n.querySelector('.command-line code')?.textContent === '{{typed}}' && !n.querySelector('.command-running'));
                      if (done) return (done.classList.contains('failed') ? 'FAILED ' : '') + done.innerText.replace(/\s+/g, ' ').slice(0, 120);
                      const input = pane.querySelector('.composer-input');
                      if (input.dataset.ran !== '{{typed}}') {
                        input.dataset.ran = '{{typed}}';
                        input.focus(); input.value = '{{typed}}'; input.dispatchEvent(new Event('input', { bubbles: true }));
                        input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
                        input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }));
                      }
                      return '';
                    })()
                    """, v => v.Length > 0, 600).ConfigureAwait(false);
                var usage = await RunTyped("/usage").ConfigureAwait(false);
                Check(usage.Length > 0 && !usage.StartsWith("FAILED", StringComparison.Ordinal), $"/usage runs on the gateway and its answer shows as a note ('{usage}')");
                var compress = await RunTyped("/compress --preview").ConfigureAwait(false);
                Check(compress.Length > 0 && !compress.StartsWith("FAILED", StringComparison.Ordinal), $"/compress runs as the gateway's compress mutation ('{compress}')");

                // Busy input: Enter during a running tool follows the profile's busy setting. Under interrupt or steer the
                // turn takes the correction (it follows the reply so far, and the reply obeys it); under queue it waits.
                var busyMode = liveSession?.BusyMode;
                if (busyMode is BusyInputMode.Interrupt or BusyInputMode.Steer)
                {
                    var corrected = await Js($$"""
                        new Promise(done => {
                          const pane = document.querySelector('{{pane}}');
                          const input = pane.querySelector('.composer-input');
                          const type = text => { input.focus(); input.value = text; input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true })); };
                          const before = pane.querySelectorAll('.message.from-user').length;
                          type('Use the terminal tool to run exactly `sleep 6 && echo first`, then reply with just the word done.');
                          const t0 = performance.now();
                          let sent = false;
                          const tick = () => {
                            const running = pane.querySelector('.tool-card.running, .step-group .running, .turn-activity .activity-text')?.textContent ?? '';
                            if (!sent && /^Running/.test(pane.querySelector('.turn-activity .activity-text')?.textContent ?? '')) {
                              sent = true;
                              type('Correction: reply with just the word changed instead.');
                            }
                            const users = [...pane.querySelectorAll('.message.from-user')];
                            const correction = users.find(u => u.textContent.includes('Correction: reply with just'));
                            const last = [...pane.querySelectorAll('.message.from-assistant')].pop();
                            if (sent && correction && last && !last.classList.contains('pending') && !pane.querySelector('.turn-activity')
                                && correction.compareDocumentPosition(last) & Node.DOCUMENT_POSITION_FOLLOWING)
                              return done((correction.classList.contains('unconfirmed') ? 'unconfirmed' : 'confirmed') + '|' + last.textContent.trim().slice(-40) + '|' + (pane.querySelector('.queue-strip') ? 'queued' : 'not-queued'));
                            if (performance.now() - t0 > 120000) return done('timeout|' + pane.querySelector('.transcript-content').innerText.slice(-300).replace(/\s+/g, ' '));
                            requestAnimationFrame(tick);
                          };
                          tick();
                        })
                        """, tries: 1).ConfigureAwait(false);
                    var c = corrected.Split('|');
                    Check(c.Length == 3 && c[0] == "confirmed" && c[2] == "not-queued" && c[1].Contains("changed", StringComparison.OrdinalIgnoreCase),
                        $"Enter mid-turn in {busyMode} mode hands the turn the correction and the reply follows it ('{corrected}')");
                }
                else Console.WriteLine($"     busy mode is {busyMode?.ToString() ?? "unread"}: a mid-turn Enter queues, covered by the queue checks");

                // Chat actions. The menu is only unfolded and read on a panel row (the user's chats are never acted on);
                // "New window" runs on the hidden test chat, which moves out of the tabs, renders alone, and comes back.
                var items = await Js("""
                    (() => {
                      const menu = document.querySelector('.chat-actions-menu');
                      if (menu) return [...menu.querySelectorAll('[data-action]')].map(b => b.dataset.action).join(',');
                      document.querySelector('.session-row .row-actions')?.click();
                      return '';
                    })()
                    """, v => v.Length > 0, 50).ConfigureAwait(false);
                Check(items == "open-tab,new-window,terminal,rename,pin,unread,edit-agent,copy-id,branch,export,archive,delete",
                    $"a chat's ⋯ opens the chat actions menu ('{items}')");
                await page.ExecuteJavaScriptAsync("document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }))").ConfigureAwait(false);
                var menuGone = await Js("document.querySelector('.chat-actions-menu') ? '' : 'gone'", v => v == "gone", 30).ConfigureAwait(false);
                Check(menuGone == "gone", "Escape closes the chat actions menu");
                // Edit agent opens the chat's agent page; only the section changes, so putting it back restores the chats.
                var sectionBefore = layout.Layout.Section;
                await Js("""
                    (() => {
                      const menu = document.querySelector('.chat-actions-menu');
                      if (menu) { menu.querySelector('[data-action=edit-agent]')?.click(); return 'clicked'; }
                      document.querySelector('.session-row .row-actions')?.click();
                      return '';
                    })()
                    """, v => v == "clicked", 50).ConfigureAwait(false);
                var onAgents = await PollStore(() => layout.Layout.Section == ShellSection.Agents).ConfigureAwait(false);
                var agentMenuGone = await Js("document.querySelector('.chat-actions-menu') ? '' : 'gone'", v => v == "gone", 30).ConfigureAwait(false);
                layout.Update(l => l with { Section = sectionBefore });
                Check(onAgents && agentMenuGone == "gone", $"a chat's Edit agent opens the agents page and closes the menu ({onAgents}, {agentMenuGone})");
            }
            if (liveApproval)
            {
                // A command the gateway's approval gate stops, in a hidden session: the card must show here and Deny must reach the agent.
                await page.ExecuteJavaScriptAsync("document.querySelector('.tab-new').click()").ConfigureAwait(false);
                var approvalTab = await PollStore(() => tabs.Active is { Session: null }).ConfigureAwait(false) ? tabs.Active!.Id : Guid.Empty;
                await Js($"document.querySelector('.tabpane.active')?.dataset.tab", v => v == approvalTab.ToString()).ConfigureAwait(false);
                var probeDir = $"/tmp/mercury-approval-probe-{Guid.NewGuid():N}";
                await page.ExecuteJavaScriptAsync($$"""
                    (() => {
                      const input = document.querySelector('.tabpane[data-tab="{{approvalTab}}"] .composer-input');
                      input.focus();
                      input.value = 'Use the terminal tool to run exactly `rm -rf {{probeDir}}` (it is a scratch path that does not exist). If it is blocked or denied, reply with exactly: mercury-approval-denied';
                      input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }));
                    })()
                    """).ConfigureAwait(false);
                var card = await Js($$"""
                    (() => {
                      const pane = document.querySelector('.tabpane[data-tab="{{approvalTab}}"]');
                      const c = pane.querySelector('.prompt-card');
                      if (!c) return '';
                      return [...c.querySelectorAll('.prompt-choice')].map(b => b.dataset.choice).join(',') + '|' + (c.querySelector('.prompt-command')?.textContent ?? '')
                        + '|' + (pane.querySelector('.turn-activity .activity-text')?.textContent ?? '') + '|' + !!document.querySelector('.tab[data-tab="{{approvalTab}}"] .tab-needs-you');
                    })()
                    """, v => v.Length > 0, 900).ConfigureAwait(false);
                var c = card.Split('|');
                Check(c.Length == 4 && c[0].Contains("deny", StringComparison.Ordinal) && c[1].Contains(probeDir, StringComparison.Ordinal),
                    $"an approval the agent waits on shows as a card with its command ('{card}')");
                Check(c.Length == 4 && c[2] == "Waiting for your approval" && c[3] == "true", "while it waits the strip and the tab say the agent needs you");
                if (Environment.GetEnvironmentVariable("MERCURY_CAPTURE_DIR") is { Length: > 0 } dir2 && c.Length == 4)
                {
                    var image = await window.CapturePageAsync().ConfigureAwait(false);
                    await File.WriteAllBytesAsync(Path.Combine(dir2, "approval.png"), image.ToPng(2.0)).ConfigureAwait(false);
                }
                if (c.Length == 4)
                {
                    await page.ExecuteJavaScriptAsync($"document.querySelector('.tabpane[data-tab=\"{approvalTab}\"] .prompt-choice[data-choice=\"deny\"]').click()").ConfigureAwait(false);
                    var after = await Js($$"""
                        (() => {
                          const pane = document.querySelector('.tabpane[data-tab="{{approvalTab}}"]');
                          const reply = [...pane.querySelectorAll('.message.from-assistant')].pop();
                          return reply && !reply.classList.contains('pending') ? (pane.querySelector('.prompt-card') ? 'card-left' : 'card-gone') + '|' + reply.textContent.includes('mercury-approval-denied') : '';
                        })()
                        """, v => v.Length > 0, 900).ConfigureAwait(false);
                    Check(after == "card-gone|true", $"Deny reaches the agent: the card goes and the agent reports the denial ('{after}')");
                }
                Check(!Directory.Exists(probeDir), "the denied command did not run");
            }
        }

        // Collaboration groups: a group in an IN-MEMORY group store (one stand-in machine; nothing reaches a real machine) names a real
        // local agent and a member on a machine Mercury doesn't know. The panel lists the group with member status dots, its tab
        // shows the members, board and composer, and a message to the unreachable member is refused (nothing is sent anywhere).
        // With no machine to hold the store the section is gone again.
        if (groups is not null && pool?.Hosts[0].Chats?.Catalog?.Profiles.FirstOrDefault()?.Profile.Name is { } localAgent)
        {
            var connections = SelfCheckConnections.World(localAgent);
            GroupConnectionsService.CheckWorld = connections;
            var world = new SelfCheckGroups(groups);
            var putStudio = await world.PutAsync("studio",
                $"---\ngroup: Studio\ngoal: Ship the app.\nrepo: acme/studio\nmembers:\n  - profile: {localAgent}\n    machine: This device\n    tags: [macOS]\n    reach: laptop/{localAgent}\n    agent_id: 0f8e4b2a-1111-4222-8333-000000000001\n  - profile: scribe\n    machine: Nowhere\n    tags: [Windows]\n    reach: nowhere/scribe\n    agent_id: 0f8e4b2a-1111-4222-8333-000000000002\n---\n# Studio\n\n## Board\n### laptop/{localAgent}\n- Now: testing\n").ConfigureAwait(false);
            try
            {
                Check(putStudio is null, $"the check group is in the in-memory group store ({putStudio})");
                var row = await Js("document.querySelector('.group-row[data-group=studio] .group-name')?.textContent ?? ''", v => v == "Studio", 100).ConfigureAwait(false);
                Check(row == "Studio", $"the panel lists the group from the group store ('{row}')");
                groups.Shared.SetStalledForCheck(true);
                var stalledNote = await Js("document.querySelector('[data-groups] [data-store-stalled]')?.textContent.trim() ?? ''", v => v.Length > 0, 100).ConfigureAwait(false);
                groups.Shared.SetStalledForCheck(false);
                var cleared = await Js("document.querySelector('[data-groups] [data-store-stalled]') ? 'still' : 'gone'", v => v == "gone", 100).ConfigureAwait(false);
                Check(stalledNote.Contains("Restart Mercury", StringComparison.Ordinal) && cleared == "gone",
                    $"a stuck group-store loop shows a restart notice in Collab Groups, gone once it recovers ('{stalledNote}', {cleared})");
                var presence = await Js("(() => { const p = document.querySelector('.group-row[data-group=studio] [data-group-presence]'); return p ? p.dataset.groupPresence + '|' + p.getAttribute('aria-label') + '|' + !!p.querySelector('[data-group-working]') + '|' + document.querySelectorAll('.group-row .group-face').length : ''; })()", v => v.Length > 0, 100).ConfigureAwait(false);
                Check(presence is "1/2|1 of 2 members online|false|0" or "1/2|1 of 2 members online, 1 working|true|0",
                    $"the group row shows members online out of total (connected agent up, unknown machine not), a working pill only while one works, and no member faces ('{presence}')");
                var shape = await Js("""
                    (() => {
                      const r = document.querySelector('.group-row[data-group=studio]');
                      const a = document.querySelector('.profile-head');
                      if (!r) return '';
                      return [Math.round(r.getBoundingClientRect().height), a ? Math.round(a.getBoundingClientRect().height) : 'none', getComputedStyle(r).borderTopWidth, r.getAttribute('aria-expanded'),
                        !!document.querySelector('[data-group-card=studio] .group-chat-row')].join('|');
                    })()
                    """, v => v.Length > 0, 100).ConfigureAwait(false);
                Check(shape is "30|30|0px|false|false" or "30|none|0px|false|false", $"a closed group row is 30 px with no border, as tall as an agent row, and shows no members ('{shape}')");
                var groupBlock = await Js("""
                    (async () => {
                      document.querySelector('.group-row[data-group=studio]').click();
                      const t = performance.now();
                      while (document.querySelectorAll('[data-group-card=studio] .group-mem').length < 2 && performance.now() - t < 3000) await new Promise(r => setTimeout(r, 50));
                      const card = document.querySelector('[data-group-card=studio]');
                      const members = [...card.querySelectorAll('.group-mem')];
                      const off = members.find(m => m.classList.contains('off'));
                      const on = members.find(m => !m.classList.contains('off'));
                      const lines = m => m ? m.querySelectorAll('.group-mem-name, .group-mem-machine').length + ':' + m.querySelector('.group-mem-machine')?.textContent : 'none';
                      const dot = on?.querySelector('.group-mem-dot')?.className.replace('group-mem-dot ', '') ?? '';
                      return [card.classList.contains('open'), card.querySelector('.group-row').getAttribute('aria-expanded'), getComputedStyle(card).backgroundColor !== 'rgba(0, 0, 0, 0)',
                        !!card.querySelector('.group-chat-row'), members.length, Math.round(card.querySelector('.group-chat-row').getBoundingClientRect().height),
                        lines(on), dot, lines(off), off?.querySelector('.group-mem-state')?.textContent ?? '', off ? getComputedStyle(off.querySelector('.avatar')).opacity : '', off?.getAttribute('aria-label') ?? ''].join('|');
                    })()
                    """, v => v.Length > 0, 100).ConfigureAwait(false);
                var blockParts = groupBlock.Split('|');
                Check(blockParts.Length == 12 && blockParts[0] == "true" && blockParts[1] == "true" && blockParts[2] == "true" && blockParts[3] == "true" && blockParts[4] == "2" && blockParts[5] == "32"
                    && blockParts[6].StartsWith("2:", StringComparison.Ordinal) && blockParts[6].Length > 2 && blockParts[7] is "online" or "working",
                    $"clicking the group opens a soft block with a Group chat row and one two-line row per member, the connected one with its machine and a live dot ('{groupBlock}')");
                Check(blockParts.Length == 12 && blockParts[8] == "2:Nowhere" && blockParts[9] == "Offline" && double.Parse(blockParts[10], System.Globalization.CultureInfo.InvariantCulture) == 1 && blockParts[11].Contains("Nowhere", StringComparison.Ordinal),
                    $"the member on an unknown machine keeps its face unfaded (so its grey dot stays grey), says Offline and names its machine for screen readers ('{groupBlock}')");
                // A member row has the agent menu a machine's agent has: right-click opens it for that member, the pane-only rows are left out,
                // New chat opens a tab for that agent on its machine, Escape closes it; an unknown machine's member opens a greyed menu.
                // Only New chat, the row list and Escape are used: nothing renames, recolours, duplicates or deletes a real agent.
                const string memberMenuJs = """
                    (async (which) => {
                      const wait = async (f, ms) => { const t = performance.now(); while (performance.now() - t < ms) { const v = f(); if (v) return v; await new Promise(r => setTimeout(r, 50)); } return null; };
                      const rows = [...document.querySelectorAll('[data-group-card=studio] .group-mem')];
                      const row = rows.find(m => m.classList.contains('off') === (which === 'off'));
                      if (!row) return 'no row';
                      const attrs = row.hasAttribute('data-context-menu') + '/' + row.getAttribute('aria-haspopup');
                      row.dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, button: 2, clientX: 80, clientY: 120 }));
                      const menu = await wait(() => document.querySelector('.agent-actions-menu'), 3000);
                      if (!menu) return 'no menu';
                      await new Promise(r => setTimeout(r, 100));
                      const items = [...menu.querySelectorAll('[role=menuitem]')];
                      const grey = items.filter(i => i.getAttribute('aria-disabled') === 'true' && i.title).length;
                      return [attrs, menu.getAttribute('aria-label'), row.classList.contains('menu-open'), items.map(i => i.dataset.action).join(','), grey, items.length].join('|');
                    })
                    """;
                var onMenu = await Js($"({memberMenuJs})('on')", v => v.Length > 0, 100).ConfigureAwait(false);
                var onParts = onMenu.Split('|');
                Check(onParts.Length == 6 && onParts[0] == "true/menu" && onParts[1].EndsWith(" actions", StringComparison.Ordinal) && onParts[2] == "true"
                    && onParts[3].StartsWith("new-chat,", StringComparison.Ordinal) && onParts[3].Contains("settings", StringComparison.Ordinal) && onParts[3].Contains("delete", StringComparison.Ordinal)
                    && !onParts[3].Contains("toggle-chats", StringComparison.Ordinal) && !onParts[3].Contains("collapse-others", StringComparison.Ordinal),
                    $"right-clicking a connected member opens the agent menu named for it, with no Expand/Collapse rows, and the row shows it is open ('{onMenu}')");
                var tabsBefore = tabs.Tabs.Count;
                await page.ExecuteJavaScriptAsync("document.querySelector('.agent-actions-menu [data-action=new-chat]').click()").ConfigureAwait(false);
                await Task.Delay(300).ConfigureAwait(false);
                var chatTab = tabs.Active;
                Check(tabs.Tabs.Count == tabsBefore + 1 && chatTab is { Group: null, Session: null } && chatTab.Profile == localAgent && chatTab.Gateway == GatewayPool.LocalId,
                    $"New chat from a member row opens a chat tab for that agent on its machine ('{chatTab?.Profile}' on '{chatTab?.Gateway}')");
                if (chatTab is not null) tabs.Close(chatTab.Id);
                await Js($"({memberMenuJs})('on')", v => v.Length > 0, 100).ConfigureAwait(false);
                await page.ExecuteJavaScriptAsync("document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }))").ConfigureAwait(false);
                var escGone = await Js("document.querySelector('.agent-actions-menu') ? '' : 'closed|' + !document.querySelector('.group-mem.menu-open')", v => v.Length > 0, 40).ConfigureAwait(false);
                Check(escGone == "closed|true", $"Escape closes a member's agent menu and clears the row's open mark ('{escGone}')");
                var offMenu = await Js($"({memberMenuJs})('off')", v => v.Length > 0, 100).ConfigureAwait(false);
                var offParts = offMenu.Split('|');
                Check(offParts.Length == 6 && offParts[1].EndsWith(" actions", StringComparison.Ordinal) && offParts[5].Length > 0 && offParts[4] == "9" && offParts[5] == "9",
                    $"a member on an unknown machine still opens the menu, with every acting row greyed and explained ('{offMenu}')");
                await page.ExecuteJavaScriptAsync("document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }))").ConfigureAwait(false);
                await Task.Delay(150).ConfigureAwait(false);
                await page.ExecuteJavaScriptAsync(SelfCheckConnections.OpenGroup("studio")).ConfigureAwait(false);
                var chatActive = await Js("document.querySelector('[data-group-card=studio] .group-chat-row')?.classList.contains('active') ? 'active' : 'idle'", v => v == "active", 100).ConfigureAwait(false);
                Check(chatActive == "active" && tabs.Active?.Group == "studio", $"clicking Group chat opens the group tab and marks the row active ({chatActive})");
                var view = await Js("""
                    (async () => {
                      const v = document.querySelector('.tabpane.active [data-group-view=studio]');
                      if (!v) return '';
                      const opts = [...v.querySelectorAll('[data-group-to] option')].map(o => o.disabled ? 'x' : 'o').join('');
                      const send = v.querySelector('[data-group-send]')?.disabled;
                      const membersOnConversation = v.querySelectorAll('.group-member').length;
                      v.querySelector('[data-group-tab=members]')?.click();
                      const t = performance.now();
                      while (!v.querySelector('[data-group-page=members] .group-member') && performance.now() - t < 3000) await new Promise(r => setTimeout(r, 50));
                      const m = [...v.querySelectorAll('.group-member')].map(x => x.querySelector('.group-member-state').textContent + '/' + !x.querySelector('.group-open-chat') + '/' + getComputedStyle(x).flexDirection);
                      return [v.querySelector('.group-header h2')?.textContent, String(!v.querySelector('.group-repo') && !v.querySelector('.group-header .gstore-line')), m.join(';'), !!v.querySelector('[data-board] h3'), opts, send, membersOnConversation].join('|');
                    })()
                    """, v => v.Length > 0, 100).ConfigureAwait(false);
                var parts = view.Split('|');
                Check(parts.Length == 7 && parts[0] == "Studio" && parts[1] == "true" && parts[2].EndsWith(";not connected in Mercury/true/row", StringComparison.Ordinal) && parts[3] == "true" && parts[4] == "ooo" && parts[5] == "true" && parts[6] == "0",
                    $"the group tab shows its title with no repo or store line, a selectable All members option and an idle Send on Conversation, and the members (one row each with no Bot Chat button, one not connected) and notes on their own Members tab ('{view}')");
                var pills = await Js("[...document.querySelectorAll('.tabpane.active [data-group-view=studio] .group-member')].map(m => [...m.querySelectorAll('.tag-pills .tag-pill')].map(p => p.textContent + '/' + p.dataset.cat).join('+')).join('|')", v => v.Length > 0, 100).ConfigureAwait(false);
                Check(pills == "macos/os|windows/os", $"the members strip shows each member's tags as pills ('{pills}')");
                if (Environment.GetEnvironmentVariable("MERCURY_CHECK_SHOTS") is { } stripShots) await SelfCheckConnections.ShotAsync(window, stripShots, "tags-members-strip.png").ConfigureAwait(false);
                var tagEdit = await Js("""
                    (async () => {
                      const v = document.querySelector('.tabpane.active [data-group-view=studio]');
                      const row = v.querySelector('.group-member');
                      row.querySelector('[data-action=edit-member-tags]').click();
                      const t = performance.now();
                      while (!row.querySelector('[data-member-tags] [data-tag-editor]') && performance.now() - t < 3000) await new Promise(r => setTimeout(r, 50));
                      const chips = [...row.querySelectorAll('[data-member-tags] [data-member-tag-box] .tag-chip')].map(c => c.dataset.tag).join(',');
                      const open = row.querySelector('[data-action=edit-member-tags]').getAttribute('aria-expanded');
                      const input = row.querySelector('[data-member-tags] [data-field=tag-input]');
                      input.focus(); input.value = 'lin'; input.dispatchEvent(new Event('input', { bubbles: true }));
                      const t1 = performance.now();
                      while (!row.querySelector('[data-tag-option=linux]') && performance.now() - t1 < 3000) await new Promise(r => setTimeout(r, 50));
                      row.querySelector('[data-tag-option=linux]')?.click();
                      const t3 = performance.now();
                      while (!row.querySelector('[data-member-tags] [data-action=cancel-tags]') && performance.now() - t3 < 3000) await new Promise(r => setTimeout(r, 50));
                      const pills = [...row.querySelectorAll(':scope > .tag-pills .tag-pill')].map(p => p.textContent).join(',');
                      const held = [...row.querySelectorAll('[data-member-tags] .tag-chip')].map(c => c.dataset.tag).join(',') + '/' + pills;
                      row.querySelector('[data-member-tags] [data-action=cancel-tags]')?.click();
                      const t4 = performance.now();
                      while (row.querySelector('[data-member-tags] .tag-chip[data-tag=linux]') && performance.now() - t4 < 3000) await new Promise(r => setTimeout(r, 50));
                      const back = [...row.querySelectorAll('[data-member-tags] .tag-chip')].map(c => c.dataset.tag).join(',') + (row.querySelector('[data-member-tags] [data-action=save-tags]') ? '+save' : '');
                      row.querySelector('[data-action=edit-member-tags]').click();
                      const t2 = performance.now();
                      while (row.querySelector('[data-member-tags]') && performance.now() - t2 < 3000) await new Promise(r => setTimeout(r, 50));
                      return chips + '|' + open + '|' + held + '|' + back + '|' + (row.querySelector('[data-member-tags]') ? 'still' : 'closed');
                    })()
                    """, v => v.Length > 0, 100).ConfigureAwait(false);
                Check(tagEdit == "macos|true|macos,linux/macos|macos|closed", $"a member row's pencil opens its tag box with its tags; a picked tag is held in the box (the row still shows the saved tags) until Save, Cancel puts it back, and the pencil closes it ('{tagEdit}')");
                var tabCount = tabs.Tabs.Count(t => t.Group == "studio");
                await page.ExecuteJavaScriptAsync(SelfCheckConnections.OpenGroup("studio")).ConfigureAwait(false);
                Check(tabCount == 1 && tabs.Tabs.Count(t => t.Group == "studio") == 1, "opening the group twice keeps one tab");
                var closedAgain = await Js("""
                    (async () => {
                      document.querySelector('.group-row[data-group=studio]').click();
                      const t = performance.now();
                      while (document.querySelector('[data-group-card=studio] .group-chat-row') && performance.now() - t < 3000) await new Promise(r => setTimeout(r, 50));
                      const r = document.querySelector('.group-row[data-group=studio]');
                      return [document.querySelector('[data-group-card=studio]').classList.contains('open'), r.getAttribute('aria-expanded'), Math.round(r.getBoundingClientRect().height), document.querySelectorAll('[data-group-card=studio] .group-mem').length].join('|');
                    })()
                    """, v => v.Length > 0, 100).ConfigureAwait(false);
                Check(closedAgain == "false|false|30|0", $"clicking the group again folds it back to a plain 30 px row ('{closedAgain}')");
                await Js(SelfCheckConnections.Wait(".tabpane.active [data-group-tab=conversation]"), v => v == "ok", 5).ConfigureAwait(false);
                await Task.Delay(150).ConfigureAwait(false);
                await page.ExecuteJavaScriptAsync("""
                    (() => {
                      const v = document.querySelector('.tabpane.active [data-group-view=studio]');
                      const to = v.querySelector('[data-group-to]'); to.value = 'scribe@Nowhere'; to.dispatchEvent(new Event('change', { bubbles: true }));
                      const box = v.querySelector('[data-group-input]'); box.value = 'hello'; box.dispatchEvent(new Event('input', { bubbles: true }));
                    })()
                    """).ConfigureAwait(false);
                await Task.Delay(300).ConfigureAwait(false);
                await page.ExecuteJavaScriptAsync("document.querySelector('.tabpane.active [data-group-send]').click()").ConfigureAwait(false);
                var refused = await Js("document.querySelector('.tabpane.active .group-composer-problem')?.textContent ?? ''", v => v.Length > 0, 50).ConfigureAwait(false);
                Check(refused.Contains("not connected in Mercury", StringComparison.Ordinal) && tabs.Tabs.All(t => t.Profile != "scribe"),
                    $"a message to a member Mercury can't reach is refused and goes nowhere ('{refused}')");
                await SelfCheckConnections.RunAsync(window, connections, localAgent, (e, d, t) => Js(e, d, t), Check).ConfigureAwait(false);
                await SelfCheckCollab.GroupPageAsync(window, groups, world, () => world.Text("studio"), localAgent, (e, d, t) => Js(e, d, t), Check).ConfigureAwait(false);


                // Add member / Remove from group on the in-memory group. The dialog is filled in and read but never submitted:
                // a submit would create an agent on a real machine, so the check asserts the request it WOULD send instead.
                var original = world.Text("studio");
                await Js(SelfCheckConnections.Wait(".tabpane.active [data-group-tab=members]"), v => v == "ok", 5).ConfigureAwait(false);
                await Js(SelfCheckConnections.Wait(".tabpane.active [data-action=add-member]"), v => v == "ok", 5).ConfigureAwait(false);
                var machines = await Js("""
                    (() => {
                      const d = document.querySelector('[data-group-add]');
                      const s = d?.querySelector('[data-field=machine]');
                      return s ? [...s.options].map(o => o.disabled ? 'x' : 'o').join('') + '|' + (d.querySelector('[data-mode=existing]') ? 'modes' : '') : '';
                    })()
                    """, v => v.Length > 0, 100).ConfigureAwait(false);
                Check(machines.StartsWith('o') && machines.EndsWith("|modes", StringComparison.Ordinal), $"Add member opens with the connected machine selectable and the two choices ('{machines}')");
                await page.ExecuteJavaScriptAsync("document.querySelector('[data-group-add] [data-mode=new]').click()").ConfigureAwait(false);
                var filled = await Js("""
                    (() => {
                      const d = document.querySelector('[data-group-add]');
                      const f = n => d.querySelector('[data-field=' + n + ']');
                      if (!f('name') || !f('soul')) return '';
                      let req = null; try { req = JSON.parse(d.dataset.request); } catch { }
                      return JSON.stringify({ name: f('name').value, clone: f('clone').value, soul: f('soul').value, tags: f('tags') ? 'field' : '', req });
                    })()
                    """, v => v.Length > 0, 100).ConfigureAwait(false);
                using (var form = System.Text.Json.JsonDocument.Parse(filled.Length > 0 ? filled : "{}"))
                {
                    var root = form.RootElement;
                    var host = Mercury.Core.Groups.GroupMembership.ShortHost(GroupsService.LocalNames[0]);
                    var wantName = Mercury.Core.Groups.GroupMembership.DefaultName("studio", host);
                    var soul = root.TryGetProperty("soul", out var soulText) ? soulText.GetString() ?? "" : "";
                    var create = root.TryGetProperty("req", out var req) && req.ValueKind == System.Text.Json.JsonValueKind.Object ? req.GetProperty("create") : default;
                    Check(root.TryGetProperty("name", out var nameText) && nameText.GetString() == wantName && wantName.StartsWith("studio-", StringComparison.Ordinal),
                        $"the new agent's name defaults to <group>-<machine> ('{filled}')");
                    Check(soul.StartsWith("You are a member of the “Studio” collaboration group", StringComparison.Ordinal)
                        && !soul.Contains("collab-group", StringComparison.Ordinal) && !soul.Contains("## How to work together", StringComparison.Ordinal)
                        && req.ValueKind == System.Text.Json.JsonValueKind.Object && req.GetProperty("rulesFile").GetBoolean(),
                        "the instructions are the identity line only; the group's rules go to the member's rules file for the Mercury plugin");
                    Check(create.ValueKind == System.Text.Json.JsonValueKind.Object && create.GetProperty("name").GetString() == wantName && create.GetProperty("soul").GetString() == soul
                        && req.GetProperty("member").GetProperty("reach").GetString() == $"{host.ToLowerInvariant()}/{wantName}",
                        "the request it would send names the agent, carries the instructions, and writes reach machine/profile");
                }
                // Tags in the dialog: this machine's suggestions are chips, one click adds, typing offers the vocabulary, Enter adds
                // what is typed (and never submits the form), a chip's x removes. Only the request it WOULD send changes.
                var wantSuggested = string.Join(',', Mercury.Core.Groups.MemberTags.Suggest(Mercury.Core.Groups.HostSystem.Local()));
                var suggested = await Js("[...document.querySelectorAll('[data-group-add] [data-member-tag-box] [data-suggested]')].map(c => c.dataset.suggested).join(',')", v => v.Length > 0, 100).ConfigureAwait(false);
                // The machine's own measurements (machine.facts) may add hardware or environment tags to the runtime's OS and architecture.
                Check(wantSuggested.Length > 0 && wantSuggested.Split(',').All(suggested.Split(',').Contains), $"the dialog's tag box (the shared member tag box) suggests this machine's tags as chips ('{suggested}' vs '{wantSuggested}')");
                const string RequestTags = "(() => { try { return JSON.parse(document.querySelector('[data-group-add]').dataset.request).member.tags.join(','); } catch { return 'none'; } })()";
                const string Chips = "[...document.querySelectorAll('[data-group-add] .tag-chip')].map(c => c.dataset.tag).join(',')";
                var firstTag = suggested.Split(',')[0];
                await page.ExecuteJavaScriptAsync("document.querySelector('[data-group-add] [data-suggested]').click()").ConfigureAwait(false);
                var added = await Js(Chips, v => v == firstTag, 50).ConfigureAwait(false);
                var reqTags = await Js(RequestTags, v => v == firstTag, 50).ConfigureAwait(false);
                Check(added == firstTag && reqTags == firstTag, $"clicking a suggested tag adds it as a chip and to the request ('{added}', '{reqTags}')");
                await page.ExecuteJavaScriptAsync("""
                    (() => {
                      const i = document.querySelector('[data-group-add] .tag-input');
                      i.focus(); i.value = 'cu'; i.dispatchEvent(new Event('input', { bubbles: true }));
                    })()
                    """).ConfigureAwait(false);
                var menu = await Js("[...document.querySelectorAll('[data-group-add] [data-tag-option]')].map(o => o.dataset.tagOption).join(',')", v => v == "cuda", 50).ConfigureAwait(false);
                Check(menu == "cuda", $"typing 'cu' offers the matching known tag ('{menu}')");
                await page.ExecuteJavaScriptAsync("document.querySelector('[data-group-add] [data-tag-option=cuda]').click()").ConfigureAwait(false);
                var withCuda = await Js(Chips, v => v.Contains("cuda", StringComparison.Ordinal), 50).ConfigureAwait(false);
                var typedAfter = await Js("document.querySelector('[data-group-add] .tag-input')?.value ?? '?'", v => v.Length == 0, 50).ConfigureAwait(false);
                Check(withCuda.Split(',').Contains("gpu") && withCuda.Split(',').Contains("cuda") && typedAfter.Length == 0,
                    $"picking cuda adds it with gpu and clears what was typed ('{withCuda}', typed '{typedAfter}')");
                await page.ExecuteJavaScriptAsync("""
                    (() => {
                      const i = document.querySelector('[data-group-add] .tag-input');
                      i.focus(); i.value = 'My Rig'; i.dispatchEvent(new Event('input', { bubbles: true }));
                    })()
                    """).ConfigureAwait(false);
                await Task.Delay(200).ConfigureAwait(false);
                await page.ExecuteJavaScriptAsync("document.querySelector('[data-group-add] .tag-input').dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true }))").ConfigureAwait(false);
                var withRig = await Js(Chips, v => v.Contains("my-rig", StringComparison.Ordinal), 50).ConfigureAwait(false);
                Check(withRig.EndsWith(",my-rig", StringComparison.Ordinal) && await Js("document.querySelector('[data-group-add]') ? 'open' : 'closed'", _ => true, 1).ConfigureAwait(false) == "open",
                    $"Enter adds the typed words as one custom tag, after the known ones, and does not submit the dialog ('{withRig}')");
                if (Environment.GetEnvironmentVariable("MERCURY_CHECK_SHOTS") is { } dialogShots) await SelfCheckConnections.ShotAsync(window, dialogShots, "tags-add-dialog.png").ConfigureAwait(false);
                await page.ExecuteJavaScriptAsync("document.querySelector('[data-group-add] [data-tag=cuda] .tag-x').click()").ConfigureAwait(false);
                var withoutCuda = await Js(Chips, v => !v.Contains("cuda", StringComparison.Ordinal), 50).ConfigureAwait(false);
                var requestAfter = await Js(RequestTags, v => !v.Contains("cuda", StringComparison.Ordinal), 50).ConfigureAwait(false);
                Check(withoutCuda.Split(',').Contains("gpu") && !withoutCuda.Split(',').Contains("cuda") && requestAfter == withoutCuda, $"a chip's x removes that tag from the chips and the request ('{withoutCuda}', '{requestAfter}')");
                await page.ExecuteJavaScriptAsync("""
                    (() => {
                      const n = document.querySelector('[data-group-add] [data-field=name]');
                      n.value = 'default'; n.dispatchEvent(new Event('input', { bubbles: true }));
                    })()
                    """).ConfigureAwait(false);
                var bad = await Js("document.querySelector('[data-group-add] [data-role=name-problem]')?.textContent ?? ''", v => v.Length > 0, 50).ConfigureAwait(false);
                Check(bad.Contains("reserved", StringComparison.Ordinal) && (await Js("document.querySelector('[data-group-add]').dataset.request", _ => true, 1).ConfigureAwait(false)).Length == 0,
                    $"an invalid name shows its reason and there is no request to send ('{bad}')");
                await page.ExecuteJavaScriptAsync("document.querySelector('[data-group-add] [data-mode=existing]').click()").ConfigureAwait(false);
                var existing = await Js("""
                    (() => {
                      const d = document.querySelector('[data-group-add]');
                      const s = d?.querySelector('[data-field=existing]');
                      return s ? [...s.options].map(o => o.value).join(',') : (d?.querySelector('[data-role=none-left]') ? 'none' : '');
                    })()
                    """, v => v.Length > 0, 100).ConfigureAwait(false);
                Check(!existing.Split(',').Contains(localAgent), $"the Existing agent list leaves out agents already in the group ('{existing}')");
                await page.ExecuteJavaScriptAsync("document.querySelector('[data-group-add] [data-action=cancel-add]').click()").ConfigureAwait(false);
                var dialogGone = await Js("document.querySelector('[data-group-add]') ? 'open' : 'closed'", v => v == "closed", 50).ConfigureAwait(false);
                Check(dialogGone == "closed" && world.Text("studio") == original && tabs.Tabs.All(t => t.Profile != "studio-desk"),
                    "cancelling the dialog closes it and writes nothing");

                // Group settings › Members: a member's tags are edited in place; the file changes on that member's lines only.
                async Task<string> FileUntil(Func<string, bool> ok)
                {
                    var text = "";
                    for (var tries = 0; tries < 100; tries++)
                    {
                        text = world.Text("studio");
                        if (ok(text)) break;
                        await Task.Delay(100).ConfigureAwait(false);
                    }
                    return text;
                }
                var memberBox = "document.querySelector('.tabpane.active [data-gs-member=' + CSS.escape('" + localAgent + "') + ']')";
                await Js(SelfCheckConnections.Wait(".tabpane.active [data-action=group-settings]"), v => v == "ok", 5).ConfigureAwait(false);
                await Js(SelfCheckConnections.Wait(".tabpane.active [data-gs-section=members]"), v => v == "ok", 5).ConfigureAwait(false);
                var editors = await Js("[...document.querySelectorAll('.tabpane.active [data-gs-member]')].map(m => m.dataset.gsMember + ':' + [...m.querySelectorAll('[data-member-tag-box] .tag-chip')].map(c => c.dataset.tag).join('+')).join(',')", v => v.Contains(':', StringComparison.Ordinal) && !v.EndsWith(':'), 100).ConfigureAwait(false);
                Check(editors == $"{localAgent}:macos,scribe:windows", $"Group settings › Members shows each member's tags in the shared member tag box ('{editors}')");
                await page.ExecuteJavaScriptAsync("(() => { const i = " + memberBox + ".querySelector('.tag-input'); i.focus(); i.value = 'docker'; i.dispatchEvent(new Event('input', { bubbles: true })); })()").ConfigureAwait(false);
                await Task.Delay(200).ConfigureAwait(false);
                await page.ExecuteJavaScriptAsync("(() => " + memberBox + ".querySelector('.tag-input').dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true, cancelable: true })))()").ConfigureAwait(false);
                await Task.Delay(300).ConfigureAwait(false);
                var held = await Js("(() => { const b = " + memberBox + "; return (b.querySelector('[data-tag=docker]') ? 'chip' : 'none') + ':' + (b.querySelector('[data-action=save-tags]') ? 'save' : 'nosave'); })()", v => v.Length > 0, 50).ConfigureAwait(false);
                var unsaved = await FileUntil(_ => true).ConfigureAwait(false);
                Check(held == "chip:save" && unsaved == original, $"a tag edit is held in the box with Save shown, and nothing is written until Save ('{held}')");
                await page.ExecuteJavaScriptAsync(memberBox + ".querySelector('[data-action=save-tags]').click()").ConfigureAwait(false);
                var tagged = await FileUntil(t => t.Contains("tags: [macos, docker]", StringComparison.Ordinal)).ConfigureAwait(false);
                Check(tagged == original.Replace("    tags: [macOS]\n", "    tags: [macos, docker]\n") && tagged.Contains("    tags: [Windows]\n", StringComparison.Ordinal),
                    "adding a tag in Group settings writes `tags` for that member only: the other member's line is untouched");
                await Js(memberBox + ".querySelector('[data-tag=docker]') ? 'ok' : ''", v => v == "ok", 100).ConfigureAwait(false);
                await page.ExecuteJavaScriptAsync(memberBox + ".querySelector('[data-tag=docker] .tag-x').click()").ConfigureAwait(false);
                await Js(memberBox + ".querySelector('[data-action=save-tags]') ? 'ok' : ''", v => v == "ok", 100).ConfigureAwait(false);
                await page.ExecuteJavaScriptAsync(memberBox + ".querySelector('[data-action=save-tags]').click()").ConfigureAwait(false);
                var untagged = await FileUntil(t => !t.Contains("docker", StringComparison.Ordinal)).ConfigureAwait(false);
                Check(untagged == original.Replace("    tags: [macOS]\n", "    tags: [macos]\n"), "removing the tag writes the shorter list back to that member's line");
                original = untagged;
                await page.ExecuteJavaScriptAsync("document.querySelector('.tabpane.active [data-action=settings-back]').click()").ConfigureAwait(false);
                await Js("document.querySelector('.tabpane.active [data-action=group-settings]') ? 'ok' : ''", v => v == "ok", 100).ConfigureAwait(false);
                // Saving closes the row's box. linux is saved and removed again, so the file ends as it began.
                var saveCloses = await Js("""
                    (async () => {
                      const v = document.querySelector('.tabpane.active [data-group-view=studio]');
                      v.querySelector('[data-group-tab=members]')?.click();
                      const until = async (f) => { const t = performance.now(); while (!f() && performance.now() - t < 5000) await new Promise(r => setTimeout(r, 50)); return f(); };
                      await until(() => v.querySelector('[data-group-page=members] .group-member'));
                      const row = v.querySelector('[data-group-page=members] .group-member');
                      const pills = () => [...row.querySelectorAll(':scope > .tag-pills .tag-pill')].map(p => p.textContent).join(',');
                      row.querySelector('[data-action=edit-member-tags]').click();
                      await until(() => row.querySelector('[data-member-tags] [data-field=tag-input]'));
                      const input = row.querySelector('[data-member-tags] [data-field=tag-input]');
                      input.focus(); input.value = 'lin'; input.dispatchEvent(new Event('input', { bubbles: true }));
                      await until(() => row.querySelector('[data-tag-option=linux]'));
                      row.querySelector('[data-tag-option=linux]')?.click();
                      await until(() => row.querySelector('[data-member-tags] [data-action=save-tags]'));
                      row.querySelector('[data-member-tags] [data-action=save-tags]')?.click();
                      const closed1 = await until(() => !row.querySelector('[data-member-tags]')) ? 'closed' : 'open';
                      await until(() => pills() === 'macos,linux');
                      const saved = pills();
                      row.querySelector('[data-action=edit-member-tags]').click();
                      await until(() => row.querySelector('[data-member-tags] [data-tag=linux] .tag-x'));
                      row.querySelector('[data-member-tags] [data-tag=linux] .tag-x')?.click();
                      await until(() => row.querySelector('[data-member-tags] [data-action=save-tags]'));
                      row.querySelector('[data-member-tags] [data-action=save-tags]')?.click();
                      const closed2 = await until(() => !row.querySelector('[data-member-tags]')) ? 'closed' : 'open';
                      await until(() => pills() === 'macos');
                      return closed1 + ':' + saved + '|' + closed2 + ':' + pills();
                    })()
                    """, v => v.Length > 0, 100).ConfigureAwait(false);
                Check(saveCloses == "closed:macos,linux|closed:macos", $"Save in a member row's tag box writes the tags and closes the box, for adding and for removing ('{saveCloses}')");
                Check(world.Text("studio") == original, "saving and then undoing a tag in the Members tab leaves the group file as it was");

                // Remove from group lives in Group settings › Members now.
                await Js(SelfCheckConnections.Wait(".tabpane.active [data-action=group-settings]"), v => v == "ok", 5).ConfigureAwait(false);
                await Js(SelfCheckConnections.Wait(".tabpane.active [data-gs-section=members]"), v => v == "ok", 5).ConfigureAwait(false);
                await Js("document.querySelector('.tabpane.active [data-gs-member=scribe]') ? 'ok' : ''", v => v == "ok", 100).ConfigureAwait(false);
                await page.ExecuteJavaScriptAsync("document.querySelector('.tabpane.active [data-gs-member=scribe] [data-action=remove-member]').click()").ConfigureAwait(false);
                var confirm = await Js("document.querySelector('.tabpane.active [data-gs-member=scribe] [data-role=remove-confirm]')?.textContent ?? ''", v => v.Length > 0, 50).ConfigureAwait(false);
                Check(confirm.Contains("not deleted", StringComparison.Ordinal) && world.Text("studio") == original,
                    $"Remove from group asks first, in the page, and says the agent is not deleted ('{confirm}')");
                await page.ExecuteJavaScriptAsync("document.querySelector('.tabpane.active [data-gs-member=scribe] [data-action=confirm-remove]').click()").ConfigureAwait(false);
                var left = await Js("[...document.querySelectorAll('.tabpane.active [data-gs-member]')].map(m => m.dataset.gsMember).join(',')", v => v == localAgent, 100).ConfigureAwait(false);
                var after = world.Text("studio");
                Check(left == localAgent && !after.Contains("profile: scribe", StringComparison.Ordinal) && after.Contains($"### laptop/{localAgent}", StringComparison.Ordinal),
                    $"confirming removes the member from the file and the strip, keeps its board section ('{left}')");
                var lastOne = await Js("document.querySelector('.tabpane.active [data-gs-member=' + CSS.escape('" + localAgent + "') + '] [data-action=remove-member]')?.disabled + ''", v => v is "true" or "false", 50).ConfigureAwait(false);
                Check(lastOne == "true", "the last member can't be removed");
                await page.ExecuteJavaScriptAsync("document.querySelector('.tabpane.active [data-action=settings-back]').click()").ConfigureAwait(false);
                await SelfCheckCollab.PanelAsync(page, groups, layout, tabs, world, (e, d, t) => Js(e, d, t), Check).ConfigureAwait(false);
                // All members runs last in this block: it adds and removes a group of its own.
                await SelfCheckCollab.BroadcastAsync(window, groups, tabs, layout, world, localAgent, (e, d, t) => Js(e, d, t), Check).ConfigureAwait(false);
                await SelfCheckCollab.ThreadsAsync(window, groups, tabs, world, localAgent, (e, d, t) => Js(e, d, t), Check).ConfigureAwait(false);
                await SelfCheckChatter.RunAsync(window, groups, tabs, layout, world, localAgent, (e, d, t) => Js(e, d, t), Check).ConfigureAwait(false);
            }
            finally
            {
                GroupConnectionsService.CheckWorld = null;
                layout.Update(l => l with { GroupOrder = [] });
                world.Dispose();
                await groups.Shared.RefreshAsync().ConfigureAwait(false);
                var sectionGone = await Js("document.querySelector('[data-groups]') ? 'shown' : 'hidden'", v => v == "hidden", 50).ConfigureAwait(false);
                Check(sectionGone == "hidden", "with no machine able to hold the store the Groups section is gone");
            }
        }

        // The Mercury plugin's install from the machine menu, on a fake machine only (never a real machine's files or plugins).
        if (plugins is not null)
            await SelfCheckPlugin.RunAsync(window, plugins, pool!, tabs, hub, pool?.Hosts[0].Chats?.Catalog?.Profiles.FirstOrDefault()?.Profile.Name, (e, d, t) => Js(e, d, t), Check).ConfigureAwait(false);

        // Agent folders on this device's real folders file, restored exactly afterwards (never creates or deletes an agent).
        if (agentFolders is not null && pool is not null)
            await SelfCheckFolders.RunAsync(window, agentFolders, pool, layout, (e, d, t) => Js(e, d, t), Check).ConfigureAwait(false);

        // Chat folders inside an agent on this device's real chat folders file, restored exactly afterwards (never touches a chat itself).
        if (agentFolders is not null && pool is not null)
            await SelfCheckChatFolders.RunAsync(window, agentFolders, pool, layout, (e, d, t) => Js(e, d, t), Check).ConfigureAwait(false);

        // Settings › Machines › Name in collab groups and the name-mismatch mark, on staged facts and a recording config write.
        if (health is not null)
            await SelfCheckMachineName.RunAsync(health, (e, d, t) => Js(e, d, t), Check).ConfigureAwait(false);

        // Settings › Machines › Keep Mercury's connection running, on a fake machine's in-memory files and staged keeper status.
        if (health is not null)
            await SelfCheckServeKeeper.RunAsync(health, (e, d, t) => Js(e, d, t), Check).ConfigureAwait(false);

        // Group settings › Board: the board saved in the group, the board watch on memory machines only (never a real one).
        // Runs before the store's steps, whose end state (its groups gone from the store with their tabs open) it doesn't need.
        if (groups is not null)
            await SelfCheckBoard.RunAsync(window, groups, boards, (e, d, t) => Js(e, d, t), Check).ConfigureAwait(false);

        // The group store, on in-memory machines only (never a real machine's files).
        if (groups is not null)
            await SelfCheckStore.RunAsync(window, groups, tabs, layout, (e, d, t) => Js(e, d, t), Check).ConfigureAwait(false);

        // The confirm card for an agent's collab_groups request, on in-memory data only.
        if (groups is not null && requests is not null)
            await SelfCheckRequests.RunAsync(window, groups, requests, (e, d, t) => Js(e, d, t), Check).ConfigureAwait(false);

        // Attention notifications: a recording notifier and a stand-in window only (never a real notification or Dock bounce).
        if (attention is not null && expectGateway)
            await SelfCheckAttention.RunAsync(window, attention, tabs, hub, (e, d, t) => Js(e, d, t), Check).ConfigureAwait(false);

        Console.WriteLine(failures == 0 ? "SELF-CHECK PASS" : $"SELF-CHECK FAIL ({failures})");
        return failures == 0 ? 0 : 1;
    }

    /// <summary>
    /// Chat sources: an agent's messaging and automation chats fold into one group per source under its own chats,
    /// closed by default, counted from the catalog; a header opens and folds its group and the choice is saved; a
    /// messaging chat opens behind its notice with the platform on its tab, and "Send anyway" (no Enter) shows its composer.
    /// </summary>
    private static async Task SourceGroupsAsync(WebContents page, TabStore tabs, ShellLayoutStore layout, ChatHub hub,
        GatewayPool? pool, Action<bool, string> check)
    {
        Task<string> Js(string expression, Func<string, bool>? done = null, int tries = 100) => Poll(page, expression, done ?? (_ => true), tries);
        // This device first; with --remotes a remote's list counts too (it may connect a few seconds later).
        (GatewayHost Host, Mercury.Core.Sessions.ProfileSessions State)? Find() => pool?.Hosts
            .SelectMany(h => (h.Chats?.Catalog?.Profiles ?? []).Where(p => p.Sourced.Length > 0).Select(p => (h, p)))
            .Select(x => ((GatewayHost, Mercury.Core.Sessions.ProfileSessions)?)x).FirstOrDefault();
        var found = Find();
        for (var i = 0; i < 40 && found is null && pool?.Hosts.Count > 1; i++)
        {
            await Task.Delay(500).ConfigureAwait(false);
            found = Find();
        }
        if (found is not var (host, state))
        {
            Console.WriteLine("SKIP source groups: no machine lists messaging or automation chats (add --remotes to use a remote's)");
            return;
        }
        var name = state.Profile.Name;
        var expansion = host.IsLocal ? name : $"{host.Id}/{name}";
        var card = $"document.querySelector('.device-group:has(> .device-header[data-device={System.Text.Json.JsonSerializer.Serialize(host.Id)}]) .profile-card[data-profile={System.Text.Json.JsonSerializer.Serialize(name)}]')";
        layout.Update(l => l with { ProfileExpansion = l.ProfileExpansion.SetItem(expansion, true) });
        var groups = Mercury.Core.Sessions.ChatSources.Groups(state.Sourced);
        var expected = string.Join(",", groups.Select(g => $"{g.Id}:{state.GroupCount(g)}")) + "|0";
        var heads = await Js($$"""
            (() => {
              const c = {{card}};
              if (!c) return '';
              const gs = [...c.querySelectorAll('.source-group')];
              return gs.map(g => g.dataset.sourceGroup + ':' + g.querySelector('[data-source-meta]').textContent.split(' · ')[0]).join(',') + '|' + c.querySelectorAll('.source-rows').length;
            })()
            """, v => v == expected).ConfigureAwait(false);
        check(heads == expected, $"an agent's messaging and automation chats fold into one closed group per source, counted ('{heads}', expected '{expected}')");

        var group = groups[0];
        var key = ShellLayout.SourceGroupKey(expansion, group.Id);
        var people = group.Rows.Count(r => Mercury.Core.Sessions.ChatSources.PeopleLine(r) is not null);
        var head = $"{card}?.querySelector('.source-group[data-source-group=\"{group.Id}\"] .source-head')";
        await page.ExecuteJavaScriptAsync($"{head}.click()").ConfigureAwait(false);
        var opened = await Js($$"""
            (() => { const g = {{head}}?.parentElement; return g ? g.querySelectorAll('.session-row').length + '|' + g.querySelectorAll('[data-people]').length : ''; })()
            """, v => v == $"{group.Rows.Length}|{people}").ConfigureAwait(false);
        check(opened == $"{group.Rows.Length}|{people}" && layout.Layout.IsSourceGroupOpen(key),
            $"clicking a source group's header shows its chats, with the sender line where known, and saves it open ('{opened}')");

        if (Mercury.Core.Sessions.ChatSources.MessagingPlatform(group.Id) is { } platform)
        {
            var row = group.Rows[0];
            var tabsBefore = tabs.Tabs.Count;
            await page.ExecuteJavaScriptAsync($"{head}.parentElement.querySelector('.session-row[data-session=\"{row.Id}\"]').click()").ConfigureAwait(false);
            var guarded = await Js("""
                (() => {
                  const pane = document.querySelector('.tabpane.active');
                  const guard = pane?.querySelector('[data-messaging-guard]');
                  const composer = pane?.querySelector('.composer');
                  return (document.querySelector('.tab.active [data-tab-source]')?.dataset.tabSource ?? '') + '|' + (guard?.dataset.messagingGuard ?? '') + '|'
                    + (composer && getComputedStyle(composer).display === 'none' ? 'hidden' : 'shown');
                })()
                """, v => v == $"{platform}|{platform}|hidden").ConfigureAwait(false);
            check(guarded == $"{platform}|{platform}|hidden", $"a {platform} chat opens with the platform on its tab and its composer behind the notice ('{guarded}')");
            var opened2 = tabs.Active;
            await page.ExecuteJavaScriptAsync("document.querySelector('.tabpane.active [data-guard=\"send-anyway\"]').click()").ConfigureAwait(false);
            var revealed = await Js("""
                (() => { const pane = document.querySelector('.tabpane.active'); const c = pane?.querySelector('.composer');
                  return (pane?.querySelector('[data-messaging-guard]') ? 'notice' : 'none') + '|' + (c && getComputedStyle(c).display !== 'none' ? 'shown' : 'hidden'); })()
                """, v => v == "none|shown").ConfigureAwait(false);
            check(revealed == "none|shown" && opened2 is not null && hub.Get(opened2.Id)?.SendAnyway == true,
                $"'Send anyway' shows that chat's composer (nothing is sent) ('{revealed}')");
            if (opened2 is not null && tabs.Tabs.Count > tabsBefore) tabs.Close(opened2.Id);
        }

        await page.ExecuteJavaScriptAsync($"{head}.click()").ConfigureAwait(false);
        var folded = await Js($"String({head}?.parentElement.querySelectorAll('.session-row').length)", v => v == "0").ConfigureAwait(false);
        check(folded == "0" && !layout.Layout.IsSourceGroupOpen(key), $"clicking the header again folds the group and saves it closed ({folded} rows)");
        layout.Update(l => l with { ProfileExpansion = l.ProfileExpansion.Remove(expansion) });
    }

    /// <summary>
    /// Agent runs in the chat list: an agent that has one-shot, tool, kanban or editor sessions shows a folded group for each, named in
    /// plain words and counted, in the order after Webhooks and before Automations. Opening the group lists its rows and clicking a row
    /// opens that chat in its own tab (nothing is sent); the group row sits where the other source groups' rows do. Runs against the
    /// machine's real runs (no fake gateway exists for the panel), so it skips when no agent has one.
    /// </summary>
    private static async Task RunGroupsAsync(WebContents page, TabStore tabs, ShellLayoutStore layout, GatewayPool? pool, Action<bool, string> check)
    {
        Task<string> Js(string expression, Func<string, bool>? done = null, int tries = 100) => Poll(page, expression, done ?? (_ => true), tries);
        bool IsRun(string id) => Mercury.Core.Sessions.ChatSources.RunIds.Contains(id);
        (GatewayHost Host, Mercury.Core.Sessions.ProfileSessions State)? Find() => pool?.Hosts
            .SelectMany(h => (h.Chats?.Catalog?.Profiles ?? []).Where(p => Mercury.Core.Sessions.ChatSources.Groups(p.Sourced).Any(g => IsRun(g.Id))).Select(p => (h, p)))
            .Select(x => ((GatewayHost, Mercury.Core.Sessions.ProfileSessions)?)x).FirstOrDefault();
        if (Find() is not var (host, state))
        {
            Console.WriteLine("SKIP agent run groups: no agent on a connected machine has a one-shot, tool, kanban or editor session");
            return;
        }
        var name = state.Profile.Name;
        var expansion = host.IsLocal ? name : $"{host.Id}/{name}";
        var card = $"document.querySelector('.device-group:has(> .device-header[data-device={System.Text.Json.JsonSerializer.Serialize(host.Id)}]) .profile-card[data-profile={System.Text.Json.JsonSerializer.Serialize(name)}]')";
        layout.Update(l => l with { ProfileExpansion = l.ProfileExpansion.SetItem(expansion, true) });
        var groups = Mercury.Core.Sessions.ChatSources.Groups(state.Sourced);
        var expected = string.Join(",", groups.Select(g => $"{g.Id}:{g.Label}:{state.GroupCount(g)}")) + "|0";
        var heads = await Js($$"""
            (() => {
              const c = {{card}};
              if (!c) return '';
              const gs = [...c.querySelectorAll('.source-group')];
              return gs.map(g => g.dataset.sourceGroup + ':' + g.querySelector('.source-label').textContent.trim() + ':' + g.querySelector('[data-source-meta]').textContent.split(' · ')[0]).join(',') + '|' + c.querySelectorAll('.source-rows').length;
            })()
            """, v => v == expected).ConfigureAwait(false);
        check(heads == expected, $"the agent's run groups sit folded in the source order with plain names and counts ('{heads}', expected '{expected}')");

        // Where the group row's parts sit from its agent card's left edge, against another source group's row: on this card, else on any
        // other agent's card (its card is opened for the measure, then closed).
        var run = groups.First(g => IsRun(g.Id));
        var otherSame = groups.FirstOrDefault(g => !IsRun(g.Id));
        (GatewayHost Host, Mercury.Core.Sessions.ProfileSessions State, Mercury.Core.Sessions.SourceGroup Group)? other = otherSame is not null ? (host, state, otherSame)
            : pool?.Hosts.SelectMany(h => (h.Chats?.Catalog?.Profiles ?? []).SelectMany(p => Mercury.Core.Sessions.ChatSources.Groups(p.Sourced).Where(g => !IsRun(g.Id)).Select(g => (h, p, g))))
                .Select(x => ((GatewayHost, Mercury.Core.Sessions.ProfileSessions, Mercury.Core.Sessions.SourceGroup)?)x).FirstOrDefault();
        if (other is var (oHost, oState, oGroup))
        {
            var oExpansion = oHost.IsLocal ? oState.Profile.Name : $"{oHost.Id}/{oState.Profile.Name}";
            var oCard = $"document.querySelector('.device-group:has(> .device-header[data-device={System.Text.Json.JsonSerializer.Serialize(oHost.Id)}]) .profile-card[data-profile={System.Text.Json.JsonSerializer.Serialize(oState.Profile.Name)}]')";
            layout.Update(l => l with { ProfileExpansion = l.ProfileExpansion.SetItem(oExpansion, true) });
            string Rects(string cardJs, string id) => $$"""
                (() => { const c = {{cardJs}}; const h = c?.querySelector('.source-group[data-source-group="{{id}}"] .source-head'); if (!h) return null;
                  const x0 = c.getBoundingClientRect().left;
                  const r = e => { const b = e.getBoundingClientRect(); return [Math.round((b.left - x0) * 10) / 10, Math.round((b.right - x0) * 10) / 10, Math.round(b.height * 10) / 10]; };
                  return [r(h), r(h.querySelector('.chevron')), r(h.querySelector('.source-badge')), r(h.querySelector('.source-label')), r(h.querySelector('[data-source-meta]'))]; })()
                """;
            var a = await Js($"JSON.stringify({Rects(card, run.Id)})", v => v != "null").ConfigureAwait(false);
            var b = await Js($"JSON.stringify({Rects(oCard, oGroup.Id)})", v => v != "null").ConfigureAwait(false);
            // Offsets from the card's left edge: head width and height, chevron, badge and label left, and the end slot's right edge. The label's and meta's own widths vary with their text.
            string Fixed(string j) { if (j == "null") return "missing"; var r = System.Text.Json.JsonSerializer.Deserialize<double[][]>(j)!; return $"head {r[0][0]}..{r[0][1]} h{r[0][2]}, chevron {r[1][0]}, badge {r[2][0]}, label {r[3][0]}, end-slot right {r[4][1]}"; }
            check(a != "null" && Fixed(a) == Fixed(b), $"the {run.Label} group row lines up with the {oGroup.Label} row ({Fixed(a)} | {Fixed(b)})");
            if (oExpansion != expansion) layout.Update(l => l with { ProfileExpansion = l.ProfileExpansion.Remove(oExpansion) });
        }
        else Console.WriteLine("SKIP run group alignment: no other source group exists on any connected machine to measure against");

        var key = ShellLayout.SourceGroupKey(expansion, run.Id);
        var head = $"{card}?.querySelector('.source-group[data-source-group=\"{run.Id}\"] .source-head')";
        await page.ExecuteJavaScriptAsync($"{head}.click()").ConfigureAwait(false);
        var opened = await Js($"(() => {{ const g = {head}?.parentElement; return g ? String(g.querySelectorAll('.session-row').length) : ''; }})()", v => v == run.Rows.Length.ToString()).ConfigureAwait(false);
        check(opened == run.Rows.Length.ToString() && layout.Layout.IsSourceGroupOpen(key), $"opening the {run.Label} group lists its {run.Rows.Length} chats ('{opened}')");

        if (other is null)
        {
            // No other source group to compare with: print where the run group's row sits against the agent's own header and its chat rows.
            var numbers = await Js($$"""
                (() => { const c = {{card}}; const g = {{head}}?.parentElement; if (!c || !g) return ''; const x0 = c.getBoundingClientRect().left;
                  const r = e => { if (!e) return 'none'; const b = e.getBoundingClientRect(); return `${Math.round((b.left - x0) * 10) / 10}..${Math.round((b.right - x0) * 10) / 10} h${Math.round(b.height * 10) / 10}`; };
                  return `card 0..${Math.round(c.getBoundingClientRect().width * 10) / 10}; agent header ${r(c.querySelector('.profile-head'))}, end ${r(c.querySelector('.profile-end'))}; group head ${r(g.querySelector('.source-head'))}; chevron ${r(g.querySelector('.chevron'))}; badge ${r(g.querySelector('.source-badge'))}; label ${r(g.querySelector('.source-label'))}; end ${r(g.querySelector('[data-source-meta]'))}; chat row ${r(g.querySelector('.session-row'))}; row title ${r(g.querySelector('.session-row .row-title'))}`; })()
                """).ConfigureAwait(false);
            Console.WriteLine($"INFO run group row geometry (offsets from the agent card's left edge): {numbers}");
        }

        var row = run.Rows[0];
        var before = tabs.Tabs.Count;
        await page.ExecuteJavaScriptAsync($"{head}.parentElement.querySelector('.session-row[data-session=\"{row.Id}\"]').click()").ConfigureAwait(false);
        var bound = await PollStore(() => tabs.Active?.Session?.SessionId == row.Id).ConfigureAwait(false);
        var guard = await Js("String(!!document.querySelector('.tabpane.active [data-messaging-guard]'))", v => v == "false").ConfigureAwait(false);
        check(bound && guard == "false", $"clicking a {run.Label} row opens that chat in a tab, with no platform notice over its composer (tab={bound}, notice={guard == "true"})");
        if (tabs.Active is { } opened2 && tabs.Tabs.Count > before) tabs.Close(opened2.Id);

        await page.ExecuteJavaScriptAsync($"{head}.click()").ConfigureAwait(false);
        var folded = await Js($"String({head}?.parentElement.querySelectorAll('.session-row').length)", v => v == "0").ConfigureAwait(false);
        check(folded == "0" && !layout.Layout.IsSourceGroupOpen(key), "the run group folds again and saves it closed");
        layout.Update(l => l with { ProfileExpansion = l.ProfileExpansion.Remove(expansion) });
    }

    private static async Task<bool> PollStore(Func<bool> done)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(5))
        {
            if (done()) return true;
            await Task.Delay(50).ConfigureAwait(false);
        }
        return done();
    }

    // Whether a real right click on the element raises the page's native context-menu event.
    private static async Task<bool> NativeMenuOnAsync(BrowserWindow window, string selector)
    {
        var page = window.WebContents;
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<ContextMenuParams> onMenu = (_, _) => asked.TrySetResult();
        page.ContextMenu += onMenu;
        try
        {
            var at = (await page.ExecuteJavaScriptAsync($$"""
                (() => { const r = document.querySelector({{System.Text.Json.JsonSerializer.Serialize(selector)}}).getBoundingClientRect(); return Math.round(r.left + 20) + ',' + Math.round(r.top + r.height / 2); })()
                """))?.ToString()?.Split(',') ?? ["0", "0"];
            var (x, y) = (int.Parse(at[0]), int.Parse(at[1]));
            page.SendInputEvent(new MouseInputEvent(MouseInputEventType.MouseDown, x, y) { Button = MouseButton.Right });
            page.SendInputEvent(new MouseInputEvent(MouseInputEventType.MouseUp, x, y) { Button = MouseButton.Right });
            return await Task.WhenAny(asked.Task, Task.Delay(1500)).ConfigureAwait(false) == asked.Task;
        }
        finally { page.ContextMenu -= onMenu; }
    }

    // Types a misspelling into the active composer, right-clicks it, and returns the menu built for that click as
    // "label|label" (sections joined by " / "). The draft is restored after.
    private static async Task<string> ComposerMenuAsync(BrowserWindow window)
    {
        var page = window.WebContents;
        var saved = (await page.ExecuteJavaScriptAsync("""
            (() => { const i = document.querySelector('.tabpane.active .composer-input'); const v = i.value; i.value = ''; i.focus(); return v; })()
            """, userGesture: true))?.ToString() ?? "";
        foreach (var c in "helo world ") page.SendInputEvent(new KeyboardInputEvent(KeyboardInputEventType.Char, c.ToString()));
        await Task.Delay(1500).ConfigureAwait(false);
        var asked = new TaskCompletionSource<ContextMenuParams>(TaskCreationOptions.RunContinuationsAsynchronously);
        EventHandler<ContextMenuParams> onMenu = (_, p) => asked.TrySetResult(p);
        page.ContextMenu += onMenu;
        try
        {
            var at = (await page.ExecuteJavaScriptAsync("""
                (() => { const r = document.querySelector('.tabpane.active .composer-input').getBoundingClientRect(); return Math.round(r.left + 14) + ',' + Math.round(r.top + r.height / 2); })()
                """))?.ToString()?.Split(',') ?? ["0", "0"];
            var (x, y) = (int.Parse(at[0]), int.Parse(at[1]));
            page.SendInputEvent(new MouseInputEvent(MouseInputEventType.MouseDown, x, y) { Button = MouseButton.Right });
            page.SendInputEvent(new MouseInputEvent(MouseInputEventType.MouseUp, x, y) { Button = MouseButton.Right });
            var p = await asked.Task.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            var menu = EditContextMenu.Build(page, p);
            if (menu is null) return "";
            var parts = new List<string>();
            var section = new List<string>();
            foreach (var item in menu.Items)
            {
                if (item.Type == MenuItemType.Separator) { parts.Add(string.Join("|", section)); section.Clear(); }
                else section.Add(item.Label ?? "");
            }
            parts.Add(string.Join("|", section));
            return string.Join(" / ", parts);
        }
        catch (TimeoutException) { return "no context menu event"; }
        finally
        {
            page.ContextMenu -= onMenu;
            await page.ExecuteJavaScriptAsync($$"""
                (() => { const i = document.querySelector('.tabpane.active .composer-input'); i.value = {{System.Text.Json.JsonSerializer.Serialize(saved)}}; i.dispatchEvent(new Event('input', { bubbles: true })); return 1; })()
                """).ConfigureAwait(false);
        }
    }

    // Runs a driver command in the pane's frame through the page, as the pane component does for the gateway's frames.
    private sealed class PageSurface(WebContents page) : Mercury.Core.Preview.IPreviewSurface
    {
        public async Task<Mercury.Core.Preview.FrameAnswer> RunAsync(Guid previewTabId, JsonObject command, CancellationToken ct)
        {
            var call = $"mercuryPreviewDrive.run('{previewTabId}', {System.Text.Json.JsonSerializer.Serialize(command.ToJsonString())}, 6000)";
            var result = await page.ExecuteJavaScriptAsync(call).ConfigureAwait(false);
            return Mercury.Core.Preview.FrameAnswer.FromJson(result is JsonValue v && v.TryGetValue<string>(out var s) ? s : null);
        }
    }

    // A turn as the gateway streams it (payload shapes from Hermes's tui_gateway/tool_progress.py): a bridged background-process
    // wait that finished, then a two-call connector batch whose second call failed.
    private static IEnumerable<GatewayEvent> BridgeEvents()
    {
        static GatewayEvent E(string type, JsonNode payload) => new(type, "bridge-check", payload);
        static JsonNode J(string json) => JsonNode.Parse(json)!;
        var waitArgs = """{"calls":[{"name":"process_manage","arguments":{"action":"wait","session_id":"proc_a38aa0808bba","timeout":400}}]}""";
        var waitLabels = """[{"kind":"tool","app":"Process Manage","action":"","emoji":"⚡","text":"Process Manage","name":"process_manage","preview":"wait proc_a38aa0808bb 400s"}]""";
        var waitResult = """{"status":"exited","command":"make test","exit_code":0,"output":"all green"}""";
        var batchArgs = """{"calls":[{"name":"connectors__github__create_issue","arguments":{"title":"A"}},{"name":"connectors__github__list_issues","arguments":{"state":"open"}}]}""";
        var batchLabels = """[{"kind":"connector","app":"GitHub","action":"create issue","emoji":"🔗","text":"GitHub · create issue","name":"connectors__github__create_issue","preview":"A"},{"kind":"connector","app":"GitHub","action":"list issues","emoji":"🔗","text":"GitHub · list issues","name":"connectors__github__list_issues","preview":"open"}]""";
        var batchResult = """{"results":[{"index":0,"name":"connectors__github__create_issue","response":{"number":12}},{"index":1,"name":"connectors__github__list_issues","error":{"code":"NOT_FOUND","message":"repo missing"}}],"success_count":1,"error_count":1,"total_count":2}""";
        yield return E("message.start", J("""{"turn_id":"t-bridge"}"""));
        yield return E("tool.start", new JsonObject { ["tool_id"] = "call-wait", ["name"] = "tool_call", ["context"] = "Process Manage", ["args"] = J(waitArgs), ["labels"] = J(waitLabels) });
        yield return E("tool.complete", new JsonObject { ["tool_id"] = "call-wait", ["name"] = "tool_call", ["args"] = J(waitArgs), ["labels"] = J(waitLabels), ["duration_s"] = 400.2, ["result_text"] = waitResult });
        yield return E("tool.start", new JsonObject { ["tool_id"] = "call-batch", ["name"] = "tool_call", ["context"] = "GitHub", ["args"] = J(batchArgs), ["labels"] = J(batchLabels) });
        yield return E("tool.complete", new JsonObject { ["tool_id"] = "call-batch", ["name"] = "tool_call", ["args"] = J(batchArgs), ["labels"] = J(batchLabels), ["result_text"] = batchResult });
        yield return E("message.complete", J("""{"text":"Both calls are done."}"""));
    }

    private static async Task<string> Poll(WebContents page, string expression, Func<string, bool> done, int tries = 100)
    {
        var value = "";
        for (var i = 0; i < tries; i++)
        {
            var result = await page.ExecuteJavaScriptAsync(expression).ConfigureAwait(false);
            value = result is JsonValue v && v.TryGetValue<string>(out var s) ? s : result?.ToJsonString() ?? "";
            if (done(value)) return value;
            await Task.Delay(100).ConfigureAwait(false);
        }
        return value;
    }
}
