using Mercury.Core.Groups;
using Mercury.Core.Groups.Board;
using Mercury.Core.Peers;

namespace Mercury.App;

/// <summary>
/// A group's board watch (Group settings › Board): the board is saved in the group (front matter, synced by the store), the
/// watch is set up on each member's machine through the REST client Mercury already holds for it, and each member's status is
/// read from its machine (GETs only) and cached for the header chip. Tokens pass through to the machines and are never kept.
/// Rules: <c>docs/board-watch-protocol.md</c>.
/// </summary>
public sealed partial class GroupsService
{
    private static readonly TimeSpan BoardStatusAge = TimeSpan.FromSeconds(60);

    /// <summary>The self-check's members for a group's board (memory machines); null uses the group's real members.</summary>
    internal static Func<GroupState, IReadOnlyList<BoardTarget>>? CheckBoardTargets { get; set; }

    /// <summary>The self-check's machines (<see cref="MemoryBoardRest"/>); null uses each connected machine's REST client. A
    /// self-check run sets it to "no machine" so nothing real is read or written.</summary>
    internal static Func<string, BoardWatchClient?>? CheckBoardClients { get; set; }

    /// <summary>The self-check's board (<see cref="MemoryBoardProbe"/>); null asks the real board over HTTP, from this app.</summary>
    internal static Func<IBoardProbe>? CheckBoardProbe { get; set; }

    private static readonly Lazy<HttpBoardProbe> RealProbe = new(() => new HttpBoardProbe(new HttpClient { Timeout = TimeSpan.FromSeconds(15) }));

    private readonly Dictionary<string, Dictionary<string, BoardAccount>> _boardAccounts = [];
    private readonly Dictionary<string, (DateTimeOffset At, IReadOnlyList<BoardMemberStatus> Statuses)> _boardStatus = [];
    private readonly HashSet<string> _boardReading = [];
    private readonly HashSet<string> _boardAgain = [];

    /// <summary>The group as the board watch names it on the machines: its store id, name and board.</summary>
    public static BoardGroup BoardGroupOf(GroupState state) =>
        new(state.Entry.Group?.Id ?? state.Key, state.Entry.Group?.Name ?? state.Entry.Name, state.Entry.Group?.Board ?? BoardConfig.None);

    /// <summary>One board target per member: its agent, machine, whether it can be reached and its board username, and every board the agent
    /// has across its groups (the agent has one check for all of them).</summary>
    public IReadOnlyList<BoardTarget> BoardTargets(GroupState state)
    {
        if (CheckBoardTargets is { } fake) return fake(state);
        var board = state.Entry.Group?.Board ?? BoardConfig.None;
        var all = Groups;
        return
        [
            .. state.Members.Select(v => new BoardTarget(BoardNames.MemberKey(v.Member.Profile, v.Member.Machine), v.Member.Label, v.ProfileName ?? v.Member.Profile,
                v.HostId ?? "", v.HostLabel ?? v.Member.Machine, v.Online && v.HostId is not null, board.UserFor(v.Member.Profile, v.Member.Machine))
            {
                Away = v.Online ? null : v.StateText,
                Boards = AgentBoards(all, v.HostId, v.ProfileName ?? v.Member.Profile),
            }),
        ];
    }

    // Every group with a board that has this agent (the same profile on the same machine) as a member, each with the agent's account there.
    private static IReadOnlyList<BoardScriptValues> AgentBoards(IReadOnlyList<GroupState> all, string? hostId, string profile)
    {
        if (hostId is null) return [];
        return
        [
            .. all.Where(g => g.Entry.Group?.Board is { IsSet: true })
                .SelectMany(g => g.Members.Where(m => m.HostId == hostId && string.Equals(m.ProfileName ?? m.Member.Profile, profile, StringComparison.OrdinalIgnoreCase))
                    .Select(m => BoardScript.ValuesFor(BoardGroupOf(g), new BoardTarget("", "", profile, hostId, "", true, g.Entry.Group!.Board.UserFor(m.Member.Profile, m.Member.Machine))))),
        ];
    }

    private BoardWatchClient? BoardClient(string hostId)
    {
        if (CheckBoardClients is { } fake) return fake(hostId);
        return _pool.Find(hostId) is { Chats.Rest: { } rest } host ? new BoardWatchClient(rest, host.IsLocal) : null;
    }

    // One client per machine for one run, so this device's agent homes are read once.
    private Func<string, BoardWatchClient?> BoardClients()
    {
        var made = new Dictionary<string, BoardWatchClient?>();
        return host => made.TryGetValue(host, out var c) ? c : made[host] = BoardClient(host);
    }

