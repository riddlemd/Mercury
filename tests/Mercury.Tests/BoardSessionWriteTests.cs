using Mercury.Core.Groups.Board;

namespace Mercury.Tests;

public class BoardSessionWriteTests
{
    private static MemoryVikunja Board(bool done = true)
    {
        var vik = new MemoryVikunja();
        vik.AddUser(1, "mia", "Mia");
        vik.AddUser(2, "bot-scribe", "Scribe (Laptop)");
        vik.AddColumn("To-Do", isDefault: true);
        vik.AddColumn("Doing");
        vik.AddColumn("Review");
        if (done) vik.AddColumn("Done", done: true);
        return vik;
    }

    private static long Col(MemoryVikunja vik, string title) => vik.Buckets.First(b => b.Title == title).Id;

    private static async Task<BoardSession> Open(MemoryVikunja vik)
    {
        var session = new BoardSession(() => new BoardClient(new HttpClient(vik), MemoryVikunja.Host, "tok-member", "7"));
        await session.RefreshAsync();
        return session;
    }

    private static IEnumerable<string> Titles(BoardSession s, string column) => s.Snapshot!.Columns.Single(c => c.Title == column).Cards.Select(c => c.Title);

    private static int Reads(MemoryVikunja vik) => vik.Calls.Count(c => c.Path.Contains("/views/20/tasks?"));

    // ---- move ----

