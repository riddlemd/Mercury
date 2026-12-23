using Mercury.Core.Groups.Board;

namespace Mercury.Tests;

public class BoardSessionTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-23T09:00:00Z");

    private static MemoryVikunja Board()
    {
        var vik = new MemoryVikunja();
        vik.AddColumn("To-Do", isDefault: true);
        vik.AddColumn("Done", done: true);
        return vik;
    }

    private static BoardClient Client(MemoryVikunja vik, string token = "tok-member") => new(new HttpClient(vik), MemoryVikunja.Host, token, "7");

    [Fact]
    public async Task Given_no_token_When_refreshed_Then_the_board_asks_for_one_and_calls_nothing()
    {
        // Given
        var vik = Board();
        var session = new BoardSession(() => null);

        // When
        await session.RefreshAsync();

        // Then
        Assert.Equal(BoardPhase.NoToken, session.Phase);
        Assert.Null(session.Snapshot);
        Assert.Empty(vik.Calls);
    }

    [Fact]
    public async Task Given_a_working_token_When_refreshed_Then_the_board_is_ready_with_the_time_it_was_read()
    {
        // Given
        var vik = Board();
        var now = T0;
        var session = new BoardSession(() => Client(vik), () => now);

        // When
        await session.RefreshAsync();

        // Then
        Assert.Equal(BoardPhase.Ready, session.Phase);
        Assert.Equal(2, session.Snapshot!.Columns.Count);
        Assert.Equal(T0, session.LastRead);
        Assert.False(session.Stale);
        Assert.Null(session.Problem);
    }

    [Fact]
    public async Task Given_a_board_that_cannot_be_read_at_first_When_refreshed_Then_it_fails_with_a_plain_problem_and_no_board()
    {
        // Given
        var vik = Board();
        var session = new BoardSession(() => Client(vik, "tok-wrong"));

        // When
        await session.RefreshAsync();

        // Then
        Assert.Equal(BoardPhase.Failed, session.Phase);
        Assert.Null(session.Snapshot);
        Assert.Contains("token", session.Problem);
    }

    [Fact]
    public async Task Given_a_board_read_before_When_a_later_read_fails_Then_the_old_board_stays_marked_stale_with_the_problem()
    {
        // Given
        var vik = Board();
        vik.AddCard(vik.Buckets[0].Id, "Kept");
        var now = T0;
        var session = new BoardSession(() => Client(vik), () => now);
        await session.RefreshAsync();
        vik.Down = true;
        now = T0.AddMinutes(5);

        // When
        await session.RefreshAsync();

        // Then
        Assert.Equal(BoardPhase.Ready, session.Phase);
        Assert.True(session.Stale);
        Assert.Equal("Kept", session.Snapshot!.Columns[0].Cards[0].Title);
        Assert.Equal(T0, session.LastRead);
        Assert.Contains("reach", session.Problem);
    }

    [Fact]
    public async Task Given_a_stale_board_When_the_next_read_works_Then_the_stale_mark_and_problem_clear_and_the_time_moves()
    {
        // Given
        var vik = Board();
        var now = T0;
        var session = new BoardSession(() => Client(vik), () => now);
        await session.RefreshAsync();
        vik.Down = true;
        await session.RefreshAsync();
        vik.Down = false;
        now = T0.AddMinutes(1);

        // When
        await session.RefreshAsync();

        // Then
        Assert.False(session.Stale);
        Assert.Null(session.Problem);
        Assert.Equal(T0.AddMinutes(1), session.LastRead);
    }

    [Fact]
    public async Task Given_a_board_read_before_When_the_token_is_removed_Then_the_board_goes_back_to_asking_for_one()
    {
        // Given
        var vik = Board();
        BoardClient? client = Client(vik);
        var session = new BoardSession(() => client);
        await session.RefreshAsync();
        client = null;

        // When
        await session.RefreshAsync();

        // Then
        Assert.Equal(BoardPhase.NoToken, session.Phase);
        Assert.Null(session.Snapshot);
    }

    [Fact]
    public async Task Given_a_refresh_When_it_finishes_Then_listeners_are_told()
    {
        // Given
        var session = new BoardSession(() => Client(Board()));
        var told = 0;
        session.Changed += () => told++;

        // When
        await session.RefreshAsync();

        // Then
        Assert.True(told >= 2, "told when loading starts and when it ends");
    }

    [Fact]
    public async Task Given_a_first_read_When_it_is_running_Then_the_phase_is_loading()
    {
        // Given
        var vik = Board();
        BoardPhase? during = null;
        BoardSession? session = null;
        session = new BoardSession(() => Client(vik));
        session.Changed += () => during ??= session.Phase;

        // When
        await session.RefreshAsync();

        // Then
        Assert.Equal(BoardPhase.Loading, during);
    }

    [Fact]
    public void Given_a_new_session_When_filters_are_set_Then_they_are_kept_and_announced()
    {
        // Given
        var session = new BoardSession(() => null);
        var told = 0;
        session.Changed += () => told++;

        // When
        session.SetMember("mia");
        session.SetDoneAll(true);

        // Then
        Assert.Equal("mia", session.Member);
        Assert.True(session.DoneAll);
        Assert.Equal(2, told);
    }

    [Fact]
    public void Given_a_new_session_When_read_Then_it_shows_all_members_and_a_folded_done()
    {
        // Given
        var session = new BoardSession(() => null);

        // When / Then
        Assert.Null(session.Member);
        Assert.False(session.DoneAll);
    }
}
