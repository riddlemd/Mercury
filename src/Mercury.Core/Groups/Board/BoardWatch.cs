using System.Text.Json.Nodes;
using Mercury.Core.Gateway;
using Mercury.Core.Groups.Store;

namespace Mercury.Core.Groups.Board;

/// <summary>The group a board watch is for: its store id (names everything on the machines), its name and its board.</summary>
public sealed record BoardGroup(string Id, string Name, BoardConfig Config);

/// <summary>One member's agent: who, on which machine, whether the machine answers, and its board username.</summary>
public sealed record BoardTarget(string Key, string MemberName, string Profile, string HostId, string HostLabel, bool Online, string? BoardUser)
{
    /// <summary>Why the member can't be reached when it isn't online (no agent of that name, not connected); null reads "&lt;machine&gt; is offline".</summary>
    public string? Away { get; init; }
}

public enum BoardStepKind
{
    MakeFolder, WriteScript, SetToken, AddPassthrough, CreateJob, SetFailureDeliver, UpdateJob,
    DeleteJob, DeleteScript, RemoveToken, RemovePassthrough,
}

/// <summary>One write on a member's machine, worded for the confirm. Never holds a token.</summary>
public sealed record BoardStep(BoardStepKind Kind, string Text, string? Path = null, string? JobId = null, IReadOnlyList<string>? Names = null);

/// <summary>What a member's machine would get, or why it is skipped.</summary>
public sealed record BoardMemberPlan(BoardTarget Target, IReadOnlyList<BoardStep> Steps, string? Skipped, string? Home = null,
    BoardAccount? Account = null, IReadOnlyList<string>? Warnings = null)
{
    /// <summary>The member's board account for the confirm: <c>Ada (Studio) → bot-ada ✓</c>, <c>⚠</c> when it carries a warning, or the
    /// saved name when no token was typed.</summary>
    public string Line
    {
        get
        {
            var who = $"{Target.MemberName} ({Target.HostLabel}) → ";
            return Account switch
            {
                { Status: BoardProbeStatus.Rejected } => who + "token rejected ✗",
                { Status: BoardProbeStatus.Unreadable } => who + "token can't read its account ✗",
                { Status: BoardProbeStatus.Unreachable } => who + "board unreachable ✗",
                { Ok: true } a => who + a.Username + (a.IsBot && (Warnings is null || Warnings.Count == 0) ? " ✓" : " ⚠"),
                _ => who + (string.IsNullOrWhiteSpace(Target.BoardUser) ? "no account yet" : Target.BoardUser),
            };
        }
    }
}

/// <summary>A set-up or removal across the group's members, computed from reads only; nothing is written until it is applied.</summary>
public sealed record BoardPlan(IReadOnlyList<BoardMemberPlan> Members, bool Removal)
{
    /// <summary>Why nothing can be planned at all (the board can't be reached); null when the plan stands.</summary>
    public string? Error { get; init; }

    /// <summary>Each member's username as found from its token (key profile@machine).</summary>
    public IReadOnlyDictionary<string, string> Discovered =>
        Members.Where(m => m.Account is { Ok: true, Username: { Length: > 0 } }).ToDictionary(m => m.Target.Key, m => m.Account!.Username!, StringComparer.OrdinalIgnoreCase);

    /// <summary>At least one member's machine would be written.</summary>
    public bool WillWrite => Error is null && Members.Any(m => m.Skipped is null && m.Steps.Count > 0);

    /// <summary>"Bo on Tower: Tower is offline" per skipped member.</summary>
    public IReadOnlyList<string> SkippedNames => [.. Members.Where(m => m.Skipped is not null).Select(m => $"{m.Target.MemberName} on {m.Target.HostLabel}: {m.Skipped}")];

    /// <summary>What a confirm would do, for the page's <c>data-request</c>: per member, machine, agent and step kinds (no token).</summary>
    public string Json() => new JsonArray([.. Members.Select(m => (JsonNode)new JsonObject
    {
        ["machine"] = m.Target.HostLabel, ["agent"] = m.Target.Profile, ["skipped"] = m.Skipped,
        ["account"] = m.Account is { Ok: true } a ? a.Username : null, ["warnings"] = m.Warnings?.Count ?? 0,
        ["steps"] = new JsonArray([.. m.Steps.Select(s => (JsonNode)JsonValue.Create(s.Kind.ToString())!)]),
    })]).ToJsonString();
}