    [Fact]
    public async Task Given_a_card_When_moved_Then_the_board_has_it_in_the_new_column_and_the_session_was_read_again()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "To-Do"), "Task");
        var session = await Open(vik);
        var reads = Reads(vik);

        // When
        var ok = await session.MoveAsync(card, Col(vik, "Doing"));

        // Then
        Assert.True(ok);
        Assert.Equal(["Task"], Titles(session, "Doing"));
        Assert.Empty(Titles(session, "To-Do"));
        Assert.Equal(Col(vik, "Doing"), vik.ColumnOf(card));
        Assert.Equal(reads + 1, Reads(vik));
        Assert.Null(session.ActionProblem);
    }

    [Fact]
    public async Task Given_a_move_the_board_refuses_When_moved_Then_the_card_goes_back_and_the_problem_is_plain()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "To-Do"), "Task");
        var session = await Open(vik);
        vik.ReadOnly = true;

        // When
        var ok = await session.MoveAsync(card, Col(vik, "Doing"));

        // Then
        Assert.False(ok);
        Assert.Equal(["Task"], Titles(session, "To-Do"));
        Assert.Empty(Titles(session, "Doing"));
        Assert.Contains("won't let this token", session.ActionProblem);
    }

    [Fact]
    public async Task Given_a_card_moved_to_where_it_already_is_When_moved_Then_nothing_is_sent()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "To-Do"), "Task");
        var session = await Open(vik);
        var calls = vik.Calls.Count;

        // When
        var ok = await session.MoveAsync(card, Col(vik, "To-Do"));

        // Then
        Assert.True(ok);
        Assert.Equal(calls, vik.Calls.Count);
    }

    [Fact]
    public async Task Given_a_card_moved_to_done_When_the_board_is_read_again_Then_it_is_in_done()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "Review"), "Task");
        var session = await Open(vik);

        // When
        await session.MoveAsync(card, Col(vik, "Done"));

        // Then
        Assert.Equal(["Task"], Titles(session, "Done"));
        Assert.True(session.Snapshot!.Find(card)!.Done);
    }

    [Fact]
    public async Task Given_a_failed_move_that_also_cannot_be_read_back_When_moved_Then_the_old_board_stays_and_says_so()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "To-Do"), "Task");
        var session = await Open(vik);
        vik.Down = true;

        // When
        var ok = await session.MoveAsync(card, Col(vik, "Doing"));

        // Then
        Assert.False(ok);
        Assert.Equal(["Task"], Titles(session, "To-Do"));
        Assert.Contains("reach", session.ActionProblem);
    }

    // ---- create ----

    [Fact]
    public async Task Given_a_title_When_a_card_is_added_to_a_column_Then_it_shows_there_after_the_read()
    {
        // Given
        var vik = Board();
        var session = await Open(vik);

        // When
        var id = await session.CreateAsync("Fresh card", Col(vik, "Review"));

        // Then
        Assert.NotNull(id);
        Assert.Equal(["Fresh card"], Titles(session, "Review"));
        Assert.Equal(id, session.Snapshot!.Find(id!.Value)!.Id);
    }

    [Fact]
    public async Task Given_a_blank_title_When_a_card_is_added_Then_it_is_refused_with_the_reason_and_no_id()
    {
        // Given
        var vik = Board();
        var session = await Open(vik);

        // When
        var id = await session.CreateAsync("   ", Col(vik, "Review"));

        // Then
        Assert.Null(id);
        Assert.Contains("title", session.ActionProblem);
    }

    // ---- edit ----

    [Fact]
    public async Task Given_an_edited_title_and_description_When_saved_Then_the_board_has_both_and_the_description_is_html()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "Doing"), "Old", "<p>Old text</p>");
        var session = await Open(vik);

        // When
        var ok = await session.SaveAsync(card, "New", "Line one\nline two");

        // Then
        Assert.True(ok);
        Assert.Equal("New", vik.Task(card)["title"]!.ToString());
        Assert.Equal("<p>Line one<br>line two</p>", vik.Task(card)["description"]!.ToString());
        Assert.Equal(["New"], Titles(session, "Doing"));
    }

    [Fact]
    public async Task Given_a_description_left_as_it_was_When_the_title_is_saved_Then_the_rich_text_is_not_flattened()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "Doing"), "Old", "<ul><li>a</li><li>b</li></ul><p>tail</p>");
        var session = await Open(vik);

        // When
        await session.SaveAsync(card, "Newer", BoardText.ToPlain("<ul><li>a</li><li>b</li></ul><p>tail</p>"));

        // Then
        Assert.Equal("<ul><li>a</li><li>b</li></ul><p>tail</p>", vik.Task(card)["description"]!.ToString());
        Assert.Equal("Newer", vik.Task(card)["title"]!.ToString());
    }

    [Fact]
    public async Task Given_a_cleared_description_When_saved_Then_the_board_has_an_empty_one()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "Doing"), "T", "<p>Gone soon</p>");
        var session = await Open(vik);

        // When
        await session.SaveAsync(card, "T", "");

        // Then
        Assert.Equal("", vik.Task(card)["description"]!.ToString());
    }

    [Fact]
    public async Task Given_a_blank_title_When_saved_Then_it_is_refused_and_the_board_is_unchanged()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "Doing"), "Keep");
        var session = await Open(vik);

        // When
        var ok = await session.SaveAsync(card, " ", "x");

        // Then
        Assert.False(ok);
        Assert.Equal("Keep", vik.Task(card)["title"]!.ToString());
        Assert.Contains("title", session.ActionProblem);
    }

    // ---- assign, comment, hand to, archive ----

    [Fact]
    public async Task Given_a_card_When_assigned_to_a_member_Then_the_read_shows_them_holding_it()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "To-Do"), "T");
        var session = await Open(vik);

        // When
        var ok = await session.AssignAsync(card, "bot-scribe");

        // Then
        Assert.True(ok);
        Assert.Equal(["bot-scribe"], session.Snapshot!.Find(card)!.Assignees.Select(a => a.Username));
    }

    [Fact]
    public async Task Given_a_comment_When_posted_Then_the_count_on_the_card_follows_the_read()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "Doing"), "T");
        var session = await Open(vik);

        // When
        var ok = await session.CommentAsync(card, "Looks right");

        // Then
        Assert.True(ok);
        Assert.Equal(1, session.Snapshot!.Find(card)!.Comments);
    }

    [Fact]
    public async Task Given_a_hand_over_without_a_note_When_done_Then_the_comment_names_the_member()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "Doing"), "T");
        var session = await Open(vik);

        // When
        var ok = await session.HandToAsync(card, "bot-scribe", "Scribe · Laptop", "  ");

        // Then
        Assert.True(ok);
        Assert.Equal("<p>Handed to Scribe · Laptop.</p>", Assert.Single(vik.CommentsOf(card))["comment"]!.ToString());
        Assert.Equal(["bot-scribe"], session.Snapshot!.Find(card)!.Assignees.Select(a => a.Username));
    }

    [Fact]
    public async Task Given_a_hand_over_with_a_note_When_done_Then_the_note_is_the_comment()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "Doing"), "T");
        var session = await Open(vik);

        // When
        await session.HandToAsync(card, "bot-scribe", "Scribe · Laptop", "Please run the tests");

        // Then
        Assert.Equal("<p>Please run the tests</p>", Assert.Single(vik.CommentsOf(card))["comment"]!.ToString());
    }

    [Fact]
    public async Task Given_a_card_When_archived_Then_it_is_in_done_after_the_read()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "Review"), "T");
        var session = await Open(vik);

        // When
        var ok = await session.ArchiveAsync(card);

        // Then
        Assert.True(ok);
        Assert.Equal(["T"], Titles(session, "Done"));
    }

    [Fact]
    public async Task Given_a_comment_that_fails_When_posted_Then_the_problem_shows_and_the_next_success_clears_it()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "Doing"), "T");
        var session = await Open(vik);
        vik.ReadOnly = true;
        var failed = await session.CommentAsync(card, "x");
        vik.ReadOnly = false;

        // When
        var ok = await session.CommentAsync(card, "y");

        // Then
        Assert.False(failed);
        Assert.True(ok);
        Assert.Null(session.ActionProblem);
    }

    [Fact]
    public async Task Given_a_card_with_comments_When_they_are_loaded_Then_they_come_back_and_a_failure_is_null_with_a_problem()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "Doing"), "T");
        vik.AddComment(card, "mia", "<p>hello</p>");
        var session = await Open(vik);

        // When
        var comments = await session.CommentsAsync(card);
        vik.Down = true;
        var failed = await session.CommentsAsync(card);

        // Then
        Assert.Equal(["<p>hello</p>"], comments!.Select(c => c.Html));
        Assert.Null(failed);
        Assert.Contains("reach", session.ActionProblem);
    }

    [Fact]
    public async Task Given_no_token_When_a_change_is_asked_Then_it_fails_without_calling_anything()
    {
        // Given
        var session = new BoardSession(() => null);

        // When
        var moved = await session.MoveAsync(1, 2);
        var commented = await session.CommentAsync(1, "x");
        var created = await session.CreateAsync("T", 2);

        // Then
        Assert.False(moved);
        Assert.False(commented);
        Assert.Null(created);
        Assert.Contains("token", session.ActionProblem);
    }

    [Fact]
    public async Task Given_a_change_before_the_board_was_read_When_asked_Then_it_is_refused_plainly()
    {
        // Given
        var vik = Board();
        var session = new BoardSession(() => new BoardClient(new HttpClient(vik), MemoryVikunja.Host, "tok-member", "7"));

        // When
        var ok = await session.MoveAsync(1, 2);

        // Then
        Assert.False(ok);
        Assert.Contains("isn't read yet", session.ActionProblem);
        Assert.Empty(vik.Calls);
    }

    // ---- the board shown before it answers ----

    private static BoardSnapshot Shown()
    {
        var a = new BoardCard(1, "#1", "A", "", 10, [], 0, false, null, null);
        var b = new BoardCard(2, "#2", "B", "", 20, [], 0, false, null, null);
        var c = new BoardCard(3, "#3", "C", "", 20, [], 0, false, null, null);
        return new BoardSnapshot("https://board.example", "7", 20, 10, 30,
            [new BoardColumn(10, "To-Do", [a], false), new BoardColumn(20, "Doing", [b, c], false), new BoardColumn(30, "Done", [], true)], []);
    }

    [Fact]
    public void Given_a_card_When_shown_in_another_column_Then_it_leaves_its_column_and_joins_the_end_of_the_other()
    {
        // When
        var moved = Shown().Moved(1, 20);

        // Then
        Assert.Empty(moved.Columns[0].Cards);
        Assert.Equal(["B", "C", "A"], moved.Columns[1].Cards.Select(c => c.Title));
        Assert.Equal(20, moved.Find(1)!.ColumnId);
        Assert.False(moved.Find(1)!.Done);
    }

    [Fact]
    public void Given_a_card_When_shown_in_the_done_column_Then_it_reads_as_done_and_out_of_it_as_open()
    {
        // When
        var inDone = Shown().Moved(2, 30);
        var back = inDone.Moved(2, 10);

        // Then
        Assert.True(inDone.Find(2)!.Done);
        Assert.Equal(["C"], inDone.Columns[1].Cards.Select(c => c.Title));
        Assert.False(back.Find(2)!.Done);
        Assert.Equal(["A", "B"], back.Columns[0].Cards.Select(c => c.Title));
    }

    [Fact]
    public void Given_a_card_or_column_the_board_does_not_have_When_shown_moved_Then_the_board_is_unchanged()
    {
        // Given
        var board = Shown();

        // When / Then
        Assert.Same(board, board.Moved(99, 20));
        Assert.Same(board, board.Moved(1, 99));
    }

    [Fact]
    public async Task Given_a_board_that_makes_a_card_without_naming_it_When_created_Then_it_says_to_refresh()
    {
        // Given
        var handler = new Answer("""{"message":"ok"}""");
        var client = new BoardClient(new HttpClient(handler), MemoryVikunja.Host, "tok-member", "7");
        var board = new BoardSnapshot(MemoryVikunja.Host, "7", 20, 1, 0, [new BoardColumn(1, "To-Do", [], false)], []);

        // When
        var failure = await Assert.ThrowsAsync<BoardException>(() => client.CreateAsync(board, "T", null));

        // Then
        Assert.Equal(BoardProblem.Unreadable, failure.Problem);
        Assert.Contains("Refresh", failure.Message);
    }

    private sealed class Answer(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(body) });
    }

    [Fact]
    public void Given_a_card_When_shown_moved_within_its_own_column_Then_it_goes_to_the_end_once()
    {
        // When
        var moved = Shown().Moved(2, 20);

        // Then
        Assert.Equal(["C", "B"], moved.Columns[1].Cards.Select(c => c.Title));
    }

    [Fact]
    public async Task Given_a_move_When_the_board_has_not_answered_yet_Then_the_card_already_shows_in_the_new_column()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "To-Do"), "Task");
        var session = await Open(vik);
        var firstSeen = (string?)null;
        session.Changed += () => firstSeen ??= string.Join(",", Titles(session, "Doing"));

        // When
        await session.MoveAsync(card, Col(vik, "Doing"));

        // Then
        Assert.Equal("Task", firstSeen);
    }

    [Fact]
    public async Task Given_an_archive_When_the_board_has_not_answered_yet_Then_the_card_already_shows_in_done()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "Review"), "Task");
        var session = await Open(vik);
        var firstSeen = (string?)null;
        session.Changed += () => firstSeen ??= string.Join(",", Titles(session, "Done"));

        // When
        await session.ArchiveAsync(card);

        // Then
        Assert.Equal("Task", firstSeen);
    }

    [Fact]
    public async Task Given_a_shown_problem_When_dismissed_Then_it_is_gone_and_listeners_are_told()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "Doing"), "T");
        var session = await Open(vik);
        vik.ReadOnly = true;
        await session.CommentAsync(card, "x");
        var told = 0;
        session.Changed += () => told++;

        // When
        session.DismissProblem();

        // Then
        Assert.Null(session.ActionProblem);
        Assert.Equal(1, told);
    }

    [Fact]
    public async Task Given_no_token_When_a_change_is_refused_Then_listeners_are_told_so_the_problem_shows()
    {
        // Given
        var session = new BoardSession(() => null);
        var told = 0;
        session.Changed += () => told++;

        // When
        await session.CommentAsync(1, "x");

        // Then
        Assert.Equal(1, told);
    }

    [Fact]
    public async Task Given_no_token_When_comments_are_asked_Then_they_are_null_with_the_reason()
    {
        // Given
        var session = new BoardSession(() => null);

        // When
        var comments = await session.CommentsAsync(1);

        // Then
        Assert.Null(comments);
        Assert.Contains("token", session.ActionProblem);
    }

    [Fact]
    public async Task Given_a_change_When_it_finishes_Then_listeners_are_told_so_the_page_redraws()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "To-Do"), "T");
        var session = await Open(vik);
        var told = 0;
        session.Changed += () => told++;

        // When
        await session.MoveAsync(card, Col(vik, "Doing"));

        // Then
        Assert.True(told >= 2, "told for the move shown at once and for the read after it");
    }
}
