using System.Text.Json.Nodes;

namespace Mercury.Core.Groups.Board;

/// <summary>
/// The board edits the Board tab makes, with the person's own token. A task update on Vikunja REPLACES the task (fields left out are
/// reset), so an edit reads the whole task, changes the fields, and sends it back whole. Moving a task into the view's done bucket
/// marks it done there (and moving it out reopens it), so Archive is one move.
/// </summary>
public sealed partial class BoardClient
{
    /// <summary>Puts the card in a column (the board's own "move task to bucket" call).</summary>
    public Task MoveAsync(BoardSnapshot board, long cardId, long columnId, CancellationToken ct = default) =>
        WriteAsync(HttpMethod.Post, $"/projects/{board.Project}/views/{board.ViewId}/buckets/{columnId}/tasks",
            new JsonObject { ["task_id"] = cardId, ["bucket_id"] = columnId, ["project_view_id"] = board.ViewId }, ct);

    /// <summary>Adds a card, unassigned, to the column (the board's default column when none is named); returns its id.</summary>
    public async Task<long> CreateAsync(BoardSnapshot board, string title, long? columnId, CancellationToken ct = default)
    {
        if (title.Trim().Length == 0) throw new BoardException(BoardProblem.Setup, "A card needs a title.");
        var made = await WriteAsync(HttpMethod.Put, $"/projects/{board.Project}/tasks", new JsonObject { ["title"] = title.Trim() }, ct).ConfigureAwait(false);
        var id = BoardCard.Number(made?["id"]);
        if (id == 0) throw new BoardException(BoardProblem.Unreadable, "The board made the card but didn't say which one it is. Refresh to find it.");
        if (columnId is { } column && column != board.DefaultColumnId) await MoveAsync(board, id, column, ct).ConfigureAwait(false);
        return id;
    }

    /// <summary>Changes a card's title and, when given, its description (HTML); everything else on the task is sent back as it was.</summary>
    public async Task UpdateAsync(long cardId, string title, string? descriptionHtml, CancellationToken ct = default)
    {
        if (title.Trim().Length == 0) throw new BoardException(BoardProblem.Setup, "A card needs a title.");
        var task = await TaskAsync(cardId, ct).ConfigureAwait(false);
        task["title"] = title.Trim();
        if (descriptionHtml is not null) task["description"] = descriptionHtml;
        await WriteAsync(HttpMethod.Post, $"/tasks/{cardId}", task, ct).ConfigureAwait(false);
    }

    /// <summary>Gives the card to one account (the board replaces the whole set), or to nobody; the account must be on the project.</summary>
    public Task AssignAsync(BoardSnapshot board, long cardId, string? username, CancellationToken ct = default)
    {
        var assignees = new JsonArray();
        if (username is not null)
        {
            var id = board.IdOf(username) ?? throw new BoardException(BoardProblem.Setup, $"{username} isn't on this project's board, so the card can't be assigned to them.");
            assignees.Add(new JsonObject { ["id"] = id });
        }
        return WriteAsync(HttpMethod.Post, $"/tasks/{cardId}/assignees/bulk", new JsonObject { ["assignees"] = assignees }, ct);
    }

    /// <summary>The card's comments, oldest first.</summary>
    public async Task<IReadOnlyList<BoardComment>> CommentsAsync(long cardId, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Base}/tasks/{cardId}/comments");
        var (answer, _) = await SendAsync(request, ct).ConfigureAwait(false);
        return
        [
            .. (answer as JsonArray ?? []).OfType<JsonObject>()
                .Select(c => new BoardComment(BoardCard.Number(c["id"]), c["author"] is JsonObject a ? BoardCard.Assignee(a) : new(0, "", null), c["comment"]?.ToString() ?? "", BoardCard.Date(c["created"])))
                .OrderBy(c => c.Created ?? DateTimeOffset.MaxValue),
        ];
    }

    /// <summary>Posts a comment as the token's account.</summary>
    public Task CommentAsync(long cardId, string text, CancellationToken ct = default)
    {
        if (text.Trim().Length == 0) throw new BoardException(BoardProblem.Setup, "Write the comment first.");
        return WriteAsync(HttpMethod.Put, $"/tasks/{cardId}/comments", new JsonObject { ["comment"] = BoardText.ToHtml(text) }, ct);
    }

    /// <summary>Assigns the card to a member, then comments (the assignment is what wakes them; the comment says why).</summary>
    public async Task HandToAsync(BoardSnapshot board, long cardId, string username, string comment, CancellationToken ct = default)
    {
        await AssignAsync(board, cardId, username, ct).ConfigureAwait(false);
        try { await CommentAsync(cardId, comment, ct).ConfigureAwait(false); }
        catch (BoardException e) { throw new BoardException(e.Problem, $"The card is assigned, but the comment didn't post: {e.Message}"); }
    }

    /// <summary>Marks the card done: into the done column when the board has one, else the task is sent back with done set.</summary>
    public async Task ArchiveAsync(BoardSnapshot board, long cardId, CancellationToken ct = default)
    {
        if (board.DoneColumnId != 0)
        {
            await MoveAsync(board, cardId, board.DoneColumnId, ct).ConfigureAwait(false);
            return;
        }
        var task = await TaskAsync(cardId, ct).ConfigureAwait(false);
        task["done"] = true;
        await WriteAsync(HttpMethod.Post, $"/tasks/{cardId}", task, ct).ConfigureAwait(false);
    }

    private async Task<JsonObject> TaskAsync(long cardId, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Base}/tasks/{cardId}");
        return (await SendAsync(request, ct).ConfigureAwait(false)).Body as JsonObject ?? throw new BoardException(BoardProblem.Unreadable, "The board answered something Mercury couldn't read for that card.");
    }

    private async Task<JsonNode?> WriteAsync(HttpMethod method, string path, JsonNode body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, Base + path) { Content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json") };
        return (await SendAsync(request, ct).ConfigureAwait(false)).Body;
    }
}