public enum BoardOutcome { Done, NothingToDo, Skipped, Failed }

public sealed record BoardResult(BoardTarget Target, BoardOutcome Outcome, string? Note);

public enum BoardWatchState { NotSetUp, Watching, Failing, Paused, Outdated, Offline, Unknown }

/// <summary>A member's board watch as read from its machine.</summary>
public sealed record BoardMemberStatus(BoardTarget Target, BoardWatchState State, int? EveryMinutes = null, DateTimeOffset? LastRun = null,
    int FailureStreak = 0, bool TokenSet = false, int? ScriptVersion = null, string? Note = null)
{
    /// <summary>The job is on the machine and running (or due to): counted as watching in the header chip.</summary>
    public bool Active => State is BoardWatchState.Watching or BoardWatchState.Failing or BoardWatchState.Outdated;

    /// <summary>One line for the member's row: <c>Watching every 2m · last check 1 min ago · OK</c>, <c>Failing (3)</c>, <c>Not set up</c>…</summary>
    public string Text(DateTimeOffset now) => State switch
    {
        BoardWatchState.Watching or BoardWatchState.Failing =>
            $"Watching every {EveryMinutes}m · " + (LastRun is { } at ? $"last check {StoreText.Ago(at, now)} · " + (State == BoardWatchState.Failing ? $"Failing ({FailureStreak})" : "OK") : "no check yet"),
        BoardWatchState.Paused => "Paused on its machine",
        BoardWatchState.Outdated => "Outdated",
        BoardWatchState.Offline => Note ?? $"{Target.HostLabel} is offline",
        BoardWatchState.Unknown => $"Couldn't read: {Note}",
        _ => "Not set up",
    };
}

/// <summary>
/// Sets up, checks and removes a group's board watch on its members' machines: per member (agent on a machine) a Hermes
/// scheduled job that runs the check script with no agent and delivers its output to the member's Bot Chat. Everything is
/// planned from reads first (the confirm lists each write per machine), then applied member by member; offline members are
/// skipped and named, and one failing member never stops the others. Steps and Hermes facts: <c>docs/board-watch-protocol.md</c>.
/// </summary>
public static class BoardWatch
{
    /// <summary>The job's fields Mercury owns (create body; the update compares and rewrites these).</summary>
    public static JsonObject JobBody(BoardGroup group) => new()
    {
        ["name"] = BoardNames.JobName(group.Id), ["schedule"] = group.Config.Schedule, ["prompt"] = "", ["script"] = BoardNames.ScriptFile(group.Id),
        ["no_agent"] = true, ["deliver"] = "bot-chat", ["wrap_response"] = false,
    };

    private static JsonObject JobUpdates(BoardGroup group)
    {
        var updates = JobBody(group);
        updates.Remove("name");
        updates.Remove("prompt");
        updates["failure_deliver"] = "local";
        return updates;
    }

    // Does the job on the machine still carry what Mercury would write?
    private static bool JobCurrent(JsonObject job, BoardGroup group) =>
        job["schedule"]?["kind"]?.ToString() == "interval" && JsonNumber.Long(job["schedule"]?["minutes"]) == group.Config.EveryMinutes
        && job["script"]?.ToString() == BoardNames.ScriptFile(group.Id)
        && IsTrue(job["no_agent"]) && job["deliver"]?.ToString() == "bot-chat"
        && job["wrap_response"] is JsonValue w && w.GetValueKind() == System.Text.Json.JsonValueKind.False
        && job["failure_deliver"]?.ToString() == "local";

    private static bool IsTrue(JsonNode? node) => node is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.True;

    private static string? Unusable(BoardTarget t, Func<string, BoardWatchClient?> clients, out BoardWatchClient? client)
    {
        client = null;
        if (!t.Online) return t.Away ?? $"{t.HostLabel} is offline";
        client = clients(t.HostId);
        return client is null ? $"{t.HostLabel} isn't connected" : null;
    }

    private static string Why(Exception e) => e is GatewayRpcException rpc ? rpc.Reason : e.Message;

