using Mercury.Core.Groups.Board;

namespace Mercury.Tests;

public class BoardLayoutTests
{
    private static BoardCard Card(long id, string title, string[]? who = null, int comments = 0, string? doneAt = null) =>
        new(id, $"#{id}", title, "", 1, [.. (who ?? []).Select((u, i) => new BoardAssignee(i + 1, u, null))], comments, doneAt is not null,
            doneAt is null ? null : DateTimeOffset.Parse(doneAt), null);

    private static BoardColumn Column(string title, bool done = false, params BoardCard[] cards) => new(1, title, cards, done);

    private static BoardColumn Done(int count) =>
        Column("Done", true, [.. Enumerable.Range(1, count).Select(i => Card(i, $"D{i}", ["mia"], doneAt: $"2026-12-{10 + i}T08:00:00Z"))]);

    // ---- Done folds ----

    [Fact]
    public void Given_a_done_column_with_many_cards_When_shown_folded_Then_only_the_newest_few_show_newest_first()
    {
        // Given
        var done = Done(5);

        // When
        var shown = BoardLayout.Shown(done, null, all: false);

        // Then
        Assert.Equal(["D5", "D4", "D3"], shown.Select(c => c.Title));
        Assert.Equal(3, BoardLayout.DoneShown);
    }

    [Fact]
    public void Given_a_done_column_When_shown_with_show_all_Then_every_card_shows()
    {
        // When
        var shown = BoardLayout.Shown(Done(5), null, all: true);

        // Then
        Assert.Equal(5, shown.Count);
    }

    [Fact]
    public void Given_a_done_column_with_cards_lacking_a_done_time_When_folded_Then_those_come_after_the_dated_ones()
    {
        // Given
        var done = Column("Done", true, Card(1, "undated"), Card(2, "old", doneAt: "2026-12-01T00:00:00Z"), Card(3, "new", doneAt: "2026-12-02T00:00:00Z"));

        // When
        var shown = BoardLayout.Shown(done, null, all: false);

        // Then
        Assert.Equal(["new", "old", "undated"], shown.Select(c => c.Title));
    }

    [Fact]
    public void Given_a_column_that_is_not_done_When_shown_Then_every_card_shows_in_the_boards_order()
    {
        // Given
        var doing = Column("Doing", false, Enumerable.Range(1, 6).Select(i => Card(i, $"C{i}")).ToArray());

        // When
        var shown = BoardLayout.Shown(doing, null, all: false);

        // Then
        Assert.Equal(["C1", "C2", "C3", "C4", "C5", "C6"], shown.Select(c => c.Title));
    }

    // ---- member filter ----

    [Fact]
    public void Given_a_member_filter_When_cards_are_listed_Then_only_that_members_cards_remain_ignoring_case()
    {
        // Given
        var col = Column("Doing", false, Card(1, "mine", ["Mia"]), Card(2, "theirs", ["bot-scribe"]), Card(3, "both", ["bot-scribe", "mia"]));

        // When
        var mine = BoardLayout.Cards(col, "mia");

        // Then
        Assert.Equal(["mine", "both"], mine.Select(c => c.Title));
    }

    [Fact]
    public void Given_the_unassigned_filter_When_cards_are_listed_Then_only_cards_nobody_holds_remain()
    {
        // Given
        var col = Column("To-Do", false, Card(1, "taken", ["mia"]), Card(2, "free"));

        // When
        var free = BoardLayout.Cards(col, BoardLayout.Unassigned);

        // Then
        Assert.Equal(["free"], free.Select(c => c.Title));
    }

    [Fact]
    public void Given_no_filter_When_cards_are_listed_Then_all_remain()
    {
        // Given
        var col = Column("To-Do", false, Card(1, "taken", ["mia"]), Card(2, "free"));

        // When / Then
        Assert.Equal(2, BoardLayout.Cards(col, null).Count);
    }

