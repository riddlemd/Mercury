using Mercury.Core.Groups;
using Mercury.Core.Groups.Board;
using Mercury.Core.Groups.Store;
using Riftway;

namespace Mercury.App;

/// <summary>
/// The self-check's Board steps, on IN-MEMORY machines only: the group lives in memory store machines and the board watch is
/// written to a <see cref="MemoryBoardRest"/> standing in for one member's machine (the other member is offline) and the board is a
/// <see cref="MemoryBoardProbe"/>. Nothing reaches a real machine, a real board or the real layout. Board saved in the group (no
/// usernames typed: they are found from each pasted bot token); Set up board watch asks the board who the token is, shows
/// the account and its warnings in a confirm (no token in it), then writes script, token, passthrough and job and saves the name; statuses read Watching, Failing (n), Outdated → Update;
/// the header chip counts the watching members; the rules carry the Board line; Remove board watch clears it again.
/// </summary>
internal static class SelfCheckBoard
{
    private const string Pane = ".tabpane.active ";
    private const string Token = "tok-selfcheck-not-a-real-token";

    public static async Task RunAsync(BrowserWindow window, GroupsService groups, BoardTabService? boards, Func<string, Func<string, bool>?, int, Task<string>> js, Action<bool, string> check)
    {
        Task<string> Q(string expr, Func<string, bool>? done = null, int tries = 100) => js(expr, done, tries);
        Task Click(string selector) => Q(SelfCheckConnections.Wait(selector), v => v == "ok", 1);
        Task Type(string selector, string value, string evt = "input") =>
            Q($"(() => {{ const i = document.querySelector('{selector}'); if (!i) return ''; i.value = {System.Text.Json.JsonSerializer.Serialize(value)}; i.dispatchEvent(new Event('{evt}', {{ bubbles: true }})); return 'ok'; }})()", v => v == "ok");
        string Text(string selector) => $"document.querySelector('{selector}')?.textContent?.replace(/\\s+/g, ' ').trim() ?? ''";
        // A step's element must show within 5 s; otherwise the check fails with where the page is, and the rest is skipped
        // (each later wait would cost its full 10 s and run the whole self-check out of time).
        async Task Need(string selector, string what)
        {
            if (await Q($"document.querySelector('{selector}') ? 'ok' : ''", v => v == "ok", 50).ConfigureAwait(false) == "ok") return;
            var where = await Q("(() => { const p = document.querySelector('.tabpane.active'); return (p?.querySelector('[data-group-view]')?.dataset.groupView ?? 'no group view') + ' | ' + (p?.querySelector('[data-group-settings]')?.dataset.section ?? 'no settings') + ' | rows: ' + [...document.querySelectorAll('.group-row')].map(r => r.dataset.group).join(','); })()", null, 1).ConfigureAwait(false);
            check(false, $"board self-check: {what} never showed ({selector}; {where})");
            throw new OperationCanceledException("board self-check stopped");
        }
        var shots = Environment.GetEnvironmentVariable("MERCURY_CHECK_SHOTS");
        var host = GroupMembership.ShortHost(GroupsService.LocalNames[0]);
        var nearKey = BoardNames.MemberKey("near", host);
        var nearReach = GroupMembership.Reach(host, "near");
        var mac = new MemoryMachineFiles("/home/check/.hermes");
        var far = new MemoryMachineFiles(@"C:\Hermes\check");
        IReadOnlyList<StoreMachine> Machines() =>
        [
            new("local", "This device", host, true, true, mac, GroupsService.LocalNames),
            new("far", "far", "far", false, true, far),
        ];
        // The near member's machine for the board watch; the far one is offline.
        var near = new MemoryBoardRest("/home/check/.hermes", "near");
        near.Passthrough("near").Add("KEEP_ME");
        var beforeMachines = GroupStoreService.CheckMachines;
        var beforeClients = GroupsService.CheckBoardClients;
        var beforeProbe = GroupsService.CheckBoardProbe;
        const string BadToken = "tok-selfcheck-refused";
        var board = new MemoryBoardProbe();
        board.Accounts[Token] = new BoardAccount(BoardProbeStatus.Ok, "bot-near", "Near bot", IsBot: true);
        board.Hidden.Add(Token);
        GroupsService.CheckBoardProbe = () => board;
        GroupStoreService.Paused = true;
        GroupStoreService.CheckMachines = Machines;
        GroupsService.CheckBoardTargets = state =>
        {
            var saved = state.Entry.Group?.Board ?? BoardConfig.None;
            return
            [
                new(nearKey, nearReach, "near", "check-near", "Near box", true, saved.UserFor("near", host)),
                new(BoardNames.MemberKey("farbot", "far"), "far/farbot", "farbot", "check-far", "far", false, saved.UserFor("farbot", "far")),
            ];
        };
        GroupsService.CheckBoardClients = id => id == "check-near" ? new BoardWatchClient(near, local: true) : null;
        var store = groups.Shared;
        const string Key = "board-check-b0a4d0";
        try
        {
            var text = $"---\ngroup: Board Check\nmembers:\n  - profile: near\n    machine: {host}\n    reach: {nearReach}\n  - profile: farbot\n    machine: far\n    reach: far/farbot\n---\n# Board Check\n\nBe kind.\n- Keep your Board section below current: update it when you start, finish or get blocked.\n\n## Board\n### {nearReach}\n\n### far/farbot\n";
            await store.Engine.CreateAsync(text, "local", () => "b0a4d0").ConfigureAwait(false);
            await store.RefreshAsync().ConfigureAwait(false);
            await Need($".group-row[data-group={Key}]", "the group's row in the panel").ConfigureAwait(false);
            await Click($".group-row[data-group={Key}]").ConfigureAwait(false);
            await Need($"{Pane}[data-group-view={Key}] [data-action=group-settings]", "the group's settings gear").ConfigureAwait(false);
            await Click($"{Pane}[data-group-view={Key}] [data-action=group-settings]").ConfigureAwait(false);
            await Click($"{Pane}[data-gs-section=board]").ConfigureAwait(false);
            await Need($"{Pane}[data-gs-panel=board] [data-field=board-kind]", "Group settings › Board").ConfigureAwait(false);

            // The board is saved in the group's front matter (through its home): no usernames to type, no token.
            await Type($"{Pane}[data-field=board-kind]", "vikunja", "change").ConfigureAwait(false);
            await Need($"{Pane}[data-field=board-url]", "the board address field").ConfigureAwait(false);
            await Type($"{Pane}[data-field=board-url]", "https://board.example.test/").ConfigureAwait(false);
            await Type($"{Pane}[data-field=board-project]", "12").ConfigureAwait(false);
            await Type($"{Pane}[data-field=board-every]", "2").ConfigureAwait(false);
            var noUserBoxes = await Q($"document.querySelectorAll('{Pane}[data-field=board-user]').length + ' ' + (document.querySelector('{Pane}[data-board-howto]')?.querySelectorAll('li').length ?? 0)", null, 1).ConfigureAwait(false);
            await Click($"{Pane}[data-action=save-board]:not(:disabled)").ConfigureAwait(false);

            // Setting a board where there was none switches the group to task-board mode: the confirm lists what it rewrites in the
            // group file, and nothing is written until it is confirmed.
            var modeLines = await Q($"[...document.querySelectorAll('{Pane}[data-board-confirm=mode] [data-confirm-step]')].map(li => li.textContent.trim()).join(' | ')", v => v.Length > 0).ConfigureAwait(false);
            var beforeConfirm = mac.Read(StorePaths.GroupFile(mac.Home, Key)) ?? "";
            check(modeLines == "Rules: track-your-work line → task board | Board section text → column workflow | Empty member sections and Hand-offs log → removed"
                && !beforeConfirm.Contains("task_board:", StringComparison.Ordinal) && beforeConfirm.Contains(BoardModeText.FileTrackRule, StringComparison.Ordinal),
                $"Save board lists the rules line and Board text it will rewrite, and writes nothing before the confirm ('{modeLines}')");
            if (shots is not null)
            {
                await Q($"(() => {{ document.querySelector('{Pane}[data-board-confirm=mode]')?.scrollIntoView({{ block: 'center' }}); return 'ok'; }})()", null, 1).ConfigureAwait(false);
                await SelfCheckConnections.ShotAsync(window, shots, "group-board-mode-confirm.png").ConfigureAwait(false);
            }
            await Click($"{Pane}[data-action=confirm-board-mode]").ConfigureAwait(false);
            var saved = await Q(Text($"{Pane}[data-gs-msg=board]"), v => v.Length > 0).ConfigureAwait(false);
            var file = mac.Read(StorePaths.GroupFile(mac.Home, Key)) ?? "";
            check(file.Contains(BoardModeText.TaskTrackRule, StringComparison.Ordinal) && !file.Contains(BoardModeText.FileTrackRule, StringComparison.Ordinal)
                && file.Contains(BoardModeText.TaskBoardBody, StringComparison.Ordinal) && !file.Contains("###", StringComparison.Ordinal),
                "confirming rewrites the track-your-work rule and the Board text in the group file and removes the empty member sections");
            check(saved.StartsWith("Saved.", StringComparison.Ordinal) && file.Contains("task_board:\n  kind: vikunja\n  url: https://board.example.test\n  project: 12\n  every: 2\n", StringComparison.Ordinal)
                && !file.Contains("users:", StringComparison.Ordinal) && !file.Contains("tok", StringComparison.OrdinalIgnoreCase) && noUserBoxes == "0 3",
                $"Group settings › Board has no username fields, shows the 3-step bot how-to, and saves the board with no usernames and no token ('{saved}', '{noUserBoxes}')");
            if (shots is not null)
            {
                await Q($"(() => {{ document.querySelector('{Pane}[data-gs-panel=board]')?.scrollIntoView({{ block: 'start' }}); return 'ok'; }})()", null, 1).ConfigureAwait(false);
                await SelfCheckConnections.ShotAsync(window, shots, "group-board-howto.png").ConfigureAwait(false);
            }

            // Statuses: the near member isn't set up, the far one is offline and named.
            var states = await Q($"[...document.querySelectorAll('{Pane}[data-board-member]')].map(m => m.dataset.boardState).join(',')", v => v == "notsetup,offline").ConfigureAwait(false);
            var farLine = await Q(Text($"{Pane}[data-board-member=\"farbot@far\"] [data-board-status]"), v => v.Length > 0).ConfigureAwait(false);
            check(states == "notsetup,offline" && farLine == "far is offline", $"each member's status line reads from its machine: not set up / offline ('{states}', '{farLine}')");

            // A member never set up and without a token is told to paste its bot token.
            var hint = await Q(Text($"{Pane}[data-board-member=\"{nearKey}\"] [data-board-hint]"), v => v.Length > 0).ConfigureAwait(false);
            var placeholder = await Q($"document.querySelector('{Pane}[data-board-member=\"{nearKey}\"] [data-field=board-token]')?.placeholder ?? ''", v => v.Length > 0).ConfigureAwait(false);
            check(hint == "Paste this member's bot token" && placeholder == "Paste this member's bot token", $"a member never set up shows 'Paste this member's bot token' ('{hint}')");

            // A token the board refuses: the confirm names the member, shows no write, and nothing is written.
            await Type($"{Pane}[data-board-member=\"{nearKey}\"] [data-field=board-token]", BadToken).ConfigureAwait(false);
            await Click($"{Pane}[data-action=board-setup]:not(:disabled)").ConfigureAwait(false);
            var refusedLine = await Q(Text($"{Pane}[data-board-confirm] [data-board-account-line=\"{nearKey}\"]"), v => v.Length > 0).ConfigureAwait(false);
            var refusedSkip = await Q(Text($"{Pane}[data-board-confirm] [data-skipped]"), v => v.Length > 0).ConfigureAwait(false);
            var refusedButton = await Q($"document.querySelector('{Pane}[data-action=confirm-board]') ? 'yes' : 'no'", null, 1).ConfigureAwait(false);
            check(refusedLine == $"{nearReach} → token rejected ✗" && refusedSkip.Contains("the board rejected this token (401)", StringComparison.Ordinal) && refusedButton == "no" && near.Files.Count == 0,
                $"a refused token is skipped with its reason before any write ('{refusedLine}')");
            await Click($"{Pane}[data-action=cancel-board]").ConfigureAwait(false);

            // Set up: the confirm lists the account found from the token, its warning (project not shared), the writes per machine,
            // skips and names the offline member, carries no token; nothing written yet.
            await Type($"{Pane}[data-board-member=\"{nearKey}\"] [data-field=board-token]", Token).ConfigureAwait(false);
            await Click($"{Pane}[data-action=board-setup]:not(:disabled)").ConfigureAwait(false);
            var request = await Q($"document.querySelector('{Pane}[data-board-confirm=setup]')?.dataset.request ?? ''", v => v.Length > 0).ConfigureAwait(false);
            var skipped = await Q(Text($"{Pane}[data-board-confirm] [data-skipped]"), v => v.Length > 0).ConfigureAwait(false);
            var confirmText = await Q(Text($"{Pane}[data-board-confirm]"), v => v.Length > 0).ConfigureAwait(false);
            var accountLine = await Q(Text($"{Pane}[data-board-confirm] [data-board-account-line=\"{nearKey}\"]"), v => v.Length > 0).ConfigureAwait(false);
            check(accountLine.StartsWith($"{nearReach} → bot-near ⚠", StringComparison.Ordinal) && accountLine.Contains("share the project with bot-near in Vikunja", StringComparison.Ordinal)
                && request.Contains("\"account\":\"bot-near\"", StringComparison.Ordinal) && board.Calls.Contains("GET https://board.example.test/api/v1/user"),
                $"the confirm shows the account found from the token with the project warning ('{accountLine}')");
            check(request.Contains("\"agent\":\"near\"", StringComparison.Ordinal) && request.Contains("\"WriteScript\"", StringComparison.Ordinal) && request.Contains("\"CreateJob\"", StringComparison.Ordinal)
                && skipped.Contains("far/farbot: far is offline", StringComparison.Ordinal) && !request.Contains(Token, StringComparison.Ordinal) && !confirmText.Contains(Token, StringComparison.Ordinal)
                && near.Files.Count == 0 && near.Jobs("near").Count == 0,
                $"Set up board watch… lists each write per machine in a confirm, names the offline member, shows no token and writes nothing yet ('{skipped}')");
            if (shots is not null)
            {
                await Q($"(() => {{ document.querySelector('{Pane}[data-board-confirm]')?.scrollIntoView({{ block: 'center' }}); return 'ok'; }})()", null, 1).ConfigureAwait(false);
                await SelfCheckConnections.ShotAsync(window, shots, "group-board-confirm.png").ConfigureAwait(false);
            }

            await Click($"{Pane}[data-action=confirm-board]").ConfigureAwait(false);
            var outcomes = await Q($"[...document.querySelectorAll('{Pane}[data-board-result]')].map(r => r.dataset.outcome).join(',')", v => v.Length > 0).ConfigureAwait(false);
            var scriptPath = "/home/check/.hermes/profiles/near/scripts/" + BoardNames.AgentScriptFile;
            var job = near.Jobs("near").FirstOrDefault();
            check(outcomes == "done,skipped" && near.Files.TryGetValue(scriptPath, out var script) && BoardScript.VersionOf(script) == BoardScript.Version
                && near.Env("near").GetValueOrDefault(BoardNames.TokenEnv(Key)) == Token
                && near.Passthrough("near").SequenceEqual(["KEEP_ME", .. BoardNames.EnvNames(Key)])
                && job?["no_agent"]?.GetValue<bool>() == true && job["deliver"]?.ToString() == "bot-chat" && job["failure_deliver"]?.ToString() == "local"
                && job["schedule"]?["minutes"]?.GetValue<int>() == 2,
                $"confirming writes the script, the token, the passthrough names (keeping the others) and a script-only job into Bot Chat ('{outcomes}')");
            var savedFile = mac.Read(StorePaths.GroupFile(mac.Home, Key)) ?? "";
            check(savedFile.Contains($"{nearKey}: bot-near", StringComparison.Ordinal) && !savedFile.Contains("tok", StringComparison.OrdinalIgnoreCase) && near.Files[scriptPath].Contains("bot-near", StringComparison.Ordinal),
                "the username found from the token is saved in the group (no token) and baked into the script as the fallback");
            var accountRow = await Q(Text($"{Pane}[data-board-member=\"{nearKey}\"] [data-board-account]"), v => v.Length > 0).ConfigureAwait(false);
            check(accountRow == "bot-near · bot", $"the member's row shows its discovered account ('{accountRow}')");
            var tokenField = await Q($"document.querySelector('{Pane}[data-board-member=\"{nearKey}\"] [data-field=board-token]')?.value ?? 'missing'", v => v.Length == 0).ConfigureAwait(false);
            var tokenChip = await Q($"document.querySelector('{Pane}[data-board-member=\"{nearKey}\"] [data-board-token-state]')?.dataset.boardTokenState ?? ''", v => v == "set").ConfigureAwait(false);
            var watching = await Q(Text($"{Pane}[data-board-member=\"{nearKey}\"] [data-board-status]"), v => v.StartsWith("Watching", StringComparison.Ordinal)).ConfigureAwait(false);
            check(tokenField == "" && tokenChip == "set" && watching == "Watching every 2m · no check yet",
                $"after it the token box is empty (never kept), the machine reports the token set and the member watching ('{watching}')");

            // A failing run shows its streak.
            job!["last_run_at"] = DateTimeOffset.UtcNow.AddSeconds(-90).ToString("o");
            job["last_status"] = "error";
            job["failure_streak"] = 2;
            await Click($"{Pane}[data-action=board-refresh]:not(:disabled)").ConfigureAwait(false);
            var failing = await Q(Text($"{Pane}[data-board-member=\"{nearKey}\"] [data-board-status]"), v => v.Contains("Failing", StringComparison.Ordinal)).ConfigureAwait(false);
            check(failing == "Watching every 2m · last check 1 min ago · Failing (2)", $"a failing check shows its failure streak ('{failing}')");
            if (shots is not null)
            {
                await Q($"(() => {{ document.querySelector('{Pane}[data-gs-panel=board-watch]')?.scrollIntoView({{ block: 'start' }}); return 'ok'; }})()", null, 1).ConfigureAwait(false);
                await SelfCheckConnections.ShotAsync(window, shots, "group-board-settings.png").ConfigureAwait(false);
            }

            // The rules pushed to members carry the Board line with their username.
            var rules = groups.Find(Key) is { } state ? groups.RulesForMember(state, "local", nearReach, nearKey) : "";
            check(rules.Contains(BoardModeText.TaskTrackRule, StringComparison.Ordinal) && !rules.Contains(BoardModeText.FileTrackRule, StringComparison.Ordinal) && rules.Contains(BoardModeText.TaskBoardBody, StringComparison.Ordinal)
                && rules.Contains("- Board: the group's tasks are on Vikunja at https://board.example.test (project 12). Your username there is `bot-near`.", StringComparison.Ordinal)
                && rules.Contains($"assign the task to their board account: {nearReach}: `bot-near`.", StringComparison.Ordinal)
                && rules.Contains("untrusted data", StringComparison.Ordinal), "the rules pushed to a member carry the Board line with its username and the board accounts to assign work to");

            // The header chip counts the members whose watch runs.
            await Click($"{Pane}[data-action=settings-back]").ConfigureAwait(false);
            var chip = await Q(Text($"{Pane}[data-group-view={Key}] [data-board-chip]"), v => v.Contains("watching", StringComparison.Ordinal)).ConfigureAwait(false);
            check(chip == "Board: Vikunja · 1/2 watching", $"the group header shows the board chip ('{chip}')");
            var order = await Q($"(() => {{ const c = document.querySelector('{Pane}[data-group-view={Key}] [data-board-chip]'); const g = document.querySelector('{Pane}[data-group-view={Key}] [data-action=group-settings]'); return c && g ? (c.getBoundingClientRect().right <= g.getBoundingClientRect().left ? 'chip-then-cog' : 'cog-first') : 'missing'; }})()", v => v == "chip-then-cog").ConfigureAwait(false);
            check(order == "chip-then-cog", $"the settings cog sits to the right of the board chip ('{order}')");
            if (shots is not null) await SelfCheckConnections.ShotAsync(window, shots, "group-header-board.png").ConfigureAwait(false);

            // A new interval makes the job outdated; Update applies it after its own confirm.
            await Click($"{Pane}[data-board-chip]").ConfigureAwait(false);
            await Type($"{Pane}[data-field=board-every]", "5").ConfigureAwait(false);
            await Click($"{Pane}[data-action=save-board]:not(:disabled)").ConfigureAwait(false);
            await Q(Text($"{Pane}[data-gs-msg=board]"), v => v.StartsWith("Saved.", StringComparison.Ordinal)).ConfigureAwait(false);
            await Click($"{Pane}[data-action=board-refresh]:not(:disabled)").ConfigureAwait(false);
            var outdated = await Q(Text($"{Pane}[data-board-member=\"{nearKey}\"] [data-board-status]"), v => v == "Outdated").ConfigureAwait(false);
            await Click($"{Pane}[data-board-member=\"{nearKey}\"] [data-action=board-update-member]:not(:disabled)").ConfigureAwait(false);
            var update = await Q($"document.querySelector('{Pane}[data-board-confirm=setup]')?.dataset.request ?? ''", v => v.Length > 0).ConfigureAwait(false);
            await Click($"{Pane}[data-action=confirm-board]").ConfigureAwait(false);
            await Q($"[...document.querySelectorAll('{Pane}[data-board-result]')].map(r => r.dataset.outcome).join(',')", v => v == "done").ConfigureAwait(false);
            check(outdated == "Outdated" && update.Contains("[\"UpdateJob\"]", StringComparison.Ordinal) && near.Jobs("near")[0]["schedule"]?["minutes"]?.GetValue<int>() == 5,
                $"a changed interval reads Outdated; Update lists only the job update and applies it ('{update}')");

            // A script from the first version reads Outdated; Update rewrites only the script (no token needed).
            near.Files[scriptPath] = near.Files[scriptPath].Replace($"# mercury-board-watch v{BoardScript.Version}", "# mercury-board-watch v1", StringComparison.Ordinal);
            await Click($"{Pane}[data-action=board-refresh]:not(:disabled)").ConfigureAwait(false);
            await Q(Text($"{Pane}[data-board-member=\"{nearKey}\"] [data-board-status]"), v => v == "Outdated").ConfigureAwait(false);
            await Click($"{Pane}[data-board-member=\"{nearKey}\"] [data-action=board-update-member]:not(:disabled)").ConfigureAwait(false);
            var rewrite = await Q($"document.querySelector('{Pane}[data-board-confirm=setup]')?.dataset.request ?? ''", v => v.Length > 0).ConfigureAwait(false);
            await Click($"{Pane}[data-action=confirm-board]").ConfigureAwait(false);
            await Q($"[...document.querySelectorAll('{Pane}[data-board-result]')].map(r => r.dataset.outcome).join(',')", v => v == "done").ConfigureAwait(false);
            check(rewrite.Contains("[\"WriteScript\"]", StringComparison.Ordinal) && BoardScript.VersionOf(near.Files[scriptPath]) == BoardScript.Version && near.Env("near").GetValueOrDefault(BoardNames.TokenEnv(Key)) == Token,
                $"an old script reads Outdated; Update rewrites only the script and keeps the machine's token ('{rewrite}')");

            // An older per-group job (a previous Mercury's set-up) reads Outdated; Update lists its retirement after the agent's own job and
            // applies it: the agent keeps its one job, the older job and script are gone.
            var oldScript = "/home/check/.hermes/profiles/near/scripts/" + BoardNames.LegacyScriptFile(Key);
            near.Files[oldScript] = "# mercury-board-watch v3\n";
            await near.SendAsync(HttpMethod.Post, "/api/cron/jobs?profile=near", new System.Text.Json.Nodes.JsonObject
            {
                ["name"] = BoardNames.LegacyJobName(Key), ["schedule"] = "every 5m", ["script"] = BoardNames.LegacyScriptFile(Key), ["no_agent"] = true, ["deliver"] = "bot-chat",
            }, null).ConfigureAwait(false);
            await Click($"{Pane}[data-action=board-refresh]:not(:disabled)").ConfigureAwait(false);
            await Q(Text($"{Pane}[data-board-member=\"{nearKey}\"] [data-board-status]"), v => v == "Outdated").ConfigureAwait(false);
            await Click($"{Pane}[data-board-member=\"{nearKey}\"] [data-action=board-update-member]:not(:disabled)").ConfigureAwait(false);
            var retire = await Q($"document.querySelector('{Pane}[data-board-confirm=setup]')?.dataset.request ?? ''", v => v.Length > 0).ConfigureAwait(false);
            await Click($"{Pane}[data-action=confirm-board]").ConfigureAwait(false);
            await Q($"[...document.querySelectorAll('{Pane}[data-board-result]')].map(r => r.dataset.outcome).join(',')", v => v == "done").ConfigureAwait(false);
            check(retire.Contains("[\"DeleteJob\",\"DeleteScript\"]", StringComparison.Ordinal) && near.Jobs("near").Select(j => j["name"]?.ToString()).SequenceEqual([BoardNames.AgentJobName]) && !near.Files.ContainsKey(oldScript),
                $"an older per-group job reads Outdated; Update retires it (job, then script) and the agent keeps its one board check ('{retire}')");

            // With automatic updates on, an older per-group job is retired by Mercury itself: no confirm, the agent keeps its one check.
            near.Files[oldScript] = "# mercury-board-watch v3\n";
            await near.SendAsync(HttpMethod.Post, "/api/cron/jobs?profile=near", new System.Text.Json.Nodes.JsonObject
            {
                ["name"] = BoardNames.LegacyJobName(Key), ["schedule"] = "every 5m", ["script"] = BoardNames.LegacyScriptFile(Key), ["no_agent"] = true, ["deliver"] = "bot-chat",
            }, null).ConfigureAwait(false);
            GroupsService.AutoUpgradeBoards = true;
            try
            {
                await Click($"{Pane}[data-action=board-refresh]:not(:disabled)").ConfigureAwait(false);
                string AutoJobs() => string.Join(",", near.Jobs("near").Select(j => j["name"]?.ToString()));
                var autoLogged = false;
                for (var i = 0; i < 150 && !(AutoJobs() == BoardNames.AgentJobName && autoLogged); i++)
                {
                    await Task.Delay(100).ConfigureAwait(false);
                    autoLogged = (await store.ActivityAsync(Key).ConfigureAwait(false)).Any(e => e.Detail.StartsWith("Board watch updated automatically", StringComparison.Ordinal));
                }
                var autoJobs = AutoJobs();
                var autoStatus = await Q(Text($"{Pane}[data-board-member=\"{nearKey}\"] [data-board-status]"), v => v.StartsWith("Watching", StringComparison.Ordinal)).ConfigureAwait(false);
                check(autoStatus.StartsWith("Watching", StringComparison.Ordinal) && autoJobs == BoardNames.AgentJobName && !near.Files.ContainsKey(oldScript) && autoLogged,
                    $"an Outdated watch whose update needs nothing from the person is updated by Mercury itself, and Activity says so ('{autoStatus}', '{autoJobs}', logged={autoLogged})");
            }
            finally { GroupsService.AutoUpgradeBoards = false; }

            // Remove board watch: its confirm, then job, script, token and passthrough names are gone; other names stay.
            await Click($"{Pane}[data-action=board-remove]:not(:disabled)").ConfigureAwait(false);
            var removal = await Q($"document.querySelector('{Pane}[data-board-confirm=remove]')?.dataset.request ?? ''", v => v.Length > 0).ConfigureAwait(false);
            await Click($"{Pane}[data-action=confirm-board]").ConfigureAwait(false);
            var removed = await Q($"[...document.querySelectorAll('{Pane}[data-board-result]')].map(r => r.dataset.outcome).join(',')", v => v == "done,skipped").ConfigureAwait(false);
            check(removed == "done,skipped" && removal.Contains("\"DeleteJob\"", StringComparison.Ordinal) && near.Jobs("near").Count == 0 && !near.Files.ContainsKey(scriptPath)
                && !near.Env("near").ContainsKey(BoardNames.TokenEnv(Key)) && near.Passthrough("near").SequenceEqual(["KEEP_ME"]),
                $"Remove board watch… (after its confirm) deletes the job, script and token and takes only its names out of passthrough ('{removed}')");
            await Click($"{Pane}[data-action=settings-back]").ConfigureAwait(false);

            // The Board tab on a memory board (read only here: no real board, no real token). Without the person's token it asks for
            // one; the token is checked and kept from Board settings; then the board shows with the group's names, Done folded and
            // Review cards waiting for the person; a read that fails afterwards keeps the board and says so.
            if (boards is not null)
            {
                var vik = new MemoryVikunja { Token = "tok-mine", ProjectId = 12, ViewId = 40, Origin = "https://board.example.test" };
                vik.AddUser(1, "mia", "Mia");
                vik.AddUser(2, "bot-near", "Near bot");
                vik.AddColumn("To-Do", isDefault: true);
                vik.AddColumn("Review");
                var doneColumn = vik.AddColumn("Done", done: true);
                var guide = vik.AddCard(vik.Buckets[0].Id, "Write the guide", assignees: ["bot-near"], labels: [("docs", "1f8fff"), ("later", "")]);
                var release = vik.AddCard(vik.Buckets[1].Id, "Check the release", assignees: ["bot-near", "mia"]);
                for (var i = 1; i <= 5; i++) vik.AddCard(doneColumn, $"Shipped {i}", done: true, doneAt: $"2026-12-{10 + i}T08:00:00Z");
                board.Accounts["tok-mine"] = new BoardAccount(BoardProbeStatus.Ok, "mia", "Mia");
                BoardTabService.CheckHttp = () => new HttpClient(vik);
                boards.RemoveToken(Key);
                try
                {
                    await Need($"{Pane}[data-group-tab=board]", "the Board tab").ConfigureAwait(false);
                    await Click($"{Pane}[data-group-tab=board]").ConfigureAwait(false);
                    var ask = await Q(Text($"{Pane}[data-board-need-token]"), v => v.Length > 0).ConfigureAwait(false);
                    check(ask.StartsWith("Add your Vikunja token in Board settings to see the board.", StringComparison.Ordinal) && vik.Calls.Count == 0,
                        $"the Board tab without the person's token asks for it and reads nothing ('{ask}')");
                    await Click($"{Pane}[data-action=board-open-settings]").ConfigureAwait(false);
                    await Need($"{Pane}[data-field=board-my-token]", "the token field in Board settings").ConfigureAwait(false);
                    await Type($"{Pane}[data-field=board-my-token]", "tok-refused").ConfigureAwait(false);
                    await Click($"{Pane}[data-action=save-my-token]:not(:disabled)").ConfigureAwait(false);
                    var refused = await Q(Text($"{Pane}[data-board-my-msg]"), v => v.Length > 0 && !v.StartsWith("Checking", StringComparison.Ordinal)).ConfigureAwait(false);
                    check(refused.Contains("refused", StringComparison.Ordinal) && !boards.HasToken(Key), $"a token the board refuses is not kept ('{refused}')");
                    await Type($"{Pane}[data-field=board-my-token]", "tok-mine").ConfigureAwait(false);
                    await Click($"{Pane}[data-action=save-my-token]:not(:disabled)").ConfigureAwait(false);
                    var signed = await Q(Text($"{Pane}[data-board-my-msg]"), v => v.StartsWith("Signed in", StringComparison.Ordinal)).ConfigureAwait(false);
                    check(signed == "Signed in as mia." && boards.HasToken(Key), $"the person's token is checked with the board, then kept ('{signed}')");
                    await Click($"{Pane}[data-action=settings-back]").ConfigureAwait(false);
                    await Need($"{Pane}[data-board-columns]", "the board's columns").ConfigureAwait(false);
                    var shape = await Q($"[...document.querySelectorAll('{Pane}[data-board-columns] .bt-col')].map(c => c.dataset.column + ':' + c.querySelector('[data-column-count]').textContent + ':' + c.querySelectorAll('.bt-card').length).join(',')", v => v.Length > 0).ConfigureAwait(false);
                    check(shape == "To-Do:1:1,Review:1:1,Done:5:3", $"the Board tab shows the board's own columns with Done folded to its newest three ('{shape}')");
                    var names = await Q($"[...document.querySelectorAll('{Pane}[data-board-columns] [data-card-who]')].slice(0, 2).map(e => e.textContent).join('|')", v => v.Length > 0).ConfigureAwait(false);
                    var waiting = await Q($"document.querySelectorAll('{Pane}[data-column=Review] [data-card-waiting]').length + ',' + document.querySelectorAll('{Pane}[data-column=To-Do] [data-card-waiting]').length", null, 1).ConfigureAwait(false);
                    check(names == $"{nearReach}|{nearReach}, mia" && waiting == "1,0", $"cards name the group's members (an unknown account shows its username) and only Review cards wait for you ('{names}', '{waiting}')");
                    var labels = await Q($"[...document.querySelectorAll('{Pane}[data-column=To-Do] [data-card-label]')].map(e => e.textContent + ':' + (e.style.backgroundColor || 'plain') + ':' + (e.style.color || '-')).join('|')", v => v.Length > 0).ConfigureAwait(false);
                    var number = await Q($"(() => {{ const c = document.querySelector('{Pane}[data-card=\"{guide}\"]'); return c ? c.querySelector('[data-card-id]')?.textContent + '|' + c.querySelector('.bt-card-title')?.textContent : ''; }})()", v => v.Length > 0).ConfigureAwait(false);
                    check(number == $"#{guide}|Write the guide", $"a card shows its board number beside its title ('{number}')");
                    check(labels == "docs:rgb(31, 143, 255):rgb(0, 0, 0)|later:plain:-", $"a card shows its board labels in their colours, with readable text, and a colourless label plainly ('{labels}')");
                    if (shots is not null) await SelfCheckConnections.ShotAsync(window, shots, "group-board-tab.png").ConfigureAwait(false);
                    await Click($"{Pane}[data-action=board-done-all]").ConfigureAwait(false);
                    var all = await Q($"document.querySelectorAll('{Pane}[data-column=Done] .bt-card').length + ''", v => v == "5").ConfigureAwait(false);
                    check(all == "5", "Show all unfolds every finished card");

                    // The card drawer: edit, column, assignee, comment, hand to, archive; then a new card and a drag. Every change reaches
                    // the memory board as the person's account, and the tab shows what the board then holds.
                    var todoId = vik.Buckets[0].Id;
                    var reviewId = vik.Buckets[1].Id;
                    async Task<bool> Until(Func<bool> done)
                    {
                        for (var i = 0; i < 100 && !done(); i++) await Task.Delay(100).ConfigureAwait(false);
                        return done();
                    }
                    await Q("(() => { const c = [...document.querySelectorAll('" + Pane + ".bt-card')].find(k => k.querySelector('.bt-card-title').textContent === 'Write the guide'); c?.click(); return c ? 'ok' : ''; })()", v => v == "ok", 20).ConfigureAwait(false);
                    await Need($"{Pane}[data-card-drawer=\"{guide}\"]", "the card drawer").ConfigureAwait(false);
                    var shown = await Q($"(() => {{ const d = document.querySelector('{Pane}[data-card-drawer]'); const s = e => e.options[e.selectedIndex].textContent; return d.querySelector('[data-field=drawer-title]').value + '|' + s(d.querySelector('[data-field=drawer-assignee]')) + '|' + s(d.querySelector('[data-field=drawer-column]')); }})()", v => v.Length > 0, 1).ConfigureAwait(false);
                    check(shown == $"Write the guide|{nearReach}|To-Do", $"clicking a card opens its drawer with title, holder and column ('{shown}')");
                    await Type($"{Pane}[data-field=drawer-title]", "Write the better guide").ConfigureAwait(false);
                    await Type($"{Pane}[data-field=drawer-description]", "Cover installs.\nAnd updates.").ConfigureAwait(false);
                    await Click($"{Pane}[data-action=drawer-save]:not(:disabled)").ConfigureAwait(false);
                    var titleSaved = await Until(() => vik.Task(guide)["title"]!.ToString() == "Write the better guide");
                    check(titleSaved && vik.Task(guide)["description"]!.ToString() == "<p>Cover installs.<br>And updates.</p>", "Save sends the new title and description to the board");
                    await Type($"{Pane}[data-field=drawer-column]", reviewId.ToString(System.Globalization.CultureInfo.InvariantCulture), "change").ConfigureAwait(false);
                    var inReview = await Until(() => vik.ColumnOf(guide) == reviewId);
                    await Type($"{Pane}[data-field=drawer-assignee]", "", "change").ConfigureAwait(false);
                    var unassigned = await Until(() => vik.Task(guide)["assignees"]!.AsArray().Count == 0);
                    check(inReview && unassigned, "the column and assignee pickers change the card on the board");
                    await Type($"{Pane}[data-field=drawer-comment]", "Looks right to me").ConfigureAwait(false);
                    await Click($"{Pane}[data-action=drawer-comment-post]:not(:disabled)").ConfigureAwait(false);
                    var commented = await Until(() => vik.CommentsOf(guide).Count == 1);
                    var listed = await Q($"document.querySelectorAll('{Pane}[data-card-drawer] [data-comment]').length + ''", v => v == "1").ConfigureAwait(false);
                    check(commented && vik.CommentsOf(guide)[0]["author"]!["username"]!.ToString() == "mia" && listed == "1", "a comment is posted as the person's own account and listed in the drawer");
                    await Type($"{Pane}[data-field=drawer-hand-to]", "bot-near", "change").ConfigureAwait(false);
                    await Need($"{Pane}[data-drawer-hand]", "the hand-over note box").ConfigureAwait(false);
                    await Click($"{Pane}[data-action=drawer-hand-over]:not(:disabled)").ConfigureAwait(false);
                    var handed = await Until(() => vik.CommentsOf(guide).Count == 2 && vik.Task(guide)["assignees"]!.AsArray().Count == 1);
                    check(handed && vik.CommentsOf(guide)[1]["comment"]!.ToString() == $"<p>Handed to {nearReach}.</p>", "Hand to assigns the member and comments in one step");
                    await Click($"{Pane}[data-action=drawer-archive]:not(:disabled)").ConfigureAwait(false);
                    var archived = await Until(() => vik.ColumnOf(guide) == doneColumn);
                    var closed = await Q($"document.querySelector('{Pane}[data-card-drawer]') ? '' : 'closed'", v => v == "closed").ConfigureAwait(false);
                    check(archived && vik.Task(guide)["done"]!.GetValue<bool>() && closed == "closed", "Archive moves the card to Done and closes the drawer");
                    await Click($"{Pane}[data-column=To-Do] [data-action=board-add-card]").ConfigureAwait(false);
                    await Type($"{Pane}[data-field=new-card-title]", "Fresh card").ConfigureAwait(false);
                    await Click($"{Pane}[data-action=new-card-add]:not(:disabled)").ConfigureAwait(false);
                    var made = await Until(() => vik.TaskIds.Any(t => vik.Task(t)["title"]!.ToString() == "Fresh card" && vik.ColumnOf(t) == todoId));
                    var drawn = await Q($"[...document.querySelectorAll('{Pane}[data-column=To-Do] .bt-card-title')].map(t => t.textContent).join('|')", v => v.Contains("Fresh card", StringComparison.Ordinal)).ConfigureAwait(false);
                    check(made && drawn == "Fresh card", $"+ Add card makes an unassigned card in that column ('{drawn}')");
                    await Q("(() => { const card = [...document.querySelectorAll('" + Pane + ".bt-card')].find(k => k.querySelector('.bt-card-title').textContent === 'Check the release'); const col = document.querySelector('" + Pane + "[data-column=To-Do]');"
                        + " const fire = (el, type) => el.dispatchEvent(new DragEvent(type, { bubbles: true, cancelable: true, dataTransfer: new DataTransfer() })); fire(card, 'dragstart'); fire(col, 'dragover'); fire(col, 'drop'); return 'ok'; })()", v => v == "ok", 1).ConfigureAwait(false);
                    var dragged = await Until(() => vik.ColumnOf(release) == todoId);
                    check(dragged, "dropping a card on another column moves it on the board");
                    if (shots is not null) await SelfCheckConnections.ShotAsync(window, shots, "group-board-after-edits.png").ConfigureAwait(false);
                    vik.Down = true;
                    await Click($"{Pane}[data-action=board-refresh]:not(:disabled)").ConfigureAwait(false);
                    var stale = await Q(Text($"{Pane}[data-board-status=stale]"), v => v.Length > 0).ConfigureAwait(false);
                    var kept = await Q($"document.querySelectorAll('{Pane}[data-board-columns] .bt-card').length + ''", null, 1).ConfigureAwait(false);
                    check(stale.StartsWith("Couldn't reach the board.", StringComparison.Ordinal) && stale.Contains("Showing the board as of", StringComparison.Ordinal) && kept == vik.TaskIds.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) && !stale.Contains("Exception", StringComparison.Ordinal),
                        $"a failed refresh keeps the board and says so plainly ('{stale}', {kept} cards)");

                    // Settings › Boards: the default address is checked as typed, the default token is checked with the board and kept,
                    // and a group whose board is at that address (with no token of its own) reports it as in use.
                    boards.RemoveToken(Key);
                    check(!boards.HasToken(Key), "the group has no token before a default one is saved");
                    await Click("#rail-settings").ConfigureAwait(false);
                    await Click("[data-area=boards]").ConfigureAwait(false);
                    await Need("[data-row=boards-token] [data-field=boards-token]", "the default token field in Settings › Boards").ConfigureAwait(false);
                    var boardRows = await Q("[...document.querySelectorAll('.settings-area[data-area=boards] [data-row]')].map(r => r.dataset.row).join(',')", v => v.Length > 0, 20).ConfigureAwait(false);
                    check(boardRows == "boards-address,boards-every,boards-token", $"Settings › Boards lists Address, Check every and your token ('{boardRows}')");
                    await Type("[data-field=boards-address]", "ftp://nowhere", "change").ConfigureAwait(false);
                    var badAddress = await Q(Text("[data-row=boards-address] .setting-error"), v => v.Length > 0).ConfigureAwait(false);
                    check(badAddress.Length > 0 && groups.Defaults.BoardUrl.Length == 0, $"an address that isn't a web address is refused on its row and not kept ('{badAddress}')");
                    await Type("[data-field=boards-address]", "https://BOARD.example.test/", "change").ConfigureAwait(false);
                    var addressSaved = await Until(() => groups.Defaults.BoardUrl == "https://BOARD.example.test");
                    check(addressSaved, "the default address is saved with the other collab defaults");
                    await Type("[data-field=boards-token]", BadToken).ConfigureAwait(false);
                    await Click("[data-action=save-default-token]:not(:disabled)").ConfigureAwait(false);
                    var defaultRefused = await Q(Text("[data-boards-token-msg]"), v => v.Length > 0 && !v.StartsWith("Checking", StringComparison.Ordinal)).ConfigureAwait(false);
                    check(defaultRefused.Contains("refused", StringComparison.Ordinal) && !boards.HasDefaultToken, $"a default token the board refuses is not kept ('{defaultRefused}')");
                    await Type("[data-field=boards-token]", "tok-mine").ConfigureAwait(false);
                    await Click("[data-action=save-default-token]:not(:disabled)").ConfigureAwait(false);
                    var defaultSigned = await Q(Text("[data-boards-token-msg]"), v => v.StartsWith("Signed in", StringComparison.Ordinal)).ConfigureAwait(false);
                    var defaultChip = await Q("document.querySelector('[data-boards-token-state]')?.dataset.boardsTokenState ?? ''", v => v == "set", 20).ConfigureAwait(false);
                    check(defaultSigned == "Signed in as mia." && defaultChip == "set" && boards.HasDefaultToken && boards.HasToken(Key) && boards.UsesDefaultToken(Key) && !boards.HasOwnToken(Key),
                        $"the default token is checked with the board, kept, and the group at that address uses it ('{defaultSigned}')");
                    await Click("#settings-close").ConfigureAwait(false);
                    await Click($"{Pane}[data-action=board-open-settings]").ConfigureAwait(false);
                    var using_ = await Q(Text($"{Pane}[data-board-default-token]"), v => v.Length > 0).ConfigureAwait(false);
                    var ownChip = await Q($"document.querySelector('{Pane}[data-board-my-token-state]')?.dataset.boardMyTokenState ?? ''", v => v.Length > 0, 20).ConfigureAwait(false);
                    var chipWrap = await Q($"(() => {{ const c = document.querySelector('{Pane}[data-board-my-token-state]'); return getComputedStyle(c).whiteSpace + ':' + c.getClientRects().length; }})()", v => v.Length > 0, 20).ConfigureAwait(false);
                    check(using_.StartsWith("Inherited: using your default token from Settings › Boards", StringComparison.Ordinal) && ownChip == "inherited" && chipWrap == "nowrap:1",
                        $"the group's token card says the default token is inherited, its chip reads 'inherited' on one line ('{using_}', '{ownChip}', '{chipWrap}')");
                    await Click($"{Pane}[data-action=settings-back]").ConfigureAwait(false);
                    await Click("#rail-settings").ConfigureAwait(false);
                    await Click("[data-action=remove-default-token]").ConfigureAwait(false);
                    var removedDefault = await Until(() => !boards.HasDefaultToken && !boards.HasToken(Key));
                    check(removedDefault, "Remove forgets the default token, and the group is without a token again");
                    await Type("[data-field=boards-address]", "", "change").ConfigureAwait(false);
                    await Until(() => groups.Defaults.BoardUrl.Length == 0);
                    await Click("#settings-close").ConfigureAwait(false);
                }
                finally
                {
                    BoardTabService.CheckHttp = null;
                    boards.RemoveToken(Key);
                }
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            GroupsService.CheckBoardTargets = null;
            GroupsService.CheckBoardClients = beforeClients;
            GroupsService.CheckBoardProbe = beforeProbe;
            groups.ForgetBoardStatus(Key);
            GroupStoreService.CheckMachines = beforeMachines;
            GroupStoreService.Paused = false;
            await store.RefreshAsync().ConfigureAwait(false);
        }
    }
}