    /// <summary>The writes a set-up would make on each member's machine (reads only). <paramref name="tokens"/> are the bot tokens the
    /// person pasted, by member key. With a <paramref name="probe"/> each pasted token is asked who it is (and whether it can see the
    /// project) before anything else: the account found replaces the saved username, a refused token skips its member, and the
    /// warnings (not a bot, project not shared, one account on two rows) are listed beside the writes.</summary>
    public static async Task<BoardPlan> PlanSetupAsync(BoardGroup group, IReadOnlyList<BoardTarget> targets, IReadOnlyDictionary<string, string> tokens,
        Func<string, BoardWatchClient?> clients, IBoardProbe? probe = null, CancellationToken ct = default)
    {
        var members = new List<BoardMemberPlan>();
        var names = BoardNames.EnvNames(group.Id);
        string? error = null;
        var url = BoardConfig.CleanUrl(group.Config.Url);
        foreach (var original in targets)
        {
            var t = original;
            if (Unusable(t, clients, out var client) is { } why) { members.Add(new(t, [], why)); continue; }
            var typed = tokens.TryGetValue(t.Key, out var token) && token.Trim().Length > 0;
            BoardAccount? account = null;
            var warnings = new List<string>();
            if (typed && probe is not null)
            {
                account = await probe.WhoAsync(url, token!.Trim(), ct).ConfigureAwait(false);
                if (account.Status == BoardProbeStatus.Unreachable)
                {
                    error ??= $"Can't reach the board at {url}: {account.Error}";
                    members.Add(new(t, [], "the board can't be reached", Account: account));
                    continue;
                }
                if (account.Status == BoardProbeStatus.Unreadable)
                {
                    members.Add(new(t, [], "the token works but can't read its own account: give it the user read permission in Vikunja", Account: account));
                    continue;
                }
                if (account.Status == BoardProbeStatus.Rejected)
                {
                    members.Add(new(t, [], $"the board rejected this token ({account.Error?.Replace("HTTP ", "", StringComparison.Ordinal) ?? "401"})", Account: account));
                    continue;
                }
                t = t with { BoardUser = account.Username };
                if (!account.IsBot) warnings.Add($"acts as {account.Username}, not a bot — create a bot in Vikunja Settings → Bots");
                if (group.Config.Project is { Length: > 0 } project && project.Trim().All(char.IsAsciiDigit)
                    && await probe.ProjectAsync(url, token.Trim(), project.Trim(), ct).ConfigureAwait(false) == ProjectAccess.Hidden)
                    warnings.Add($"{account.Username} can't see project {project.Trim()}: share the project with {account.Username} in Vikunja");
            }
            try
            {
                var home = await client!.HomeAsync(t.Profile, ct).ConfigureAwait(false);
                var dir = StorePaths.Join(home, "scripts");
                var path = StorePaths.Join(dir, BoardNames.ScriptFile(group.Id));
                var set = await client.EnvSetAsync(t.Profile, names, ct).ConfigureAwait(false);
                if (!typed && !set.Contains(BoardNames.TokenEnv(group.Id))) { members.Add(new(t, [], "Paste this member's bot token", home, account, warnings)); continue; }
                var steps = new List<BoardStep>();
                if (!await client.FolderExistsAsync(t.Profile, dir, ct).ConfigureAwait(false))
                    steps.Add(new(BoardStepKind.MakeFolder, $"make the folder {dir}", dir));
                var script = await client.ReadTextAsync(t.Profile, path, ct).ConfigureAwait(false);
                if (!BoardScript.IsCurrent(script, BoardScript.ValuesFor(group, t)))
                    steps.Add(new(BoardStepKind.WriteScript, (script is null ? "write the check script " : "update the check script ") + path, path));
                if (typed) steps.Add(new(BoardStepKind.SetToken, $"save the board token as {BoardNames.TokenEnv(group.Id)} in the agent's .env"));
                var passthrough = await client.PassthroughAsync(t.Profile, ct).ConfigureAwait(false);
                var missing = names.Where(n => !passthrough.Contains(n, StringComparer.Ordinal)).ToList();
                if (missing.Count > 0)
                    steps.Add(new(BoardStepKind.AddPassthrough, $"add {string.Join(", ", missing)} to terminal.env_passthrough (keeps {passthrough.Count} existing)", Names: missing));
                var job = await client.FindJobAsync(t.Profile, BoardNames.JobName(group.Id), ct).ConfigureAwait(false);
                if (job is null)
                {
                    steps.Add(new(BoardStepKind.CreateJob, $"create the scheduled job {BoardNames.JobName(group.Id)} ({group.Config.Schedule}, script only, into its Bot Chat)"));
                    steps.Add(new(BoardStepKind.SetFailureDeliver, "send the job's failure alerts to the machine's local log, not the Bot Chat"));
                }
                else if (!JobCurrent(job, group))
                    steps.Add(new(BoardStepKind.UpdateJob, $"update the scheduled job {BoardNames.JobName(group.Id)} ({group.Config.Schedule})", JobId: job["id"]?.ToString()));
                members.Add(new(t, steps, null, home, account, warnings));
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                members.Add(new(t, [], $"couldn't read its machine: {Why(e)}", Account: account, Warnings: warnings));
            }
        }
        return new BoardPlan(WithDuplicateWarnings(members), Removal: false) { Error = error };
    }

