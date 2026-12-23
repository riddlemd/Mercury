namespace Mercury.Core.Groups.Board;

public sealed partial class BoardSession
{
    /// <summary>Why the last change the person asked for didn't work, in plain words; null once one works.</summary>
    public string? ActionProblem { get; private set; }

    /// <summary>Drops the shown change problem (the person read it).</summary>
    public void DismissProblem()
    {
        ActionProblem = null;
        Changed?.Invoke();
    }

    /// <summary>Moves a card to a column: shown at once, then asked of the board; if the board refuses the card goes back.</summary>
    public async Task<bool> MoveAsync(long cardId, long columnId, CancellationToken ct = default)
    {
        if (Snapshot?.Find(cardId) is { } card && card.ColumnId == columnId) return true;
        return await ActAsync((client, board) => client.MoveAsync(board, cardId, columnId, ct), board => board.Moved(cardId, columnId), ct).ConfigureAwait(false);
    }

    /// <summary>Adds an unassigned card to a column; returns its id, or null when it wasn't made.</summary>
    public async Task<long?> CreateAsync(string title, long columnId, CancellationToken ct = default)
    {
        long? made = null;
        await ActAsync(async (client, board) => made = await client.CreateAsync(board, title, columnId, ct).ConfigureAwait(false), null, ct).ConfigureAwait(false);
        return made;
    }

    /// <summary>Saves a card's title and description (plain text); a description left as it was is not sent, so rich text isn't flattened.</summary>
    public Task<bool> SaveAsync(long cardId, string title, string description, CancellationToken ct = default) =>
        ActAsync((client, board) =>
        {
            var original = board.Find(cardId)?.Description ?? "";
            return client.UpdateAsync(cardId, title, BoardText.Unchanged(original, description) ? null : BoardText.ToHtml(description), ct);
        }, null, ct);

    /// <summary>Gives the card to a board account, or to nobody (null). The assignment is what wakes a member.</summary>
    public Task<bool> AssignAsync(long cardId, string? username, CancellationToken ct = default) =>
        ActAsync((client, board) => client.AssignAsync(board, cardId, username, ct), null, ct);

    public Task<bool> CommentAsync(long cardId, string text, CancellationToken ct = default) =>
        ActAsync((client, _) => client.CommentAsync(cardId, text, ct), null, ct);

    /// <summary>Assigns the card to a member and comments in one step; without a note the comment says who it was handed to.</summary>
    public Task<bool> HandToAsync(long cardId, string username, string memberName, string note, CancellationToken ct = default) =>
        ActAsync((client, board) => client.HandToAsync(board, cardId, username, note.Trim().Length > 0 ? note : $"Handed to {memberName}.", ct), null, ct);

    public Task<bool> ArchiveAsync(long cardId, CancellationToken ct = default) =>
        ActAsync((client, board) => client.ArchiveAsync(board, cardId, ct), board => Snapshot?.DoneColumnId is > 0 and var done ? board.Moved(cardId, done) : board, ct);

    /// <summary>A card's comments; null (with <see cref="ActionProblem"/>) when they couldn't be read.</summary>
    public async Task<IReadOnlyList<BoardComment>?> CommentsAsync(long cardId, CancellationToken ct = default)
    {
        if (connect() is not { } client)
        {
            Fail(NoTokenProblem);
            return null;
        }
        try { return await client.CommentsAsync(cardId, ct).ConfigureAwait(false); }
        catch (BoardException e)
        {
            Fail(e.Message);
            return null;
        }
    }

    private const string NoTokenProblem = "Add your Vikunja token in Board settings first.";

    // One change: needs the person's token and a board already read; may show its result at once; then the board is read again
    // whatever happened, so what is shown is what the board holds (and a refused change puts the old board back).
    private async Task<bool> ActAsync(Func<BoardClient, BoardSnapshot, Task> act, Func<BoardSnapshot, BoardSnapshot>? show, CancellationToken ct)
    {
        if (connect() is not { } client)
        {
            Fail(NoTokenProblem);
            return false;
        }
        if (Snapshot is not { } before)
        {
            Fail("The board isn't read yet.");
            return false;
        }
        if (show is not null)
        {
            Snapshot = show(before);
            Changed?.Invoke();
        }
        var ok = true;
        try
        {
            await act(client, before).ConfigureAwait(false);
            ActionProblem = null;
        }
        catch (BoardException e)
        {
            ok = false;
            ActionProblem = e.Message;
            Snapshot = before;
        }
        await RefreshAsync(ct).ConfigureAwait(false);
        return ok;
    }

    private void Fail(string problem)
    {
        ActionProblem = problem;
        Changed?.Invoke();
    }
}