    [Fact]
    public void Given_a_filter_on_a_done_column_When_folded_Then_the_fold_counts_only_that_members_cards()
    {
        // Given
        var done = Column("Done", true, Enumerable.Range(1, 6).Select(i => Card(i, $"D{i}", [i % 2 == 0 ? "mia" : "bot"], doneAt: $"2026-12-{10 + i}T08:00:00Z")).ToArray());

        // When
        var shown = BoardLayout.Shown(done, "mia", all: false);

        // Then
        Assert.Equal(["D6", "D4", "D2"], shown.Select(c => c.Title));
        Assert.Equal(3, BoardLayout.Cards(done, "mia").Count);
    }

    // ---- waiting for you ----

    [Theory]
    [InlineData("Review", true)]
    [InlineData("  review ", true)]
    [InlineData("Doing", false)]
    [InlineData("Code review notes", false)]
    public void Given_a_column_title_When_asked_if_cards_wait_for_you_Then_only_the_review_column_does(string title, bool waits)
    {
        // When / Then
        Assert.Equal(waits, BoardLayout.Waiting(Column(title)));
    }

    [Theory]
    [InlineData(" backlog ", true)]
    [InlineData("Backlog", true)]
    [InlineData("Backlog ideas", false)]
    public void Given_a_column_title_When_asked_if_it_is_the_backlog_Then_only_that_name_counts(string title, bool backlog)
    {
        // When / Then
        Assert.Equal(backlog, Column(title).IsBacklog);
    }

    // ---- names ----

    private static BoardPeople People() => new([("bot-scribe", "Scribe (Laptop)"), ("bot-plain", "Plainname")]);

    [Fact]
    public void Given_a_board_username_of_a_group_member_When_named_Then_the_members_plain_name_shows()
    {
        // When
        var name = People().NameOf(new BoardAssignee(1, "bot-scribe", "bot display"));

        // Then
        Assert.Equal("Scribe · Laptop", name);
    }

    [Fact]
    public void Given_a_member_name_without_a_machine_in_brackets_When_named_Then_it_is_unchanged()
    {
        // When / Then
        Assert.Equal("Plainname", People().NameOf(new BoardAssignee(1, "BOT-PLAIN", null)));
    }

    [Fact]
    public void Given_an_account_that_is_no_member_When_named_Then_its_username_shows()
    {
        // When / Then
        Assert.Equal("mia", People().NameOf(new BoardAssignee(2, "mia", "Mia Display")));
    }

    [Fact]
    public void Given_members_with_and_without_a_board_account_When_listed_Then_only_those_with_one_show_by_username_and_name()
    {
        // Given
        var people = new BoardPeople([("bot-a", "Ann (Mac)"), ("  ", "Nobody"), ("bot-b", "  Bo ")]);

        // When / Then
        Assert.Equal([("bot-a", "Ann · Mac"), ("bot-b", "Bo")], people.Members);
    }

    [Fact]
    public void Given_cards_with_stale_done_times_in_an_open_column_When_shown_Then_the_boards_order_is_kept()
    {
        // Given
        var doing = Column("Doing", false, Card(1, "first", doneAt: "2026-12-01T00:00:00Z"), Card(2, "second", doneAt: "2026-12-05T00:00:00Z"));

        // When / Then
        Assert.Equal(["first", "second"], BoardLayout.Shown(doing, null, all: false).Select(c => c.Title));
    }

    [Fact]
    public void Given_a_card_with_assignees_and_comments_When_labelled_Then_names_and_comment_count_show()
    {
        // Given
        var card = Card(1, "x", ["bot-scribe", "mia"], comments: 2);

        // When / Then
        Assert.Equal("Scribe · Laptop, mia · 💬 2", People().Label(card));
    }

    [Fact]
    public void Given_an_unassigned_card_without_comments_When_labelled_Then_it_says_unassigned()
    {
        // When / Then
        Assert.Equal("unassigned", People().Label(Card(1, "x")));
    }

    [Fact]
    public void Given_a_card_with_comments_and_no_assignee_When_labelled_Then_the_count_follows_unassigned()
    {
        // When / Then
        Assert.Equal("unassigned · 💬 1", People().Label(Card(1, "x", comments: 1)));
    }
}
