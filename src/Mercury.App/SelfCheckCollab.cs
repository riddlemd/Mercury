using Mercury.Core.Groups;
using Mercury.Core.Peers;
using Mercury.Core.Shell;
using Mercury.Core.Tabs;
using Riftway;

namespace Mercury.App;

/// <summary>
/// The self-check's collaboration-settings steps, on the temp groups folder only: a group's settings page (General and Group
/// options written into the file, Rules and the members' instructions against RECORDING souls that never reach a machine, the
/// confirm's request read before anything is sent), the panel's row menu, New group, dragging the rows, and the Settings page's
/// Collab Groups area. Nothing here touches a real machine or the real groups folder.
/// </summary>
internal static class SelfCheckCollab
{
    /// <summary>Souls held in memory: reads answer a plain line, writes are recorded.</summary>
    internal sealed class RecordingSouls : ISoulStore
    {
        public List<(string Host, string Profile, string Text)> Saved { get; } = [];

        public Task<string> ReadAsync(string hostId, string profile, CancellationToken ct) => Task.FromResult("I am a check agent.\n");

        public Task WriteAsync(string hostId, string profile, string text, CancellationToken ct)
        {
            Saved.Add((hostId, profile, text));
            return Task.CompletedTask;
        }
    }

    private const string Pane = ".tabpane.active ";

