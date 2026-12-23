using Mercury.Core.Groups.Board;

namespace Mercury.App;

/// <summary>
/// The Board tab's state, one <see cref="BoardSession"/> per group, and the person's own board token (kept per group in
/// <see cref="BoardTokenStore"/>, never in the synced group). The tab reads and edits the board from this app with that token,
/// so what the person does shows as them on the board, not as a member's bot.
/// </summary>
public sealed class BoardTabService
{
    /// <summary>The self-check's board (<see cref="MemoryVikunja"/>); null talks to the real one.</summary>
    internal static Func<HttpClient>? CheckHttp { get; set; }

    // No redirect is followed: the token must never travel to a host other than the board's own.
    private static readonly Lazy<HttpClient> RealHttp = new(() => new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) });
    private static readonly Lazy<HttpBoardProbe> RealProbe = new(() => new HttpBoardProbe(RealHttp.Value));

    private readonly GroupsService _groups;
    private readonly BoardTokenStore _tokens;
    private readonly Dictionary<string, BoardSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _lock = new();

    public BoardTabService(GroupsService groups, BoardTokenStore tokens)
    {
        _groups = groups;
        _tokens = tokens;
        _tokens.Changed += key =>
        {
            // A new or removed token redraws the tab and re-reads at once; the default token reaches every group on its address.
            List<BoardSession> refresh = [];
            lock (_lock)
            {
                if (key == BoardDefaults.TokenKey) refresh.AddRange(_sessions.Values);
                else if (_sessions.TryGetValue(key, out var session)) refresh.Add(session);
            }
            foreach (var session in refresh) _ = session.RefreshAsync();
            Changed?.Invoke();
        };
    }

    public event Action? Changed;

    /// <summary>Whether the group's board has a token to use: its own, or the default one when the board is at the default address.</summary>
    public bool HasToken(string key) => TokenFor(key).Token is not null;

    /// <summary>Whether the group has a token of its own (the group's Remove button and chip read this).</summary>
    public bool HasOwnToken(string key) => _tokens.Get(key) is { Length: > 0 };

    /// <summary>Whether the group's board runs on the default token from Settings › Boards (it has none of its own).</summary>
    public bool UsesDefaultToken(string key) => TokenFor(key).Source == BoardTokenSource.Default;

    /// <summary>Whether a default token is kept (Settings › Boards).</summary>
    public bool HasDefaultToken => _tokens.GetDefault() is { Length: > 0 };

    /// <summary>The token a group's board uses, and where it came from. The default one is never handed to another server.</summary>
    internal BoardTokenChoice TokenFor(string key) =>
        BoardDefaults.Resolve(_groups.Find(key)?.Entry.Group?.Board, _tokens.Get(key), _tokens.GetDefault(), _groups.Defaults.BoardUrl);

    /// <summary>The group's board session (made on first ask). Its client is built from the group's current board and the person's token.</summary>
    public BoardSession SessionFor(string key)
    {
        lock (_lock)
        {
            if (_sessions.TryGetValue(key, out var known)) return known;
            var session = new BoardSession(() => ClientFor(key));
            session.Changed += () => Changed?.Invoke();
            return _sessions[key] = session;
        }
    }

    private BoardClient? ClientFor(string key) =>
        _groups.Find(key)?.Entry.Group?.Board is { IsSet: true } board && TokenFor(key).Token is { Length: > 0 } token
            ? new BoardClient(CheckHttp?.Invoke() ?? RealHttp.Value, board.Url, token, board.Project ?? "")
            : null;

    /// <summary>The group's members as board targets (their agents and board accounts).</summary>
    public IReadOnlyList<BoardTarget> TargetsOf(GroupState state) => _groups.BoardTargets(state);

    /// <summary>The group's members by their board account, for names on cards and the pickers.</summary>
    public BoardPeople PeopleFor(GroupState state) =>
        new(_groups.BoardTargets(state).Where(t => t.BoardUser is { Length: > 0 }).Select(t => (t.BoardUser!, t.MemberName)));

    /// <summary>Checks the person's token with the board and keeps it when it is theirs and sees the project; the answer is what to show.</summary>
    public async Task<BoardVerdict> SaveTokenAsync(GroupState state, string token)
    {
        var board = state.Entry.Group?.Board ?? BoardConfig.None;
        if (!board.IsSet) return new(false, "Save the board first.");
        var verdict = await BoardTokenCheck.RunAsync(GroupsService.CheckBoardProbe?.Invoke() ?? RealProbe.Value, board.Url, board.Project, token).ConfigureAwait(false);
        if (verdict.Accept)
        {
            try { _tokens.Set(state.Key, token); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new(false, "Couldn't save the token on this computer."); }
        }
        return verdict;
    }

    public void RemoveToken(string key) => _tokens.Set(key, null);

    /// <summary>Checks the person's default token against the default address (and project) and keeps it when it is theirs.</summary>
    public async Task<BoardVerdict> SaveDefaultTokenAsync(string token)
    {
        var defaults = _groups.Defaults;
        if (BoardConfig.CleanUrl(defaults.BoardUrl).Length == 0) return new(false, "Set the default Address first.");
        if (BoardDefaults.Check(defaults.BoardUrl, defaults.BoardProject, BoardDefaults.EveryText(defaults)).Any) return new(false, "Fix the default Address and Project first.");
        var verdict = await BoardTokenCheck.RunAsync(GroupsService.CheckBoardProbe?.Invoke() ?? RealProbe.Value, BoardConfig.CleanUrl(defaults.BoardUrl), defaults.BoardProject, token).ConfigureAwait(false);
        if (verdict.Accept)
        {
            try { _tokens.SetDefault(token); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return new(false, "Couldn't save the token on this computer."); }
        }
        return verdict;
    }

    public void RemoveDefaultToken() => _tokens.SetDefault(null);

    /// <summary>The default address changed in Settings › Boards: which groups the default token reaches changed with it, so every open board re-reads.</summary>
    public void DefaultsChanged()
    {
        List<BoardSession> all;
        lock (_lock) all = [.. _sessions.Values];
        foreach (var session in all) _ = session.RefreshAsync();
        Changed?.Invoke();
    }
}
