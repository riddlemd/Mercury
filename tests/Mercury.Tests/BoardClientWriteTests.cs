using Mercury.Core.Groups.Board;

namespace Mercury.Tests;

public class BoardClientWriteTests
{
    private const string Token = "tok-member";

    private static MemoryVikunja Board(bool done = true)
    {
        var vik = new MemoryVikunja();
        vik.AddUser(1, "mia", "Mia");
        vik.AddUser(2, "bot-scribe", "Scribe (Laptop)");
        vik.AddUser(3, "bot-tower", "Tower");
        vik.AddColumn("To-Do", isDefault: true);
        vik.AddColumn("Doing");
        vik.AddColumn("Review");
        if (done) vik.AddColumn("Done", done: true);
        return vik;
    }

    private static BoardClient Client(MemoryVikunja vik, string token = Token) => new(new HttpClient(vik), MemoryVikunja.Host, token, "7");

    private static long Col(MemoryVikunja vik, string title) => vik.Buckets.First(b => b.Title == title).Id;

    private static async Task<(BoardClient Client, BoardSnapshot Board)> Open(MemoryVikunja vik)
    {
        var client = Client(vik);
        return (client, await client.ReadAsync());
    }

    private static IEnumerable<(string Method, string Path, string? Bearer, System.Text.Json.Nodes.JsonNode? Body)> Writes(MemoryVikunja vik) => vik.Calls.Where(c => c.Method != "GET");

    // ---- move ----

