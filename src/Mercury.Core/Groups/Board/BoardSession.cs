namespace Mercury.Core.Groups.Board;

public enum BoardPhase { NoToken, Loading, Ready, Failed }

/// <summary>
/// One group's board as the tab shows it: the last good read, whether it is current, and the person's filter choices. A read that
/// fails after a good one keeps the old board and marks it stale with the reason, so the tab never goes blank or shows a raw error.
/// </summary>
public sealed partial class BoardSession(Func<BoardClient?> connect, Func<DateTimeOffset>? clock = null)
{
    private readonly Func<DateTimeOffset> _now = clock ?? (() => DateTimeOffset.UtcNow);

    public event Action? Changed;

    public BoardPhase Phase { get; private set; } = BoardPhase.Loading;

    public BoardSnapshot? Snapshot { get; private set; }

    /// <summary>Why the last read failed, in plain words; null when it worked.</summary>
    public string? Problem { get; private set; }

    /// <summary>The board shown is older than the last read attempt, which failed.</summary>
    public bool Stale { get; private set; }

    public DateTimeOffset? LastRead { get; private set; }

    /// <summary>The member filter: null = everyone, <see cref="BoardLayout.Unassigned"/>, or a board username.</summary>
    public string? Member { get; private set; }

    public bool DoneAll { get; private set; }

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        if (connect() is not { } client)
        {
            (Phase, Snapshot, Problem, Stale, LastRead) = (BoardPhase.NoToken, null, null, false, null);
            Changed?.Invoke();
            return;
        }
        // The first read shows "loading"; a later one redraws only when it ends, so a board never flickers under a drag.
        if (Snapshot is null)
        {
            Phase = BoardPhase.Loading;
            Changed?.Invoke();
        }
        try
        {
            Snapshot = await client.ReadAsync(ct).ConfigureAwait(false);
            (Phase, Problem, Stale, LastRead) = (BoardPhase.Ready, null, false, _now());
        }
        catch (BoardException e)
        {
            Problem = e.Message;
            Stale = Snapshot is not null;
            Phase = Snapshot is null ? BoardPhase.Failed : BoardPhase.Ready;
        }
        Changed?.Invoke();
    }

    public void SetMember(string? member)
    {
        Member = member;
        Changed?.Invoke();
    }

    public void SetDoneAll(bool all)
    {
        DoneAll = all;
        Changed?.Invoke();
    }
}
