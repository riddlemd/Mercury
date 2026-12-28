using System.Net;
using Mercury.Core.Groups.Board;

namespace Mercury.Tests;

public class BoardClientReadTests
{
    private const string Token = "tok-member";

    private static MemoryVikunja Board(bool backlog = true, bool review = true)
    {
        var vik = new MemoryVikunja();
        vik.AddUser(1, "mia", "Mia");
        vik.AddUser(2, "bot-scribe", "Scribe (Laptop)");
        if (backlog) vik.AddColumn("Backlog");
        vik.AddColumn("To-Do", isDefault: true);
        vik.AddColumn("Doing");
        if (review) vik.AddColumn("Review");
        vik.AddColumn("Done", done: true);
        return vik;
    }

    private static BoardClient Client(MemoryVikunja vik, string? token = Token, string project = "7") =>
        new(new HttpClient(vik), MemoryVikunja.Host + "/", token ?? "", project);

    private static long Col(MemoryVikunja vik, string title) => vik.Buckets.First(b => b.Title == title).Id;

    [Fact]
    public async Task Given_a_board_with_cards_When_read_Then_columns_come_in_the_boards_order_with_their_cards()
    {
        // Given
        var vik = Board();
        vik.AddCard(Col(vik, "To-Do"), "Build the thing", "<p>Details</p>", ["bot-scribe"]);
        vik.AddCard(Col(vik, "Doing"), "Test the thing");

        // When
        var board = await Client(vik).ReadAsync();

        // Then
        Assert.Equal(["Backlog", "To-Do", "Doing", "Review", "Done"], board.Columns.Select(c => c.Title));
        var todo = Assert.Single(board.Columns[1].Cards);
        Assert.Equal("Build the thing", todo.Title);
        Assert.Equal("<p>Details</p>", todo.Description);
        Assert.Equal("bot-scribe", Assert.Single(todo.Assignees).Username);
        Assert.Equal(board.Columns[1].Id, todo.ColumnId);
        Assert.Empty(Assert.Single(board.Columns[2].Cards).Assignees);
    }

    [Fact]
    public async Task Given_a_board_without_backlog_or_review_When_read_Then_only_its_own_columns_show()
    {
        // Given
        var vik = Board(backlog: false, review: false);

        // When
        var board = await Client(vik).ReadAsync();

        // Then
        Assert.Equal(["To-Do", "Doing", "Done"], board.Columns.Select(c => c.Title));
        Assert.DoesNotContain(board.Columns, c => c.IsBacklog || c.IsReview);
    }

    [Fact]
    public async Task Given_a_board_with_a_done_bucket_When_read_Then_only_that_column_is_the_done_one_and_the_ids_are_kept()
    {
        // Given
        var vik = Board();

        // When
        var board = await Client(vik).ReadAsync();

        // Then
        Assert.Equal(["Done"], board.Columns.Where(c => c.IsDone).Select(c => c.Title));
        Assert.Equal(Col(vik, "Done"), board.DoneColumnId);
        Assert.Equal(Col(vik, "To-Do"), board.DefaultColumnId);
        Assert.Equal(vik.ViewId, board.ViewId);
        Assert.Equal("7", board.Project);
    }

    [Fact]
    public async Task Given_cards_with_comments_When_read_Then_each_card_carries_its_comment_count()
    {
        // Given
        var vik = Board();
        var commented = vik.AddCard(Col(vik, "Doing"), "Has talk");
        vik.AddCard(Col(vik, "Doing"), "Quiet");
        vik.AddComment(commented, "mia", "<p>one</p>");
        vik.AddComment(commented, "bot-scribe", "<p>two</p>");

        // When
        var board = await Client(vik).ReadAsync();

        // Then
        var doing = board.Columns.Single(c => c.Title == "Doing");
        Assert.Equal([2, 0], doing.Cards.Select(c => c.Comments));
    }

    [Fact]
    public async Task Given_a_view_kind_written_as_its_number_When_read_Then_it_is_still_the_kanban()
    {
        // Given
        var vik = Board();
        vik.ViewKind = 3;

        // When
        var board = await Client(vik).ReadAsync();

        // Then
        Assert.Equal(5, board.Columns.Count);
    }