    /// <summary>Saves the group's board (its front matter, through the group's home), then re-reads the members' watches
    /// (a new interval or username makes them Outdated). Tokens are not part of it.</summary>
    public async Task<string?> SaveBoardAsync(string key, BoardConfig board)
    {
        // A board set where there was none (or removed) also rewrites the rules' track line and the file's Board text.
        var err = await EditAsync(key, t => GroupFileEditor.SetBoardMode(t, board), "board-settings",
            board.Kind == BoardKind.None ? "Task board removed" : $"Task board: {BoardConfig.KindName(board.Kind)} at {BoardConfig.CleanUrl(board.Url)}, every {board.EveryMinutes}m").ConfigureAwait(false);
        if (err is null) _ = Task.Run(() => RefreshBoardAsync(key));
        return err;
    }

    /// <summary>What saving this board would also rewrite in the group file (the track-your-work rule, the Board section's text),
    /// worded for the confirm; empty when the mode doesn't change or there is nothing to rewrite.</summary>
    public IReadOnlyList<string> BoardModeChangesFor(string key, BoardConfig board) =>
        _shared?.Find(key)?.Text is { } text ? GroupFileEditor.BoardModeChanges(text, board) : [];

    /// <summary>What setting up (or updating) the watch would write on each of <paramref name="only"/> (all members when null); reads only.
    /// Each pasted token is asked of the board itself (who it is, whether it sees the project); the accounts found are kept for the
    /// member rows until the next plan.</summary>
    public async Task<BoardPlan> PlanBoardSetupAsync(GroupState state, IReadOnlyDictionary<string, string> tokens, IReadOnlyCollection<string>? only = null)
    {
        var plan = await BoardWatch.PlanSetupAsync(BoardGroupOf(state), [.. BoardTargets(state).Where(t => only is null || only.Contains(t.Key))], tokens, BoardClients(),
            CheckBoardProbe?.Invoke() ?? RealProbe.Value).ConfigureAwait(false);
        lock (_lock)
        {
            var known = _boardAccounts.TryGetValue(state.Key, out var k) ? k : _boardAccounts[state.Key] = new(StringComparer.OrdinalIgnoreCase);
            foreach (var m in plan.Members)
                if (m.Account is { Ok: true } account) known[m.Target.Key] = account;
        }
        return plan;
    }

    /// <summary>The board account last found from a member's token (this session), or null.</summary>
    public BoardAccount? BoardAccountOf(string key, string memberKey)
    {
        lock (_lock) return _boardAccounts.TryGetValue(key, out var k) && k.TryGetValue(memberKey, out var a) ? a : null;
    }

    /// <summary>What removing the watch would delete on each member's machine; reads only.</summary>
    public Task<BoardPlan> PlanBoardRemovalAsync(GroupState state) => BoardWatch.PlanRemovalAsync(BoardGroupOf(state), BoardTargets(state), BoardClients());

    /// <summary>Makes a confirmed plan's writes, logs each member's outcome, then re-reads the statuses.</summary>
    public async Task<IReadOnlyList<BoardResult>> ApplyBoardAsync(GroupState state, BoardPlan plan, IReadOnlyDictionary<string, string> tokens, string? done = null)
    {
        var group = BoardGroupOf(state);
        var results = await BoardWatch.ApplyAsync(plan, group, tokens, BoardClients(), r =>
            PeerLog.Write(r.Target.HostLabel, $"board-{(plan.Removal ? "remove" : "setup")} {state.Key} {r.Target.Profile} {r.Outcome}")).ConfigureAwait(false);
        var reached = results.Where(r => r.Outcome == BoardOutcome.Done).Select(r => r.Target.MemberName).ToList();
        var missed = results.Where(r => r.Outcome is BoardOutcome.Failed or BoardOutcome.Skipped).Select(r => r.Target.MemberName).ToList();
        Log(state.Key, plan.Removal ? "board-remove" : "board-setup", (plan.Removal ? "Board watch removed" : done ?? "Board watch set up")
            + (reached.Count > 0 ? $" for {string.Join(", ", reached)}" : ": nothing changed") + (missed.Count > 0 ? $"; not reached: {string.Join(", ", missed)}" : ""));
        // The usernames found from the tokens are saved in the group (never a token), so rules and statuses can name them.
        if (!plan.Removal && BoardWatch.UsersAfter(group.Config, plan, results) is { } withUsers)
            if (await SaveBoardAsync(state.Key, withUsers.Normalized()).ConfigureAwait(false) is { } saveError)
                Log(state.Key, "board-setup", $"Board accounts found but not saved: {saveError}");
        await RefreshBoardAsync(state.Key).ConfigureAwait(false);
        return results;
    }