    public static async Task GroupPageAsync(WebContents page, string groupFile, string localAgent, RecordingSouls souls, Func<string, Func<string, bool>?, int, Task<string>> js, Action<bool, string> check)
    {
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
        check(rail == "general,members,connections,rules,options" && inTab == "in-tab", $"the gear opens Group settings in the same tab with five sections, not a modal ('{rail}')");

        // General: edit the goal and save; only that line of the file changes.
        var before = await File.ReadAllTextAsync(groupFile).ConfigureAwait(false);
        await Q(Set($"{Pane}[data-field=goal]", "Ship it everywhere"), null, 1).ConfigureAwait(false);
        await Task.Delay(200).ConfigureAwait(false);
        await Q(Click($"{Pane}[data-action=save-general]"), null, 1).ConfigureAwait(false);
        var msg = await Q($"document.querySelector('{Pane}[data-gs-msg=general]')?.textContent ?? ''", v => v.Length > 0, 100).ConfigureAwait(false);
        var after = await File.ReadAllTextAsync(groupFile).ConfigureAwait(false);
        check(msg == "Saved." && after == before.Replace("goal: Ship the app.", "goal: Ship it everywhere"), $"General saves the goal into the front matter and nothing else moves ('{msg}')");

        // Group options: leader, hand-off, limit and approvals go into the front matter and the rules block.
        await Section("options").ConfigureAwait(false);
        await Q($$"""
            (() => {
              const root = document.querySelector('{{Pane}}[data-group-settings]');
              const lead = root.querySelector('[data-field=leader]'); lead.value = 'Local Member'; lead.dispatchEvent(new Event('change', { bubbles: true }));
              const h = root.querySelector('[data-field=handoff]'); h.checked = true; h.dispatchEvent(new Event('change', { bubbles: true }));
              const m = root.querySelector('[data-field=max-exchanges]'); m.value = '6'; m.dispatchEvent(new Event('change', { bubbles: true }));
              const a = root.querySelector('[data-approval=merge]'); a.checked = true; a.dispatchEvent(new Event('change', { bubbles: true }));
              const o = root.querySelector('[data-approval-other]'); o.value = 'send invoices'; o.dispatchEvent(new Event('change', { bubbles: true }));
              return 'ok';
            })()
            """, null, 1).ConfigureAwait(false);
        await Task.Delay(300).ConfigureAwait(false);
        var preview = await Q($"document.querySelector('{Pane}[data-options-block]')?.textContent ?? ''", v => v.Contains("Leader", StringComparison.Ordinal), 100).ConfigureAwait(false);
        await Q(Click($"{Pane}[data-action=save-options]"), null, 1).ConfigureAwait(false);
        await Q($"document.querySelector('{Pane}[data-gs-msg=options]')?.textContent ?? ''", v => v == "Saved.", 100).ConfigureAwait(false);
        var withOptions = await File.ReadAllTextAsync(groupFile).ConfigureAwait(false);
        check(withOptions.Contains("leader: Local Member\n", StringComparison.Ordinal) && withOptions.Contains("handoff: on\n", StringComparison.Ordinal)
            && withOptions.Contains("max_exchanges: 6\n", StringComparison.Ordinal) && withOptions.Contains("needs_approval: [merge, send invoices]\n", StringComparison.Ordinal)
            && withOptions.Contains("<!-- collab-options -->", StringComparison.Ordinal) && withOptions.Contains("## Group options", StringComparison.Ordinal)
            && preview.Contains("6 messages", StringComparison.Ordinal),
            "Group options write leader, handoff, max_exchanges and needs_approval, and the generated block into the rules");

        // Rules: each member's block is missing (the recording soul has none); Update lists what would change and asks first.
        await Section("rules").ConfigureAwait(false);
        var states = await Q($"[...document.querySelectorAll('{Pane}[data-gs-soul]')].map(r => r.dataset.gsSoul + '=' + r.dataset.soulState).join(',')", v => v.Contains('=', StringComparison.Ordinal), 100).ConfigureAwait(false);
        check(states.Contains($"{localAgent}=missing", StringComparison.Ordinal) && states.Contains("scribe=unknown", StringComparison.Ordinal), $"Rules shows per member whether its SOUL block is current, outdated or missing ('{states}')");
        await Q(Click($"{Pane}[data-action=update-instructions]"), null, 1).ConfigureAwait(false);
        var request = await Q($"document.querySelector('{Pane}[data-rules-confirm]')?.dataset.request ?? ''", v => v.Length > 0, 100).ConfigureAwait(false);
        var skipped = await Q($"document.querySelector('{Pane}[data-rules-confirm] [data-skipped]')?.textContent ?? ''", null, 1).ConfigureAwait(false);
        check(request.Contains($"\"agent\":\"{localAgent}\"", StringComparison.Ordinal) && request.Contains("\"action\":\"add\"", StringComparison.Ordinal) && !request.Contains("scribe", StringComparison.Ordinal)
            && skipped.Contains("Far Member", StringComparison.Ordinal) && souls.Saved.Count == 0,
            $"the confirm lists the agent on its machine, names the offline member as skipped and has written nothing ('{request}' / '{skipped}')");
        await Q(Click($"{Pane}[data-action=confirm-push]"), null, 1).ConfigureAwait(false);
        var results = await Q($"[...document.querySelectorAll('{Pane}[data-push-result]')].map(r => r.dataset.pushResult + '=' + r.dataset.outcome).join(',')", v => v.Contains("skippedoffline", StringComparison.Ordinal), 100).ConfigureAwait(false);
        check(results == $"{localAgent}=added,scribe=skippedoffline" && souls.Saved.Count == 1 && souls.Saved[0].Text.Contains("<!-- collab-group:studio -->", StringComparison.Ordinal)
            && souls.Saved[0].Text.StartsWith("I am a check agent.", StringComparison.Ordinal),
            $"confirming writes the block through the soul route (recorded, not sent) with a result per member ('{results}')");

        // Rules edit and Reset to default.
        await Q(Click($"{Pane}[data-action=reset-rules]"), null, 1).ConfigureAwait(false);
        var reset = await Q($"document.querySelector('{Pane}[data-field=rules]')?.value ?? ''", v => v.Contains("How to work together", StringComparison.Ordinal), 100).ConfigureAwait(false);
        check(reset.Contains("# Collaboration group: Studio", StringComparison.Ordinal) && !reset.Contains("collab-options", StringComparison.Ordinal), "Reset to default fills the rules from the template with the group's own name, without the options block");
        var rulesPreview = await Q($"document.querySelectorAll('{Pane}[data-gs-panel=rules] .markdown').length + ''", null, 1).ConfigureAwait(false);
        check(rulesPreview == "0", $"the group's rules are a markdown box only, with no rendered preview beside it ({rulesPreview})");
        await Q(Click($"{Pane}[data-action=save-rules]"), null, 1).ConfigureAwait(false);
        await Q($"document.querySelector('{Pane}[data-gs-msg=rules]')?.textContent ?? ''", v => v.StartsWith("Saved", StringComparison.Ordinal), 100).ConfigureAwait(false);
        var saved = await File.ReadAllTextAsync(groupFile).ConfigureAwait(false);
        check(saved.Contains("## How to work together", StringComparison.Ordinal) && saved.Contains("<!-- collab-options -->", StringComparison.Ordinal) && saved.Contains("### Local Member\n- Now: testing", StringComparison.Ordinal),
            "saving the rules replaces the text above the board, keeps the options block and leaves the board alone");

        // Back returns to the group's page.
        await Q(Click($"{Pane}[data-action=settings-back]"), null, 1).ConfigureAwait(false);
        var back = await Q($"document.querySelector('{Pane}[data-group-settings]') ? 'settings' : (document.querySelector('{Pane}[data-group-composer]') ? 'group' : '')", v => v == "group", 100).ConfigureAwait(false);
        check(back == "group", "Back returns to the group page");

        // The panel row's menu: right-click opens it with the group's items.
        await Run("document.querySelector('.group-row[data-group=studio]').dispatchEvent(new MouseEvent('contextmenu', { bubbles: true, cancelable: true, clientX: 140, clientY: 160, button: 2 }))").ConfigureAwait(false);
        var items = await Q("[...document.querySelectorAll('.group-actions-menu [role=menuitem]')].map(b => b.dataset.action + (b.getAttribute('aria-disabled') === 'true' ? '!' : '')).join(',')", v => v.Length > 0, 100).ConfigureAwait(false);
        check(items.StartsWith("open,settings,members,connections,rules,options,add-member,", StringComparison.Ordinal) && items.EndsWith("open-file,reveal,move-up!,move-down!,new-group", StringComparison.Ordinal),
            $"right-clicking a group row opens its menu ('{items}')");
        await Run("document.querySelector('.group-actions-menu [data-action=rules]').click()").ConfigureAwait(false);
        var jumped = await Q($"document.querySelector('{Pane}[data-group-settings]')?.dataset.section ?? ''", v => v.Length > 0, 100).ConfigureAwait(false);
        var menuGone = await Q("document.querySelector('.group-actions-menu') ? 'open' : 'closed'", v => v == "closed", 50).ConfigureAwait(false);
        check(jumped == "rules" && menuGone == "closed", $"a quick jump in the menu opens the group's settings at that section ('{jumped}')");
        await Q(Click($"{Pane}[data-action=settings-back]"), null, 1).ConfigureAwait(false);
    }