    // Two rows whose tokens are one account would both act as it: each is told about the other.
    private static List<BoardMemberPlan> WithDuplicateWarnings(List<BoardMemberPlan> members)
    {
        var named = members.Where(m => m.Account is { Ok: true, Username.Length: > 0 }).ToList();
        return [.. members.Select(m =>
        {
            if (m.Account is not { Ok: true, Username: { Length: > 0 } user }) return m;
            var others = named.Where(o => !ReferenceEquals(o, m) && string.Equals(o.Account!.Username, user, StringComparison.OrdinalIgnoreCase)).Select(o => o.Target.MemberName).ToList();
            return others.Count == 0 ? m : m with { Warnings = [.. m.Warnings ?? [], $"{user} is also the account of {string.Join(", ", others)}"] };
        })];
    }

    /// <summary>The config after a set-up: each member whose account was discovered and whose run went through gets its username
    /// saved in the users map; null when nothing changes.</summary>
    public static BoardConfig? UsersAfter(BoardConfig config, BoardPlan plan, IReadOnlyList<BoardResult> results)
    {
        var users = new Dictionary<string, string>(config.Users, StringComparer.OrdinalIgnoreCase);
        var changed = false;
        foreach (var r in results.Where(r => r.Outcome is BoardOutcome.Done))
        {
            if (plan.Members.FirstOrDefault(m => m.Target.Key == r.Target.Key)?.Account is not { Ok: true, Username: { Length: > 0 } name }) continue;
            if (users.TryGetValue(r.Target.Key, out var old) && old == name) continue;
            users[r.Target.Key] = name;
            changed = true;
        }
        return changed ? config with { Users = users } : null;
    }

    /// <summary>The writes a removal would make (reads only): the job, the script, the env names and their passthrough entries.</summary>
    public static async Task<BoardPlan> PlanRemovalAsync(BoardGroup group, IReadOnlyList<BoardTarget> targets, Func<string, BoardWatchClient?> clients, CancellationToken ct = default)
    {
        var members = new List<BoardMemberPlan>();
        var names = BoardNames.EnvNames(group.Id);
        foreach (var t in targets)
        {
            if (Unusable(t, clients, out var client) is { } why) { members.Add(new(t, [], why)); continue; }
            try
            {
                var home = await client!.HomeAsync(t.Profile, ct).ConfigureAwait(false);
                var path = StorePaths.Join(home, "scripts", BoardNames.ScriptFile(group.Id));
                var steps = new List<BoardStep>();
                if (await client.FindJobAsync(t.Profile, BoardNames.JobName(group.Id), ct).ConfigureAwait(false) is { } job)
                    steps.Add(new(BoardStepKind.DeleteJob, $"delete the scheduled job {BoardNames.JobName(group.Id)}", JobId: job["id"]?.ToString()));
                if (await client.ReadTextAsync(t.Profile, path, ct).ConfigureAwait(false) is not null)
                    steps.Add(new(BoardStepKind.DeleteScript, $"delete the check script {path}", path));
                var set = await client.EnvSetAsync(t.Profile, names, ct).ConfigureAwait(false);
                if (set.Count > 0)
                    steps.Add(new(BoardStepKind.RemoveToken, $"remove {string.Join(", ", names.Where(set.Contains))} from the agent's .env", Names: [.. names.Where(set.Contains)]));
                var passthrough = await client.PassthroughAsync(t.Profile, ct).ConfigureAwait(false);
                var listed = names.Where(n => passthrough.Contains(n, StringComparer.Ordinal)).ToList();
                if (listed.Count > 0)
                    steps.Add(new(BoardStepKind.RemovePassthrough, $"take {string.Join(", ", listed)} out of terminal.env_passthrough (keeps the other {passthrough.Count - listed.Count})", Names: listed));
                members.Add(new(t, steps, null, home));
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                members.Add(new(t, [], $"couldn't read its machine: {Why(e)}"));
            }
        }
        return new BoardPlan(members, Removal: true);
    }