    /// <summary>The members' statuses last read for the group (empty before the first read).</summary>
    public IReadOnlyList<BoardMemberStatus> BoardStatuses(string key) { lock (_lock) return _boardStatus.TryGetValue(key, out var s) ? s.Statuses : []; }

    /// <summary>The header chip (<c>Board: Vikunja · 2/2 watching</c>), or null with no board; asks for a fresh read when the last is old.</summary>
    public string? BoardChip(GroupState state)
    {
        if (state.Entry.Group?.Board is not { IsSet: true } board) return null;
        EnsureBoardStatus(state.Key);
        return BoardWatch.Chip(board, BoardStatuses(state.Key));
    }

    /// <summary>Starts a status read in the background when the group has a board and the last read is older than a minute (or
    /// there is none). Pages call it while rendering, so it must never start a read that ends without storing statuses (a
    /// read → Changed → render → read loop).</summary>
    public void EnsureBoardStatus(string key)
    {
        if (Find(key) is not { Entry.Group.Board.IsSet: true }) return;
        lock (_lock)
            if (_boardReading.Contains(key) || (_boardStatus.TryGetValue(key, out var s) && DateTimeOffset.UtcNow - s.At < BoardStatusAge)) return;
        _ = Task.Run(() => RefreshBoardAsync(key));
    }

    /// <summary>Reads every member's watch from its machine now (GETs only) and redraws. Asked while a read runs, it reads once
    /// more after that one, so the statuses always follow the latest board.</summary>
    public async Task RefreshBoardAsync(string key)
    {
        lock (_lock)
            if (!_boardReading.Add(key)) { _boardAgain.Add(key); return; }
        var stored = false;
        try
        {
            while (true)
            {
                lock (_lock) _boardAgain.Remove(key);
                if (Find(key) is not { Entry.Group.Board.IsSet: true } state) break;
                var statuses = await BoardWatch.StatusAsync(BoardGroupOf(state), BoardTargets(state), BoardClients()).ConfigureAwait(false);
                lock (_lock)
                {
                    _boardStatus[key] = (DateTimeOffset.UtcNow, statuses);
                    stored = true;
                    if (!_boardAgain.Contains(key)) break;
                }
            }
        }
        finally
        {
            lock (_lock) { _boardReading.Remove(key); _boardAgain.Remove(key); }
        }
        if (stored)
        {
            Changed?.Invoke();
            _ = Task.Run(() => AutoUpgradeBoardAsync(key));
        }
    }

    /// <summary>Off in the self-check (except its own step), so its Outdated checks and the person's real agents are left alone.</summary>
    internal static bool AutoUpgradeBoards { get; set; } = true;

    // Per group, the members already updated by Mercury itself while they read Outdated (BoardAutoUpgrade.Due).
    private readonly Dictionary<string, HashSet<string>> _boardAutoTried = [];

    // An Outdated watch is updated without asking when its update needs nothing from the person (the token is already on the
    // machine, no account warning); anything else keeps its Update button. Mercury only writes while it is open.
    private async Task AutoUpgradeBoardAsync(string key)
    {
        if (!AutoUpgradeBoards || Find(key) is not { Entry.Group.Board.IsSet: true } state) return;
        IReadOnlyList<string> due;
        lock (_lock)
        {
            if (!_boardAutoTried.TryGetValue(key, out var tried)) _boardAutoTried[key] = tried = new(StringComparer.OrdinalIgnoreCase);
            due = BoardAutoUpgrade.Due(BoardStatuses(key), tried);
        }
        if (due.Count == 0) return;
        try
        {
            var none = new Dictionary<string, string>();
            var plan = await PlanBoardSetupAsync(state, none, due).ConfigureAwait(false);
            if (BoardAutoUpgrade.Usable(plan) is not { } usable)
            {
                PeerLog.Write("board", $"auto-update {key} left for the person: {plan.Error ?? "needs a token or an account confirmed"}");
                return;
            }
            await ApplyBoardAsync(state, usable, none, "Board watch updated automatically").ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            PeerLog.Write("board", $"auto-update {key} failed: {e.GetType().Name}: {e.Message}");
        }
    }

    /// <summary>Self-check only: forget the statuses read, so the next view reads again.</summary>
    internal void ForgetBoardStatus(string key) { lock (_lock) _boardStatus.Remove(key); }
}
