using System.Text.Json.Nodes;
using Mercury.Core.Gateway;
using Mercury.Core.Sessions;
using Mercury.Core.Shell;

namespace Mercury.App;

/// <summary>
/// The self-check's chat-type footer steps (docs/chat-sources-protocol.md § The chat-type footer), on this machine's real agents: the
/// nine letters sit fixed at the pane's bottom and fit at the narrowest width, O hides every One-shot group and restores it, hovering M
/// lists the platforms and unticking one hides its groups and half-fills M, Esc closes the popover. Only the layout's view
/// choices change (width, open agents, hidden kinds) and the step puts them back; nothing is written to a machine.
/// </summary>
internal static class SelfCheckChatTypes
{
    private const string Wait = "const wait = (f, ms) => new Promise(res => { const s = performance.now(); const t = () => { const v = f(); if (v || performance.now() - s > ms) res(v); else setTimeout(t, 50); }; t(); });";

    public static async Task RunAsync(ShellLayoutStore layout, GatewayPool? pool, Func<string, Func<string, bool>?, int, Task<string>> js, Action<bool, string> check)
    {
        var saved = layout.Layout;
        (SessionCatalog Catalog, string Profile)? seeded = null;
        try
        {
            // Every agent's first page has to be in before the lists are counted.
            List<(GatewayHost Host, ProfileSessions State)> Agents() => [.. (pool?.Hosts ?? []).SelectMany(h => (h.Chats?.Catalog?.Profiles ?? []).Select(p => (Host: h, State: p)))];
            for (var i = 0; i < 100 && Agents() is var listed && (listed.Count == 0 || listed.Any(x => !x.State.Loaded)); i++) await Task.Delay(100).ConfigureAwait(false);
            var agents = Agents();

            // When no machine lists a messaging chat (the gateway lists what it lists), four made-up rows are added to one agent's list in
            // memory so M's popover has platforms to switch; they are never opened or sent to and are taken out again in the finally.
            if (!agents.Any(x => x.State.Sourced.Any(r => ChatKinds.PlatformOf(ChatSources.GroupOf(r.Source)) is not null))
                && agents.FirstOrDefault(x => x.Host.Chats?.Catalog is not null) is { } target)
            {
                seeded = (target.Host.Chats!.Catalog!, target.State.Profile.Name);
                var at = DateTimeOffset.UtcNow;
                SessionRow Fake(string id, string source) => new(target.State.Profile.Name, SeedPrefix + id, "Made-up " + source + " chat", null, source, at, 2, false, false);
                Edit(seeded.Value, rows => [.. rows, Fake("m1", "matrix"), Fake("m2", "matrix"), Fake("m3", "matrix"), Fake("t1", "telegram")]);
                agents = Agents();
            }
            var expansions = agents.Where(a => a.State.Sourced.Length > 0).Select(a => a.Host.IsLocal ? a.State.Profile.Name : $"{a.Host.Id}/{a.State.Profile.Name}").ToList();
            layout.Update(l => l.WithChatsWidth(ShellLayout.DefaultChatsWidth).WithChatTypes(ChatTypeFilter.ShowAll) with
            {
                ProfileExpansion = expansions.Aggregate(l.ProfileExpansion, (d, k) => d.SetItem(k, true)),
            });
            await js($$"""
                (async () => {
                  {{Wait}}
                  return await wait(() => Math.round(document.querySelector('.chats-panel').getBoundingClientRect().width) === {{ShellLayout.DefaultChatsWidth}}, 5000) ? 'ok' : 'no';
                })()
                """, null, 1).ConfigureAwait(false);

            // (a) nine letters in order, fixed at the panel's bottom, and still there when the list is scrolled.
            var at288 = await js($$"""
                (async () => {
                  {{Wait}}
                  await wait(() => document.querySelectorAll('.chat-type-footer .chat-type').length === 9, 5000);
                  const f = document.querySelector('.chat-type-footer'), p = document.querySelector('.chats-panel'), list = document.querySelector('#chats-list');
                  const top0 = f.getBoundingClientRect().top;
                  list.scrollTop = list.scrollHeight;
                  await new Promise(r => setTimeout(r, 100));
                  const top1 = f.getBoundingClientRect().top;
                  list.scrollTop = 0;
                  const bs = [...f.querySelectorAll('.chat-type')].map(b => b.getBoundingClientRect());
                  return JSON.stringify({
                    letters: [...f.querySelectorAll('.chat-type')].map(b => b.dataset.letter).join(''),
                    gap: Math.abs(f.getBoundingClientRect().bottom - p.getBoundingClientRect().bottom),
                    still: Math.abs(top0 - top1), scrollable: list.scrollHeight > list.clientHeight, inList: list.contains(f),
                    w: bs.map(r => Math.round(r.width * 10) / 10), h: bs.map(r => Math.round(r.height * 10) / 10),
                  });
                })()
                """, null, 1).ConfigureAwait(false);
            var a = JsonNode.Parse(at288)!;
            check(a["letters"]!.GetValue<string>() == "MAWOTKESC" && a["gap"]!.GetValue<double>() < 1.5 && a["still"]!.GetValue<double>() < 0.5 && !a["inList"]!.GetValue<bool>(),
                $"the chat-type footer has the nine letters M A W O T K E S C and is fixed at the chats pane's bottom, outside the list that scrolls (bottom gap {a["gap"]}, moved {a["still"]} px when the list scrolled, list scrollable: {a["scrollable"]}, button widths {a["w"]!.ToJsonString()}, heights {a["h"]!.ToJsonString()} at 288)");

            // (b) at the narrowest width every button sits inside the footer on one row.
            layout.Update(l => l.WithChatsWidth(ShellLayout.MinChatsWidth));
            var at220 = await js($$"""
                (async () => {
                  {{Wait}}
                  await wait(() => Math.round(document.querySelector('.chats-panel').getBoundingClientRect().width) === {{ShellLayout.MinChatsWidth}}, 5000);
                  await new Promise(r => setTimeout(r, 150));
                  const f = document.querySelector('.chat-type-footer'), fr = f.getBoundingClientRect();
                  const bs = [...f.querySelectorAll('.chat-type')].map(b => b.getBoundingClientRect());
                  return JSON.stringify({
                    n: bs.length, inside: bs.every(r => r.left >= fr.left - 0.5 && r.right <= fr.right + 0.5), oneRow: Math.max(...bs.map(r => r.top)) - Math.min(...bs.map(r => r.top)) < 1,
                    overflow: f.scrollWidth > f.clientWidth, w: bs.map(r => Math.round(r.width * 10) / 10), h: bs.map(r => Math.round(r.height * 10) / 10), footer: Math.round(fr.width),
                  });
                })()
                """, null, 1).ConfigureAwait(false);
            var b = JsonNode.Parse(at220)!;
            check(b["n"]!.GetValue<int>() == 9 && b["inside"]!.GetValue<bool>() && b["oneRow"]!.GetValue<bool>() && !b["overflow"]!.GetValue<bool>(),
                $"at the narrowest pane width all nine letters fit inside the footer on one row (footer {b["footer"]} px, widths {b["w"]!.ToJsonString()}, heights {b["h"]!.ToJsonString()})");

            // (b2) widening the pane changes nothing about the letters: same size, same gaps, same footer height, the row centred.
            var geometry = new List<string>();
            foreach (var width in new[] { ShellLayout.MinChatsWidth, ShellLayout.DefaultChatsWidth, ShellLayout.MaxChatsWidth })
            {
                layout.Update(l => l.WithChatsWidth(width));
                geometry.Add(await js($$"""
                    (async () => {
                      {{Wait}}
                      await wait(() => Math.round(document.querySelector('.chats-panel').getBoundingClientRect().width) === {{width}}, 5000);
                      await new Promise(r => setTimeout(r, 150));
                      const f = document.querySelector('.chat-type-footer'), fr = f.getBoundingClientRect();
                      const bs = [...f.querySelectorAll('.chat-type')].map(b => b.getBoundingClientRect());
                      const r1 = v => Math.round(v * 10) / 10;
                      const gaps = bs.slice(1).map((r, i) => r1(r.left - bs[i].right));
                      const sizes = [...new Set(bs.map(r => r1(r.width) + 'x' + r1(r.height)))];
                      const off = r1((bs[0].left - fr.left) - (fr.right - bs[bs.length - 1].right));
                      return sizes.join(',') + '|' + [...new Set(gaps)].join(',') + '|' + r1(fr.height) + '|' + (Math.abs(off) <= 1 ? 'centred' : 'off ' + off);
                    })()
                    """, null, 1).ConfigureAwait(false));
            }
            check(geometry.Distinct().Count() == 1 && geometry[0] == "19x22|4|37|centred",
                $"the letters keep one size, one gap and one footer height at 220, 288 and 560 px, centred ('{string.Join(" / ", geometry)}')");
            layout.Update(l => l.WithChatsWidth(ShellLayout.DefaultChatsWidth));

            // (c) O hides every One-shot group, reads hidden (aria-pressed=false), and a second click restores them.
            var oneshot = agents.Count(x => x.State.Sourced.Any(r => ChatKinds.KindOf(ChatSources.GroupOf(r.Source)) == ChatKinds.OneShot));
            if (oneshot == 0) Console.WriteLine("SKIP chat-type O: no agent lists a one-shot chat");
            else
            {
                var groups = await GroupCountAsync(js, "oneshot", n => n == oneshot).ConfigureAwait(false);
                var hiddenState = await ClickAsync(js, "oneshot", "[data-source-group=\"oneshot\"]", 0).ConfigureAwait(false);
                var restored = await ClickAsync(js, "oneshot", "[data-source-group=\"oneshot\"]", oneshot).ConfigureAwait(false);
                check(groups == oneshot && hiddenState == (0, "false") && restored == (oneshot, "true"),
                    $"O hides every One-shot group under every agent (aria-pressed false) and clicking it again restores them ({oneshot} agents: shown {groups}, hidden {hiddenState.Count}, restored {restored.Count})");
            }

            // (d) hovering M lists the platforms; unticking one hides its groups and half-fills M; ticking it restores.
            var platforms = agents.SelectMany(x => x.State.Sourced).Select(r => ChatKinds.PlatformOf(ChatSources.GroupOf(r.Source))).Where(p => p is not null).GroupBy(p => p!).OrderByDescending(g => g.Count()).Select(g => g.Key).ToList();
            if (platforms.Count == 0) Console.WriteLine("SKIP chat-type M: no agent lists a messaging chat");
            else
            {
                var platform = platforms.Contains("matrix") ? "matrix" : platforms[0];
                var agentsWith = agents.Count(x => x.State.Sourced.Any(r => ChatSources.GroupOf(r.Source) == platform));
                var sel = $"[data-source-group=\"{platform}\"]";
                var opened = await js($$"""
                    (async () => {
                      {{Wait}}
                      const m = document.querySelector('[data-chat-type=messaging]');
                      m.dispatchEvent(new MouseEvent('mouseenter', { bubbles: false }));
                      const pop = await wait(() => document.querySelector('[data-chat-type-popover]'), 3000);
                      return pop ? JSON.stringify({ rows: [...pop.querySelectorAll('[data-platform]')].map(r => r.dataset.platform), all: !!pop.querySelector('[data-messaging-all]'), title: pop.querySelector('h4').textContent }) : 'none';
                    })()
                    """, null, 1).ConfigureAwait(false);
                var listed = opened != "none" && JsonNode.Parse(opened)!["rows"]!.AsArray().Select(n => n!.GetValue<string>()).Contains(platform);
                check(listed && opened.Contains("\"title\":\"Messaging\"", StringComparison.Ordinal), $"hovering M opens the Messaging popover with an All platforms row and a row for {platform} ('{opened}')");

                if (!listed) return;
                var before = await GroupCountAsync(js, platform, n => n == agentsWith).ConfigureAwait(false);
                var unticked = await js($$"""
                    (async () => {
                      {{Wait}}
                      document.querySelector('[data-chat-type-popover] [data-platform="{{platform}}"]').click();
                      await wait(() => document.querySelectorAll('{{sel}}').length === 0, 3000);
                      const m = document.querySelector('[data-chat-type=messaging]');
                      const fill = getComputedStyle(m).backgroundImage, dot = m.querySelector('.chat-type-dot');
                      const row = document.querySelector('[data-chat-type-popover] [data-platform="{{platform}}"]');
                      return JSON.stringify({ groups: document.querySelectorAll('{{sel}}').length, partial: m.dataset.partial === 'true' && fill.includes('gradient') && !dot, open: !!document.querySelector('[data-chat-type-popover]'), ticked: row?.getAttribute('aria-checked') });
                    })()
                    """, null, 1).ConfigureAwait(false);
                var u = JsonNode.Parse(unticked)!;
                var others = platforms.Count > 1;
                check(u["groups"]!.GetValue<int>() == 0 && u["partial"]!.GetValue<bool>() == others && u["ticked"]?.GetValue<string>() == "false" && before == agentsWith,
                    $"unticking {platform} in M's popover hides its groups ({before} → {u["groups"]}) and {(others ? "half-fills M, with no dot" : "leaves M hidden, the only platform")} ('{unticked}')");

                var ticked = await js($$"""
                    (async () => {
                      {{Wait}}
                      document.querySelector('[data-chat-type-popover] [data-platform="{{platform}}"]').click();
                      await wait(() => document.querySelectorAll('{{sel}}').length === {{agentsWith}}, 3000);
                      const m = document.querySelector('[data-chat-type=messaging]');
                      return JSON.stringify({ groups: document.querySelectorAll('{{sel}}').length, partial: m.dataset.partial === 'true' || getComputedStyle(m).backgroundImage.includes('gradient'), pressed: m.getAttribute('aria-pressed') });
                    })()
                    """, null, 1).ConfigureAwait(false);
                var t = JsonNode.Parse(ticked)!;
                check(t["groups"]!.GetValue<int>() == agentsWith && !t["partial"]!.GetValue<bool>() && t["pressed"]!.GetValue<string>() == "true", $"ticking {platform} again restores its groups and clears M's half fill ('{ticked}')");

                // (e) the popover closes on Escape, and (leaving it alone) on the pointer leaving after the grace.
                var esc = await js($$"""
                    (async () => {
                      {{Wait}}
                      document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
                      return (await wait(() => !document.querySelector('[data-chat-type-popover]'), 3000)) ? 'closed' : 'open';
                    })()
                    """, null, 1).ConfigureAwait(false);
                check(esc == "closed", $"Esc closes M's popover ('{esc}')");
                var left = await js($$"""
                    (async () => {
                      {{Wait}}
                      const m = document.querySelector('[data-chat-type=messaging]');
                      m.dispatchEvent(new MouseEvent('mouseenter', { bubbles: false }));
                      await wait(() => document.querySelector('[data-chat-type-popover]'), 3000);
                      m.dispatchEvent(new MouseEvent('mouseleave', { bubbles: false }));
                      const early = !!document.querySelector('[data-chat-type-popover]');
                      const gone = await wait(() => !document.querySelector('[data-chat-type-popover]'), 3000);
                      return early + '|' + gone;
                    })()
                    """, null, 1).ConfigureAwait(false);
                check(left == "true|true", $"M's popover stays for the grace after the pointer leaves, then closes ('{left}')");

                // From the keyboard: ArrowUp on M opens it with the first row focused; Esc inside it closes it and focus returns to M.
                var keys = await js($$"""
                    (async () => {
                      {{Wait}}
                      const m = document.querySelector('[data-chat-type=messaging]');
                      m.focus();
                      m.dispatchEvent(new KeyboardEvent('keydown', { key: 'ArrowUp', bubbles: true, cancelable: true }));
                      await wait(() => document.activeElement?.matches('[data-messaging-all]'), 3000);
                      const opened = document.activeElement?.matches('[data-messaging-all]') + '';
                      document.activeElement.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true, cancelable: true }));
                      await wait(() => !document.querySelector('[data-chat-type-popover]'), 3000);
                      await new Promise(r => setTimeout(r, 200));
                      return opened + '|' + !document.querySelector('[data-chat-type-popover]') + '|' + document.activeElement?.matches('[data-chat-type=messaging]');
                    })()
                    """, null, 1).ConfigureAwait(false);
                check(keys == "true|true|true", $"ArrowUp on M opens the popover with its first row focused, and Esc closes it and returns focus to M ('{keys}')");
            }
        }
        catch (Exception e) when (e is InvalidOperationException or NullReferenceException or System.Text.Json.JsonException or KeyNotFoundException)
        {
            check(false, $"the chat-type steps ran to the end ({e.GetType().Name}: {e.Message})");
        }
        finally
        {
            if (seeded is { } made) Edit(made, rows => [.. rows.Where(r => !r.Id.StartsWith(SeedPrefix, StringComparison.Ordinal))]);
            layout.Update(l => l with
            {
                ChatsWidth = saved.ChatsWidth, ProfileExpansion = saved.ProfileExpansion,
                HiddenChatKinds = saved.HiddenChatKinds, HiddenMessagingPlatforms = saved.HiddenMessagingPlatforms,
            });
            check(layout.Layout.ChatsWidth == saved.ChatsWidth && layout.Layout.ProfileExpansion.SequenceEqual(saved.ProfileExpansion)
                && layout.Layout.ChatTypes().Equals(saved.ChatTypes()), "the chat-type steps leave the layout exactly as they found it");
        }
    }