    [Fact]
    public async Task Given_a_project_without_a_kanban_view_When_read_Then_it_says_so_in_plain_words()
    {
        // Given
        var vik = Board();
        vik.NoKanban = true;

        // When
        var failure = await Assert.ThrowsAsync<BoardException>(() => Client(vik).ReadAsync());

        // Then
        Assert.Equal(BoardProblem.Setup, failure.Problem);
        Assert.Contains("kanban", failure.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("all")]
    public async Task Given_no_numeric_project_When_read_Then_it_asks_for_the_project_id_and_calls_nothing(string project)
    {
        // Given
        var vik = Board();

        // When
        var failure = await Assert.ThrowsAsync<BoardException>(() => Client(vik, project: project).ReadAsync());

        // Then
        Assert.Equal(BoardProblem.Setup, failure.Problem);
        Assert.Contains("project", failure.Message);
        Assert.Empty(vik.Calls);
    }

    [Fact]
    public async Task Given_a_column_with_more_cards_than_a_page_When_read_Then_every_page_is_read()
    {
        // Given
        var vik = Board();
        vik.PageCap = 2;
        var todo = Col(vik, "To-Do");
        for (var i = 1; i <= 5; i++) vik.AddCard(todo, $"Card {i}");
        vik.AddCard(Col(vik, "Doing"), "Other");

        // When
        var board = await Client(vik).ReadAsync();

        // Then
        Assert.Equal(["Card 1", "Card 2", "Card 3", "Card 4", "Card 5"], board.Columns.Single(c => c.Title == "To-Do").Cards.Select(c => c.Title));
        Assert.Single(board.Columns.Single(c => c.Title == "Doing").Cards);
        Assert.Equal(3, vik.Calls.Count(c => c.Path.Contains("/views/20/tasks?")));
    }

    [Fact]
    public async Task Given_a_board_whose_bucket_list_comes_back_empty_When_read_Then_the_columns_come_from_the_tasks_answer()
    {
        // Given
        var vik = Board();
        vik.NoBucketList = true;
        vik.AddCard(Col(vik, "Doing"), "X");

        // When
        var board = await Client(vik).ReadAsync();

        // Then
        Assert.Equal(["Backlog", "To-Do", "Doing", "Review", "Done"], board.Columns.Select(c => c.Title));
        Assert.Single(board.Columns[2].Cards);
    }

    [Fact]
    public void Given_a_task_without_an_identifier_When_made_into_a_card_Then_it_is_known_by_its_number()
    {
        // Given
        var task = System.Text.Json.Nodes.JsonNode.Parse("""{"id": 12, "title": "T"}""")!.AsObject();

        // When
        var card = BoardCard.From(task, 5);

        // Then
        Assert.Equal("#12", card.Identifier);
        Assert.Equal(5, card.ColumnId);
    }

    [Fact]
    public async Task Given_a_board_that_ignores_the_page_number_When_read_Then_reading_ends_instead_of_looping()
    {
        // Given
        var vik = Board();
        vik.PageCap = 1;
        vik.IgnorePage = true;
        var todo = Col(vik, "To-Do");
        vik.AddCard(todo, "A");
        vik.AddCard(todo, "B");
        vik.AddCard(todo, "C");
        vik.AddCard(todo, "D");

        // When
        var board = await Client(vik).ReadAsync();

        // Then
        Assert.Equal(["A"], board.Columns.Single(c => c.Title == "To-Do").Cards.Select(c => c.Title));
        Assert.Equal(2, vik.Calls.Count(c => c.Path.Contains("/views/20/tasks?")));
    }

    [Fact]
    public async Task Given_a_card_never_marked_done_When_read_Then_its_done_time_is_unknown_and_a_set_one_is_kept()
    {
        // Given
        var vik = Board();
        vik.AddCard(Col(vik, "Doing"), "Open");
        vik.AddCard(Col(vik, "Done"), "Shipped", done: true, doneAt: "2026-12-19T08:00:00Z");

        // When
        var board = await Client(vik).ReadAsync();

        // Then
        Assert.Null(board.Columns.Single(c => c.Title == "Doing").Cards[0].DoneAt);
        var shipped = board.Columns.Single(c => c.Title == "Done").Cards[0];
        Assert.True(shipped.Done);
        Assert.Equal(DateTimeOffset.Parse("2026-12-19T08:00:00Z"), shipped.DoneAt);
    }

    [Fact]
    public async Task Given_a_project_with_users_When_read_Then_the_people_come_with_their_ids()
    {
        // Given
        var vik = Board();

        // When
        var board = await Client(vik).ReadAsync();

        // Then
        Assert.Equal([("mia", 1L), ("bot-scribe", 2L)], board.People.Select(p => (p.Username, p.Id)));
    }

    [Fact]
    public async Task Given_a_board_that_will_not_list_the_projects_users_When_read_Then_the_board_still_shows_without_people()
    {
        // Given
        var vik = Board();
        vik.AddCard(Col(vik, "Doing"), "Still here");
        vik.Forbid = $"GET /projects/{vik.ProjectId}/users";

        // When
        var board = await Client(vik).ReadAsync();

        // Then
        Assert.Empty(board.People);
        Assert.Single(board.Columns.Single(c => c.Title == "Doing").Cards);
    }

    [Fact]
    public async Task Given_a_read_When_it_runs_Then_it_only_gets_and_sends_the_token_as_a_bearer_and_asks_for_comment_counts()
    {
        // Given
        var vik = Board();
        vik.AddCard(Col(vik, "Doing"), "X");

        // When
        await Client(vik).ReadAsync();

        // Then
        Assert.All(vik.Calls, c => { Assert.Equal("GET", c.Method); Assert.Equal(Token, c.Bearer); });
        Assert.Contains(vik.Calls, c => c.Path.Contains("/views/20/tasks?") && c.Path.Contains("expand=comment_count") && c.Path.Contains("per_page=100"));
    }

    [Fact]
    public async Task Given_a_token_the_board_refuses_When_read_Then_the_problem_says_so_and_never_holds_the_token()
    {
        // Given
        var vik = Board();

        // When
        var failure = await Assert.ThrowsAsync<BoardException>(() => Client(vik, "tok-wrong-secret").ReadAsync());

        // Then
        Assert.Equal(BoardProblem.Rejected, failure.Problem);
        Assert.DoesNotContain("tok-wrong-secret", failure.Message);
        Assert.Contains("token", failure.Message);
    }

    [Fact]
    public async Task Given_a_token_that_may_not_read_the_project_When_read_Then_it_is_forbidden_not_rejected()
    {
        // Given
        var vik = Board();
        vik.Forbid = $"GET /projects/{vik.ProjectId}/views";

        // When
        var failure = await Assert.ThrowsAsync<BoardException>(() => Client(vik).ReadAsync());

        // Then
        Assert.Equal(BoardProblem.Forbidden, failure.Problem);
    }

    [Fact]
    public async Task Given_a_project_that_is_not_there_When_read_Then_it_is_not_found()
    {
        // Given
        var vik = Board();

        // When
        var failure = await Assert.ThrowsAsync<BoardException>(() => Client(vik, project: "99").ReadAsync());

        // Then
        Assert.Equal(BoardProblem.NotFound, failure.Problem);
    }

    [Fact]
    public async Task Given_a_board_that_is_down_When_read_Then_it_is_unreachable_in_plain_words()
    {
        // Given
        var vik = Board();
        vik.Down = true;

        // When
        var failure = await Assert.ThrowsAsync<BoardException>(() => Client(vik).ReadAsync());

        // Then
        Assert.Equal(BoardProblem.Unreachable, failure.Problem);
        Assert.DoesNotContain("HttpRequestException", failure.Message);
    }

    [Fact]
    public async Task Given_a_board_that_errors_When_read_Then_the_problem_names_the_status_without_a_dump()
    {
        // Given
        var vik = Board();
        vik.Status = 500;

        // When
        var failure = await Assert.ThrowsAsync<BoardException>(() => Client(vik).ReadAsync());

        // Then
        Assert.Equal(BoardProblem.Unreachable, failure.Problem);
        Assert.Contains("500", failure.Message);
    }

    [Fact]
    public async Task Given_a_board_that_redirects_to_another_host_When_read_Then_nothing_follows_and_the_token_stays_home()
    {
        // Given
        var vik = Board();
        vik.RedirectTo = "https://elsewhere.example/api/v1/user";

        // When
        var failure = await Assert.ThrowsAsync<BoardException>(() => Client(vik).ReadAsync());

        // Then
        Assert.Equal(BoardProblem.Unreadable, failure.Problem);
        Assert.All(vik.Calls, c => Assert.StartsWith("/api/v1/", c.Path));
    }

    [Fact]
    public async Task Given_an_answer_that_is_not_json_When_read_Then_it_is_unreadable()
    {
        // Given
        var handler = new Fixed(HttpStatusCode.OK, "<html>login</html>");

        // When
        var failure = await Assert.ThrowsAsync<BoardException>(() => new BoardClient(new HttpClient(handler), MemoryVikunja.Host, Token, "7").ReadAsync());

        // Then
        Assert.Equal(BoardProblem.Unreadable, failure.Problem);
        Assert.DoesNotContain("login", failure.Message);
    }

    private sealed class Fixed(HttpStatusCode code, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body) });
    }

    private sealed class Timeout : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromException<HttpResponseMessage>(new TaskCanceledException("the request timed out"));
    }

    [Fact]
    public async Task Given_a_board_that_times_out_When_read_Then_it_says_it_did_not_answer_in_time()
    {
        // When
        var failure = await Assert.ThrowsAsync<BoardException>(() => new BoardClient(new HttpClient(new Timeout()), MemoryVikunja.Host, Token, "7").ReadAsync());

        // Then
        Assert.Equal(BoardProblem.Unreachable, failure.Problem);
        Assert.Contains("in time", failure.Message);
    }

    [Fact]
    public async Task Given_a_read_the_caller_cancels_When_it_runs_Then_the_cancellation_is_not_reported_as_a_board_problem()
    {
        // Given
        using var stop = new CancellationTokenSource();
        await stop.CancelAsync();

        // When / Then
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Client(Board()).ReadAsync(stop.Token));
    }

    [Fact]
    public async Task Given_a_board_with_padded_column_titles_When_read_Then_the_titles_are_trimmed_and_the_project_page_is_known()
    {
        // Given
        var vik = new MemoryVikunja();
        vik.AddColumn("  To-Do ", isDefault: true);

        // When
        var board = await Client(vik).ReadAsync();

        // Then
        Assert.Equal("To-Do", board.Columns[0].Title);
        Assert.Equal("https://board.example/projects/7", board.ProjectUrl);
    }
}
