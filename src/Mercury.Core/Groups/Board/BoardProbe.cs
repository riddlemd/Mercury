using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mercury.Core.Groups.Board;

public enum BoardProbeStatus { Ok, Rejected, Unreachable, Unreadable }

/// <summary>
/// Who a board token acts as, as the board itself says (Vikunja <c>GET /api/v1/user</c>): the account's username and display
/// name, and whether it is a bot user (Vikunja 2.4+: a non-zero <c>bot_owner_id</c>). <see cref="Status"/> tells a token the
/// board refused (<c>Rejected</c>) from a board that couldn't be reached.
/// </summary>
public sealed record BoardAccount(BoardProbeStatus Status, string? Username = null, string? DisplayName = null, bool IsBot = false, string? Error = null)
{
    public bool Ok => Status == BoardProbeStatus.Ok;

    /// <summary>The account from the board's user JSON, or an <c>Unreachable</c> account when the answer isn't one.</summary>
    public static BoardAccount FromUserJson(string json)
    {
        try
        {
            if (JsonNode.Parse(json) is JsonObject user && user["username"]?.ToString() is { Length: > 0 } name)
            {
                var display = user["name"]?.ToString();
                var owner = user["bot_owner_id"] is JsonValue v && v.TryGetValue<long>(out var id) ? id : 0;
                return new(BoardProbeStatus.Ok, name, string.IsNullOrWhiteSpace(display) ? null : display, owner != 0);
            }
        }
        catch (JsonException) { }
        return new(BoardProbeStatus.Unreachable, Error: "the board answered something that isn't a user");
    }
}

/// <summary>Whether a token's account can see a project.</summary>
public enum ProjectAccess { Visible, Hidden, Unknown }

/// <summary>
/// What Mercury asks the board directly (from this app, never through a machine) while planning a set-up: who a token is and
/// whether it can see the project. Injectable so tests and the self-check use <see cref="MemoryBoardProbe"/>.
/// </summary>
public interface IBoardProbe
{
    Task<BoardAccount> WhoAsync(string boardUrl, string token, CancellationToken ct = default);

    Task<ProjectAccess> ProjectAsync(string boardUrl, string token, string project, CancellationToken ct = default);
}

/// <summary>The real probe: <c>GET {url}/api/v1/user</c> and <c>GET {url}/api/v1/projects/{id}</c> with the token as a bearer.</summary>
public sealed class HttpBoardProbe(HttpClient http) : IBoardProbe
{
    public async Task<BoardAccount> WhoAsync(string boardUrl, string token, CancellationToken ct = default)
    {
        try
        {
            using var answer = await GetAsync(boardUrl, "/api/v1/user", token, ct).ConfigureAwait(false);
            var code = (int)answer.StatusCode;
            if (code is 401 or 403)
            {
                // Vikunja answers 401 both for a bad token and for one lacking the route's permission; its token test skips the route check.
                using var test = await GetAsync(boardUrl, "/api/v1/token/test", token, ct).ConfigureAwait(false);
                return test.IsSuccessStatusCode
                    ? new(BoardProbeStatus.Unreadable, Error: "the token works but can't read its own account")
                    : new(BoardProbeStatus.Rejected, Error: $"HTTP {code}");
            }
            if (!answer.IsSuccessStatusCode) return new(BoardProbeStatus.Unreachable, Error: $"the board answered HTTP {code}");
            return BoardAccount.FromUserJson(await answer.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return new(BoardProbeStatus.Unreachable, Error: e is TaskCanceledException ? "the board didn't answer in time" : e.Message);
        }
    }

    public async Task<ProjectAccess> ProjectAsync(string boardUrl, string token, string project, CancellationToken ct = default)
    {
        try
        {
            using var answer = await GetAsync(boardUrl, $"/api/v1/projects/{project.Trim()}", token, ct).ConfigureAwait(false);
            return (int)answer.StatusCode switch { >= 200 and < 300 => ProjectAccess.Visible, 403 or 404 => ProjectAccess.Hidden, _ => ProjectAccess.Unknown };
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return ProjectAccess.Unknown;
        }
    }

    private Task<HttpResponseMessage> GetAsync(string boardUrl, string path, string token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, BoardConfig.CleanUrl(boardUrl) + path);
        request.Headers.Authorization = new("Bearer", token.Trim());
        request.Headers.Accept.ParseAdd("application/json");
        return http.SendAsync(request, ct);
    }
}

/// <summary>An in-memory board for tests and the self-check: accounts by token, tokens that can't see the project, or an unreachable board.</summary>
public sealed class MemoryBoardProbe : IBoardProbe
{
    public Dictionary<string, BoardAccount> Accounts { get; } = [];

    /// <summary>Tokens whose account can't see the project.</summary>
    public HashSet<string> Hidden { get; } = [];

    /// <summary>Tokens for which the project question has no clear answer (the board errors on it).</summary>
    public HashSet<string> ProjectUnknown { get; } = [];

    /// <summary>When set, every call fails as an unreachable board with this reason.</summary>
    public string? Unreachable { get; set; }

    public List<string> Calls { get; } = [];

    public Task<BoardAccount> WhoAsync(string boardUrl, string token, CancellationToken ct = default)
    {
        Calls.Add($"GET {boardUrl}/api/v1/user");
        if (Unreachable is { } why) return Task.FromResult(new BoardAccount(BoardProbeStatus.Unreachable, Error: why));
        return Task.FromResult(Accounts.TryGetValue(token, out var account) ? account : new BoardAccount(BoardProbeStatus.Rejected, Error: "HTTP 401"));
    }

    public Task<ProjectAccess> ProjectAsync(string boardUrl, string token, string project, CancellationToken ct = default)
    {
        Calls.Add($"GET {boardUrl}/api/v1/projects/{project}");
        return Task.FromResult(Unreachable is not null || ProjectUnknown.Contains(token) ? ProjectAccess.Unknown : Hidden.Contains(token) ? ProjectAccess.Hidden : ProjectAccess.Visible);
    }
}
