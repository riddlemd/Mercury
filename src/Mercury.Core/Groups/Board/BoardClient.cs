using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mercury.Core.Groups.Board;

/// <summary>
/// Reads (and, with the person's own token, edits) a group's Vikunja kanban from this app, never through a member's machine.
/// Every route is the one the agent-side board tools already use (<c>plugins/mercury/board.py</c>). Failures are
/// <see cref="BoardException"/>s in plain words that never hold the token or the board's raw answer; no redirect is followed,
/// so the token never leaves the board's own host.
/// </summary>
public sealed partial class BoardClient(HttpClient http, string url, string token, string project)
{
    private const int PageSize = 100;
    private const int MaxPages = 50;

    private string Base => BoardConfig.CleanUrl(url) + "/api/v1";

    /// <summary>The kanban as it is now: columns in the board's order with their cards, the people who can hold cards.</summary>
    public async Task<BoardSnapshot> ReadAsync(CancellationToken ct = default)
    {
        if (project.Trim().Length == 0 || !project.Trim().All(char.IsAsciiDigit))
            throw new BoardException(BoardProblem.Setup, "Set this group's project id in Board settings to see its board.");
        var view = (await GetAsync($"/projects/{project}/views", ct).ConfigureAwait(false) as JsonArray ?? [])
            .OfType<JsonObject>().FirstOrDefault(v => IsKanban(v["view_kind"]) && BoardCard.Number(v["id"]) > 0)
            ?? throw new BoardException(BoardProblem.Setup, $"Project {project} has no kanban view on the board.");
        var viewId = BoardCard.Number(view["id"]);
        var order = (await GetAsync($"/projects/{project}/views/{viewId}/buckets", ct).ConfigureAwait(false) as JsonArray ?? [])
            .OfType<JsonObject>().Select(b => (Id: BoardCard.Number(b["id"]), Title: b["title"]?.ToString() ?? "")).ToList();
        var cards = new Dictionary<long, List<BoardCard>>();
        var seen = new HashSet<long>();
        for (var page = 1; page <= MaxPages; page++)
        {
            var (answer, pages) = await GetPagedAsync($"/projects/{project}/views/{viewId}/tasks?per_page={PageSize}&page={page}&expand=comment_count", ct).ConfigureAwait(false);
            var fresh = false;
            foreach (var bucket in (answer as JsonArray ?? []).OfType<JsonObject>())
            {
                var id = BoardCard.Number(bucket["id"]);
                if (order.All(o => o.Id != id)) order.Add((id, bucket["title"]?.ToString() ?? ""));
                foreach (var task in (bucket["tasks"] as JsonArray ?? []).OfType<JsonObject>())
                {
                    if (!seen.Add(BoardCard.Number(task["id"]))) continue;
                    fresh = true;
                    if (!cards.TryGetValue(id, out var list)) cards[id] = list = [];
                    list.Add(BoardCard.From(task, id));
                }
            }
            // A page with nothing new means the board ignores the page number.
            if (page >= pages || !fresh) break;
        }
        var done = BoardCard.Number(view["done_bucket_id"]);
        var columns = order.Select(o => new BoardColumn(o.Id, o.Title.Trim(), cards.GetValueOrDefault(o.Id) ?? [], o.Id == done && done != 0)).ToList();
        return new BoardSnapshot(BoardConfig.CleanUrl(url), project.Trim(), viewId, BoardCard.Number(view["default_bucket_id"]), done, columns, await PeopleAsync(ct).ConfigureAwait(false));
    }

    // The accounts the project is shared with (the assignee picker): a board that won't say leaves the list to the cards' own assignees.
    private async Task<IReadOnlyList<BoardAssignee>> PeopleAsync(CancellationToken ct)
    {
        try
        {
            return [.. (await GetAsync($"/projects/{project}/users", ct).ConfigureAwait(false) as JsonArray ?? []).OfType<JsonObject>().Select(BoardCard.Assignee).Where(a => a.Username.Length > 0)];
        }
        catch (BoardException e) when (e.Problem is BoardProblem.Forbidden or BoardProblem.NotFound or BoardProblem.Unreadable)
        {
            return [];
        }
    }

    // Vikunja writes a view's kind as a word; the Go enum behind it is 3, so both are accepted.
    private static bool IsKanban(JsonNode? kind) => kind?.ToString().Trim().ToLowerInvariant() is "kanban" or "3";

    private async Task<JsonNode?> GetAsync(string path, CancellationToken ct) => (await GetPagedAsync(path, ct).ConfigureAwait(false)).Body;

    private async Task<(JsonNode? Body, int Pages)> GetPagedAsync(string path, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, Base + path);
        return await SendAsync(request, ct).ConfigureAwait(false);
    }

    internal async Task<(JsonNode? Body, int Pages)> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        request.Headers.Authorization = new("Bearer", token.Trim());
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.UserAgent.ParseAdd("mercury-board");
        try
        {
            using var answer = await http.SendAsync(request, ct).ConfigureAwait(false);
            var code = (int)answer.StatusCode;
            switch (code)
            {
                case >= 300 and < 400: throw new BoardException(BoardProblem.Unreadable, "The board sent Mercury to another address, which it won't follow with your token. Check the address in Board settings.");
                case 401: throw new BoardException(BoardProblem.Rejected, "The board refused the token. Paste a fresh one in Board settings.");
                case 403: throw new BoardException(BoardProblem.Forbidden, "The board won't let this token do that. It needs access to the project (tasks and comments) and the project shared with its account.");
                case 404: throw new BoardException(BoardProblem.NotFound, "The board doesn't have that project or card. Check the project id in Board settings.");
                case < 200 or >= 300: throw new BoardException(BoardProblem.Unreachable, $"The board answered HTTP {code}.");
            }
            var pages = answer.Headers.TryGetValues("X-Pagination-Total-Pages", out var values) && int.TryParse(values.FirstOrDefault(), out var n) ? n : 1;
            var text = await answer.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            try { return (text.Length == 0 ? null : JsonNode.Parse(text), pages); }
            catch (JsonException) { throw new BoardException(BoardProblem.Unreadable, "The board answered something Mercury couldn't read. Check the address in Board settings."); }
        }
        catch (Exception e) when (e is HttpRequestException || (e is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new BoardException(BoardProblem.Unreachable, e is HttpRequestException ? "Couldn't reach the board." : "The board didn't answer in time.");
        }
    }
}