    /// <summary>Makes the planned writes, member by member, in the plan's order (the script exists before its job is made).
    /// A member's first failure stops that member only.</summary>
    public static async Task<IReadOnlyList<BoardResult>> ApplyAsync(BoardPlan plan, BoardGroup group, IReadOnlyDictionary<string, string> tokens,
        Func<string, BoardWatchClient?> clients, Action<BoardResult>? progress = null, CancellationToken ct = default)
    {
        var results = new List<BoardResult>();
        foreach (var member in plan.Members)
        {
            var t = member.Target;
            BoardResult result;
            if (plan.Error is { } planError) result = new(t, BoardOutcome.Skipped, planError);
            else if (member.Skipped is { } skipped) result = new(t, BoardOutcome.Skipped, skipped);
            else if (member.Steps.Count == 0) result = new(t, BoardOutcome.NothingToDo, null);
            else if (Unusable(t, clients, out var client) is { } why) result = new(t, BoardOutcome.Skipped, why);
            else
            {
                var done = 0;
                try
                {
                    string? jobId = null;
                    foreach (var step in member.Steps)
                    {
                        await RunAsync(client!, group, t, step, tokens, id => jobId = id, () => jobId, ct).ConfigureAwait(false);
                        done++;
                    }
                    result = new(t, BoardOutcome.Done, null);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    result = new(t, BoardOutcome.Failed, $"{member.Steps[done].Text}: {Why(e)}" + (done > 0 ? $" ({done} of {member.Steps.Count} done)" : ""));
                }
            }
            results.Add(result);
            progress?.Invoke(result);
        }
        return results;
    }

    private static async Task RunAsync(BoardWatchClient client, BoardGroup group, BoardTarget t, BoardStep step, IReadOnlyDictionary<string, string> tokens,
        Action<string> created, Func<string?> createdId, CancellationToken ct)
    {
        var p = t.Profile;
        switch (step.Kind)
        {
            case BoardStepKind.MakeFolder: await client.MkdirAsync(p, step.Path!, ct).ConfigureAwait(false); break;
            case BoardStepKind.WriteScript: await client.WriteTextAsync(p, step.Path!, BoardScript.Render(BoardScript.ValuesFor(group, t)), ct).ConfigureAwait(false); break;
            case BoardStepKind.SetToken:
                var token = tokens.TryGetValue(t.Key, out var typed) ? typed.Trim() : "";
                if (token.Length == 0) throw new InvalidOperationException("no token was typed");
                await client.SetEnvAsync(p, BoardNames.TokenEnv(group.Id), token, ct).ConfigureAwait(false);
                break;
            case BoardStepKind.AddPassthrough:
            {
                // Read again just before writing: the list is sent whole, so it must be the machine's latest.
                var now = await client.PassthroughAsync(p, ct).ConfigureAwait(false);
                var add = step.Names!.Where(n => !now.Contains(n, StringComparer.Ordinal)).ToList();
                if (add.Count > 0) await client.SetPassthroughAsync(p, [.. now, .. add], ct).ConfigureAwait(false);
                break;
            }
            case BoardStepKind.CreateJob: created(await client.CreateJobAsync(p, JobBody(group), ct).ConfigureAwait(false)); break;
            case BoardStepKind.SetFailureDeliver:
                await client.UpdateJobAsync(p, createdId() ?? throw new InvalidOperationException("the job wasn't created"), new JsonObject { ["failure_deliver"] = "local" }, ct).ConfigureAwait(false);
                break;
            case BoardStepKind.UpdateJob: await client.UpdateJobAsync(p, step.JobId!, JobUpdates(group), ct).ConfigureAwait(false); break;
            case BoardStepKind.DeleteJob: await client.DeleteJobAsync(p, step.JobId!, ct).ConfigureAwait(false); break;
            case BoardStepKind.DeleteScript: await client.DeleteFileAsync(p, step.Path!, ct).ConfigureAwait(false); break;
            case BoardStepKind.RemoveToken:
                foreach (var name in step.Names!) await client.RemoveEnvAsync(p, name, ct).ConfigureAwait(false);
                break;
            case BoardStepKind.RemovePassthrough:
            {
                var now = await client.PassthroughAsync(p, ct).ConfigureAwait(false);
                var keep = now.Where(n => !step.Names!.Contains(n, StringComparer.Ordinal)).ToList();
                if (keep.Count != now.Count) await client.SetPassthroughAsync(p, keep, ct).ConfigureAwait(false);
                break;
            }
        }
    }