    public static async Task PanelAsync(WebContents page, ShellLayoutStore layout, TabStore tabs, string groupsDir, Func<string, Func<string, bool>?, int, Task<string>> js, Action<bool, string> check)
    {
        Task Run(string script) => page.ExecuteJavaScriptAsync(script);
        Task<string> Q(string expr, Func<string, bool>? done = null, int tries = 100) => js(expr, done, tries);
        string Click(string selector) => $"(async () => {{ const t = performance.now(); let e; while (!(e = document.querySelector('{selector}:not(:disabled)')) && performance.now() - t < 5000) await new Promise(r => setTimeout(r, 50)); e?.click(); return e ? 'ok' : 'missing'; }})()";
        string Type(string selector, string value) => $$"""
            (async () => { const t = performance.now(); let e; while (!(e = document.querySelector('{{selector}}')) && performance.now() - t < 5000) await new Promise(r => setTimeout(r, 50)); if (!e) return 'missing'; e.value = '{{value}}'; e.dispatchEvent(new Event('input', { bubbles: true })); return 'ok'; })()
            """;

        // New group from the panel's + : the dialog shows the file it would make; creating it opens the group (a temp folder here).
        await Q(Click(".groups-header [data-action=new-group]"), null, 1).ConfigureAwait(false);
        await Q("document.querySelector('[data-group-new]') ? 'open' : ''", v => v == "open", 100).ConfigureAwait(false);
        await Q(Type("[data-group-new] [data-field=name]", "Fresh Group"), null, 1).ConfigureAwait(false);
        await Q(Type("[data-group-new] [data-field=goal]", "Try things"), null, 1).ConfigureAwait(false);
        var request = await Q("document.querySelector('[data-group-new]')?.dataset.request ?? ''", v => v.Contains("fresh-group.md", StringComparison.Ordinal) && v.Contains("Try things", StringComparison.Ordinal), 100).ConfigureAwait(false);
        check(request.Contains("\"goal\":\"Try things\"", StringComparison.Ordinal) && !File.Exists(Path.Combine(groupsDir, "fresh-group.md")), $"the New group dialog names the file it would make and has made nothing yet ('{request}')");
        await Q(Click("[data-group-new] [data-action=submit-new-group]"), null, 1).ConfigureAwait(false);
        var made = await Q("document.querySelector('.tabpane.active [data-group-view=fresh-group]') ? 'open' : ''", v => v == "open", 150).ConfigureAwait(false);
        var text = File.Exists(Path.Combine(groupsDir, "fresh-group.md")) ? await File.ReadAllTextAsync(Path.Combine(groupsDir, "fresh-group.md")).ConfigureAwait(false) : "";
        check(made == "open" && text.Contains("group: Fresh Group\n", StringComparison.Ordinal) && text.Contains("members: []", StringComparison.Ordinal) && text.Contains("## How to work together", StringComparison.Ordinal)
            && text.Contains("handoff: on", StringComparison.Ordinal) && text.Contains("needs_approval: [merge, push, release, issue]", StringComparison.Ordinal),
            "creating the group writes <slug>.md from the default template and options, then opens it");
        await Q(Click("[data-action=new-group]"), null, 1).ConfigureAwait(false);
        await Q(Type("[data-group-new] [data-field=name]", "Fresh Group"), null, 1).ConfigureAwait(false);
        await Q(Click("[data-group-new] [data-action=submit-new-group]"), null, 1).ConfigureAwait(false);
        var refused = await Q("document.querySelector('[data-group-new] [data-role=new-error]')?.textContent ?? ''", v => v.Length > 0, 100).ConfigureAwait(false);
        check(refused.Contains("already exists", StringComparison.Ordinal) && await File.ReadAllTextAsync(Path.Combine(groupsDir, "fresh-group.md")).ConfigureAwait(false) == text, $"a name that is taken is refused and the file is left alone ('{refused}')");
        await Q(Click("[data-group-new] [data-action=cancel-new-group]"), null, 1).ConfigureAwait(false);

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
        var inInterface = await Q("document.querySelector('[data-row=groups-folder]') ? 'there' : ''", null, 1).ConfigureAwait(false);
        check(rows.StartsWith("groups-folder,new-group,collab-rules-template,collab-identity,collab-handoff", StringComparison.Ordinal) && rows.EndsWith("collab-peer-bind,collab-peer-restart", StringComparison.Ordinal),
            $"Settings has a Collab Groups area with the groups folder and the defaults ('{rows}')");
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
        check(bound == PeerBindMode.AllNetworks, "choosing All networks is saved in the layout (and put back here)");
    }
}