    [Fact]
    public async Task Given_a_card_in_one_column_When_moved_Then_the_board_puts_it_in_the_other_with_the_view_and_bucket_named()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "To-Do"), "Task");
        var (client, board) = await Open(vik);

        // When
        await client.MoveAsync(board, card, Col(vik, "Doing"));

        // Then
        Assert.Equal(Col(vik, "Doing"), vik.ColumnOf(card));
        var call = Assert.Single(Writes(vik));
        Assert.Equal($"/api/v1/projects/7/views/20/buckets/{Col(vik, "Doing")}/tasks", call.Path);
        Assert.Equal(Token, call.Bearer);
        Assert.Equal(card, call.Body!["task_id"]!.GetValue<long>());
    }

    [Fact]
    public async Task Given_a_card_dropped_into_the_done_column_When_moved_Then_the_board_marks_it_done_and_moving_it_out_reopens_it()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "Review"), "Task");
        var (client, board) = await Open(vik);

        // When
        await client.MoveAsync(board, card, Col(vik, "Done"));
        var done = vik.Task(card)["done"]!.GetValue<bool>();
        await client.MoveAsync(board, card, Col(vik, "Doing"));

        // Then
        Assert.True(done);
        Assert.False(vik.Task(card)["done"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Given_a_token_that_may_only_read_When_a_card_is_moved_Then_it_is_forbidden_in_plain_words()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "To-Do"), "Task");
        var (client, board) = await Open(vik);
        vik.ReadOnly = true;

        // When
        var failure = await Assert.ThrowsAsync<BoardException>(() => client.MoveAsync(board, card, Col(vik, "Doing")));

        // Then
        Assert.Equal(BoardProblem.Forbidden, failure.Problem);
        Assert.Equal(Col(vik, "To-Do"), vik.ColumnOf(card));
    }

    // ---- archive ----

    [Fact]
    public async Task Given_a_board_with_a_done_column_When_a_card_is_archived_Then_it_moves_to_the_done_column_and_is_done()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "Review"), "Task");
        var (client, board) = await Open(vik);

        // When
        await client.ArchiveAsync(board, card);

        // Then
        Assert.Equal(Col(vik, "Done"), vik.ColumnOf(card));
        Assert.True(vik.Task(card)["done"]!.GetValue<bool>());
        Assert.Single(Writes(vik));
    }

    [Fact]
    public async Task Given_a_board_without_a_done_column_When_a_card_is_archived_Then_the_whole_task_is_sent_back_marked_done()
    {
        // Given
        var vik = Board(done: false);
        var card = vik.AddCard(Col(vik, "Review"), "Keep my title", "<p>Keep me</p>");
        vik.Task(card)["priority"] = 3;
        var (client, board) = await Open(vik);

        // When
        await client.ArchiveAsync(board, card);

        // Then
        var task = vik.Task(card);
        Assert.True(task["done"]!.GetValue<bool>());
        Assert.Equal("Keep my title", task["title"]!.ToString());
        Assert.Equal("<p>Keep me</p>", task["description"]!.ToString());
        Assert.Equal(3, task["priority"]!.GetValue<int>());
    }

    // ---- create ----

    [Fact]
    public async Task Given_a_title_for_the_default_column_When_a_card_is_created_Then_it_is_added_there_without_a_move()
    {
        // Given
        var vik = Board();
        var (client, board) = await Open(vik);

        // When
        var id = await client.CreateAsync(board, "  New thing ", null);

        // Then
        Assert.Equal("New thing", vik.Task(id)["title"]!.ToString());
        Assert.Equal(Col(vik, "To-Do"), vik.ColumnOf(id));
        Assert.Single(Writes(vik));
        Assert.Equal("/api/v1/projects/7/tasks", Writes(vik).Single().Path);
    }

    [Fact]
    public async Task Given_a_title_for_another_column_When_a_card_is_created_Then_it_is_added_and_moved_there()
    {
        // Given
        var vik = Board();
        var (client, board) = await Open(vik);

        // When
        var id = await client.CreateAsync(board, "Urgent", Col(vik, "Review"));

        // Then
        Assert.Equal(Col(vik, "Review"), vik.ColumnOf(id));
        Assert.Equal(2, Writes(vik).Count());
    }

    [Fact]
    public async Task Given_a_card_created_in_the_default_column_by_id_When_created_Then_no_move_is_made()
    {
        // Given
        var vik = Board();
        var (client, board) = await Open(vik);

        // When
        await client.CreateAsync(board, "Same place", Col(vik, "To-Do"));

        // Then
        Assert.Single(Writes(vik));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Given_a_blank_title_When_a_card_is_created_Then_it_is_refused_before_anything_is_sent(string title)
    {
        // Given
        var vik = Board();
        var (client, board) = await Open(vik);

        // When
        var failure = await Assert.ThrowsAsync<BoardException>(() => client.CreateAsync(board, title, null));

        // Then
        Assert.Equal(BoardProblem.Setup, failure.Problem);
        Assert.Empty(Writes(vik));
    }

    // ---- edit ----

    [Fact]
    public async Task Given_a_card_with_other_fields_When_its_title_and_description_change_Then_the_rest_of_the_task_is_kept()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "Doing"), "Old title", "<p>Old</p>");
        vik.Task(card)["priority"] = 4;
        vik.Task(card)["due_date"] = "2026-12-30T00:00:00Z";
        var (client, _) = await Open(vik);

        // When
        await client.UpdateAsync(card, "New title", "<p>New</p>");

        // Then
        var task = vik.Task(card);
        Assert.Equal("New title", task["title"]!.ToString());
        Assert.Equal("<p>New</p>", task["description"]!.ToString());
        Assert.Equal(4, task["priority"]!.GetValue<int>());
        Assert.Equal("2026-12-30T00:00:00Z", task["due_date"]!.ToString());
        Assert.Equal(Col(vik, "Doing"), vik.ColumnOf(card));
    }

    [Fact]
    public async Task Given_a_title_with_blanks_around_it_When_a_card_is_updated_Then_it_is_saved_trimmed()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "Doing"), "T");
        var (client, _) = await Open(vik);

        // When
        await client.UpdateAsync(card, "  Tidy title  ", null);

        // Then
        Assert.Equal("Tidy title", vik.Task(card)["title"]!.ToString());
    }

    [Fact]
    public async Task Given_a_board_that_answers_a_card_with_something_else_When_it_is_updated_Then_it_is_unreadable()
    {
        // Given
        var client = new BoardClient(new HttpClient(new ListAnswer()), MemoryVikunja.Host, Token, "7");

        // When
        var failure = await Assert.ThrowsAsync<BoardException>(() => client.UpdateAsync(5, "T", null));

        // Then
        Assert.Equal(BoardProblem.Unreadable, failure.Problem);
    }

    private sealed class ListAnswer : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("[]") });
    }

    [Fact]
    public async Task Given_no_new_description_When_a_card_is_updated_Then_the_old_description_is_sent_back_untouched()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "Doing"), "T", "<ul><li>rich</li></ul>");
        var (client, _) = await Open(vik);

        // When
        await client.UpdateAsync(card, "T2", null);

        // Then
        Assert.Equal("<ul><li>rich</li></ul>", vik.Task(card)["description"]!.ToString());
    }

    [Fact]
    public async Task Given_a_blank_title_When_a_card_is_updated_Then_it_is_refused_before_anything_is_sent()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "Doing"), "T");
        var (client, _) = await Open(vik);
        var before = vik.Calls.Count;

        // When
        var failure = await Assert.ThrowsAsync<BoardException>(() => client.UpdateAsync(card, "  ", null));

        // Then
        Assert.Equal(BoardProblem.Setup, failure.Problem);
        Assert.Equal(before, vik.Calls.Count);
    }

    [Fact]
    public async Task Given_a_card_the_board_lost_When_it_is_updated_Then_it_is_not_found()
    {
        // Given
        var (client, _) = await Open(Board());

        // When
        var failure = await Assert.ThrowsAsync<BoardException>(() => client.UpdateAsync(9999, "T", null));

        // Then
        Assert.Equal(BoardProblem.NotFound, failure.Problem);
    }

    // ---- assign ----

    [Fact]
    public async Task Given_a_member_on_the_project_When_a_card_is_assigned_Then_that_account_alone_holds_it()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "To-Do"), "T", assignees: ["bot-tower"]);
        var (client, board) = await Open(vik);

        // When
        await client.AssignAsync(board, card, "bot-scribe");

        // Then
        Assert.Equal(["bot-scribe"], vik.Task(card)["assignees"]!.AsArray().Select(a => a!["username"]!.ToString()));
        var call = Assert.Single(Writes(vik));
        Assert.Equal($"/api/v1/tasks/{card}/assignees/bulk", call.Path);
    }

    [Fact]
    public async Task Given_a_card_with_an_assignee_When_assigned_to_nobody_Then_it_is_unassigned()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "To-Do"), "T", assignees: ["bot-tower"]);
        var (client, board) = await Open(vik);

        // When
        await client.AssignAsync(board, card, null);

        // Then
        Assert.Empty(vik.Task(card)["assignees"]!.AsArray());
    }

    [Fact]
    public async Task Given_an_account_the_project_does_not_list_When_a_card_is_assigned_Then_it_is_refused_naming_the_account()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "To-Do"), "T");
        var (client, board) = await Open(vik);

        // When
        var failure = await Assert.ThrowsAsync<BoardException>(() => client.AssignAsync(board, card, "bot-stranger"));

        // Then
        Assert.Equal(BoardProblem.Setup, failure.Problem);
        Assert.Contains("bot-stranger", failure.Message);
        Assert.Empty(Writes(vik));
    }

    [Fact]
    public void Given_a_board_that_did_not_list_its_people_When_an_account_holds_a_card_Then_its_id_is_known_from_the_card()
    {
        // Given
        var held = new BoardCard(5, "#5", "T", "", 1, [new BoardAssignee(42, "bot-held", null)], 0, false, null, null);
        var board = new BoardSnapshot("https://board.example", "7", 20, 1, 0, [new BoardColumn(1, "To-Do", [held], false)], []);

        // When / Then
        Assert.Equal(42, board.IdOf("BOT-HELD"));
        Assert.Null(board.IdOf("nobody"));
        Assert.Equal("https://board.example/tasks/5", board.CardUrl(5));
        Assert.Same(held, board.Find(5));
        Assert.Null(board.Find(6));
    }

    // ---- comments ----

    [Fact]
    public async Task Given_a_card_with_comments_When_they_are_read_Then_each_has_its_author_text_and_time_oldest_first()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "Doing"), "T");
        vik.AddComment(card, "bot-scribe", "<p>first</p>", "2026-12-21T09:00:00Z");
        vik.AddComment(card, "mia", "<p>second</p>", "2026-12-22T09:00:00Z");
        var (client, _) = await Open(vik);

        // When
        var comments = await client.CommentsAsync(card);

        // Then
        Assert.Equal(["bot-scribe", "mia"], comments.Select(c => c.Author.Username));
        Assert.Equal(["<p>first</p>", "<p>second</p>"], comments.Select(c => c.Html));
        Assert.Equal(DateTimeOffset.Parse("2026-12-21T09:00:00Z"), comments[0].Created);
    }

    [Fact]
    public async Task Given_comments_listed_newest_first_by_the_board_When_read_Then_they_come_oldest_first()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "Doing"), "T");
        vik.AddComment(card, "mia", "<p>newer</p>", "2026-12-22T09:00:00Z");
        vik.AddComment(card, "mia", "<p>older</p>", "2026-12-21T09:00:00Z");
        var (client, _) = await Open(vik);

        // When
        var comments = await client.CommentsAsync(card);

        // Then
        Assert.Equal(["<p>older</p>", "<p>newer</p>"], comments.Select(c => c.Html));
    }

    [Fact]
    public async Task Given_a_comment_with_markup_and_line_breaks_When_posted_Then_it_is_escaped_with_breaks_kept_and_posts_as_the_token_owner()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "Doing"), "T");
        var (client, _) = await Open(vik);

        // When
        await client.CommentAsync(card, "  Looks <b>good</b>\nship it  ");

        // Then
        var posted = Assert.Single(vik.CommentsOf(card));
        Assert.Equal("<p>Looks &lt;b&gt;good&lt;/b&gt;<br>ship it</p>", posted["comment"]!.ToString());
        Assert.Equal("mia", posted["author"]!["username"]!.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("  \n ")]
    public async Task Given_a_blank_comment_When_posted_Then_it_is_refused_before_anything_is_sent(string text)
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "Doing"), "T");
        var (client, _) = await Open(vik);

        // When
        var failure = await Assert.ThrowsAsync<BoardException>(() => client.CommentAsync(card, text));

        // Then
        Assert.Equal(BoardProblem.Setup, failure.Problem);
        Assert.Empty(Writes(vik));
    }

    // ---- hand to ----

    [Fact]
    public async Task Given_a_card_When_handed_to_a_member_Then_it_is_assigned_to_them_and_the_note_is_commented_in_that_order()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "Doing"), "T", assignees: ["bot-tower"]);
        var (client, board) = await Open(vik);

        // When
        await client.HandToAsync(board, card, "bot-scribe", "Over to you: the tests are green.");

        // Then
        Assert.Equal(["bot-scribe"], vik.Task(card)["assignees"]!.AsArray().Select(a => a!["username"]!.ToString()));
        Assert.Contains("Over to you", Assert.Single(vik.CommentsOf(card))["comment"]!.ToString());
        Assert.Equal([$"/api/v1/tasks/{card}/assignees/bulk", $"/api/v1/tasks/{card}/comments"], Writes(vik).Select(w => w.Path));
    }

    [Fact]
    public async Task Given_an_assignment_the_board_refuses_When_handing_over_Then_no_comment_is_posted()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "Doing"), "T");
        var (client, board) = await Open(vik);
        vik.Forbid = $"POST /tasks/{card}/assignees/bulk";

        // When
        var failure = await Assert.ThrowsAsync<BoardException>(() => client.HandToAsync(board, card, "bot-scribe", "note"));

        // Then
        Assert.Equal(BoardProblem.Forbidden, failure.Problem);
        Assert.Empty(vik.CommentsOf(card));
    }

    [Fact]
    public async Task Given_a_comment_the_board_refuses_after_the_assignment_When_handing_over_Then_the_problem_says_the_card_was_assigned()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "Doing"), "T");
        var (client, board) = await Open(vik);
        vik.Forbid = $"PUT /tasks/{card}/comments";

        // When
        var failure = await Assert.ThrowsAsync<BoardException>(() => client.HandToAsync(board, card, "bot-scribe", "note"));

        // Then
        Assert.Contains("assigned", failure.Message);
        Assert.Contains("comment", failure.Message);
        Assert.Equal(["bot-scribe"], vik.Task(card)["assignees"]!.AsArray().Select(a => a!["username"]!.ToString()));
    }

    // ---- safety ----

    [Fact]
    public async Task Given_every_write_When_it_is_sent_Then_it_carries_only_the_token_as_a_bearer_to_the_boards_own_address()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "To-Do"), "T");
        var (client, board) = await Open(vik);

        // When
        await client.MoveAsync(board, card, Col(vik, "Doing"));
        await client.CommentAsync(card, "hi");
        await client.AssignAsync(board, card, "mia");

        // Then
        Assert.All(Writes(vik), c => { Assert.Equal(Token, c.Bearer); Assert.StartsWith("/api/v1/", c.Path); });
    }

    [Fact]
    public async Task Given_a_board_that_redirects_a_write_When_sent_Then_nothing_follows_and_it_fails_plainly()
    {
        // Given
        var vik = Board();
        var card = vik.AddCard(Col(vik, "To-Do"), "T");
        var (client, board) = await Open(vik);
        vik.RedirectTo = "https://elsewhere.example/";

        // When
        var failure = await Assert.ThrowsAsync<BoardException>(() => client.MoveAsync(board, card, Col(vik, "Doing")));

        // Then
        Assert.Equal(BoardProblem.Unreadable, failure.Problem);
    }
}