    /// <summary>Each member's watch as its machine reports it (reads only): the job, its last run and failures, whether the
    /// script on the machine is the current one, and whether the token is set.</summary>
    public static async Task<IReadOnlyList<BoardMemberStatus>> StatusAsync(BoardGroup group, IReadOnlyList<BoardTarget> targets, Func<string, BoardWatchClient?> clients,
        CancellationToken ct = default)
    {
        var statuses = new List<BoardMemberStatus>();
        foreach (var t in targets)
        {
            if (Unusable(t, clients, out var client) is { } why) { statuses.Add(new(t, BoardWatchState.Offline, Note: why)); continue; }
            try
            {
                var path = await client!.ScriptPathAsync(t.Profile, group.Id, ct).ConfigureAwait(false);
                var job = await client.FindJobAsync(t.Profile, BoardNames.JobName(group.Id), ct).ConfigureAwait(false);
                var script = await client.ReadTextAsync(t.Profile, path, ct).ConfigureAwait(false);
                var tokenSet = (await client.EnvSetAsync(t.Profile, [BoardNames.TokenEnv(group.Id)], ct).ConfigureAwait(false)).Count > 0;
                var version = BoardScript.VersionOf(script);
                if (job is null && script is null) { statuses.Add(new(t, BoardWatchState.NotSetUp, TokenSet: tokenSet)); continue; }
                var every = (int?)JsonNumber.Long(job?["schedule"]?["minutes"]);
                var lastRun = DateTimeOffset.TryParse(job?["last_run_at"]?.ToString(), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.AssumeUniversal, out var at) ? at : (DateTimeOffset?)null;
                var streak = (int)(JsonNumber.Long(job?["failure_streak"]) ?? 0);
                var state = job is null || !JobCurrent(job, group) || !BoardScript.IsCurrent(script, BoardScript.ValuesFor(group, t)) ? BoardWatchState.Outdated
                    : job["state"]?.ToString() == "paused" || job["enabled"] is JsonValue e && e.GetValueKind() == System.Text.Json.JsonValueKind.False ? BoardWatchState.Paused
                    : streak > 0 || job["last_status"]?.ToString() == "error" ? BoardWatchState.Failing
                    : BoardWatchState.Watching;
                statuses.Add(new(t, state, every, lastRun, streak, tokenSet, version));
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                statuses.Add(new(t, BoardWatchState.Unknown, Note: Why(e)));
            }
        }
        return statuses;
    }

    /// <summary>The group header's chip: <c>Board: Vikunja · 2/2 watching</c>; null when the group has no board.</summary>
    public static string? Chip(BoardConfig config, IReadOnlyList<BoardMemberStatus> statuses)
    {
        if (!config.IsSet) return null;
        var name = $"Board: {BoardConfig.KindName(config.Kind)}";
        return statuses.Count == 0 ? name : $"{name} · {statuses.Count(s => s.Active)}/{statuses.Count} watching";
    }
}