    private const string SeedPrefix = "chat-type-check-";

    // Changes one agent's sourced rows in the in-memory catalog (its Update is private; nothing is written anywhere).
    private static void Edit((SessionCatalog Catalog, string Profile) at, Func<System.Collections.Immutable.ImmutableArray<SessionRow>, System.Collections.Immutable.ImmutableArray<SessionRow>> change) =>
        typeof(SessionCatalog).GetMethod("Update", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(at.Catalog, [at.Profile, (Func<ProfileSessions, ProfileSessions>)(p => p with { Sourced = change(p.Sourced) })]);

    private static async Task<int> GroupCountAsync(Func<string, Func<string, bool>?, int, Task<string>> js, string group, Func<int, bool> ok)
    {
        var value = await js($"String(document.querySelectorAll('[data-source-group=\"{group}\"]').length)", v => int.TryParse(v, out var n) && ok(n), 100).ConfigureAwait(false);
        return int.TryParse(value, out var count) ? count : -1;
    }

    // Clicks a kind's letter, waits for its groups to reach the expected number, and returns that number and the button's aria-pressed.
    private static async Task<(int Count, string Pressed)> ClickAsync(Func<string, Func<string, bool>?, int, Task<string>> js, string kind, string groups, int expected)
    {
        var value = await js($$"""
            (async () => {
              {{Wait}}
              const b = document.querySelector('[data-chat-type="{{kind}}"]');
              b.click();
              await wait(() => document.querySelectorAll('{{groups}}').length === {{expected}}, 4000);
              return JSON.stringify({ n: document.querySelectorAll('{{groups}}').length, pressed: document.querySelector('[data-chat-type="{{kind}}"]').getAttribute('aria-pressed') });
            })()
            """, null, 1).ConfigureAwait(false);
        var o = JsonNode.Parse(value)!;
        return (o["n"]!.GetValue<int>(), o["pressed"]!.GetValue<string>());
    }
}
