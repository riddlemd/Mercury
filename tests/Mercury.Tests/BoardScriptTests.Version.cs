using Mercury.Core.Groups.Board;

namespace Mercury.Tests;

public class BoardScriptVersionTests
{
    private static readonly BoardScriptValues Values = new("crew-abc123", "Crew", BoardKind.Vikunja, "https://board.example", "12", "bot-ada");

    [Fact]
    public void Given_the_bot_user_script_When_rendered_Then_its_version_is_3_so_older_scripts_read_outdated()
    {
        // Given a script written by the first version
        var old = BoardScript.Render(Values).Replace("# mercury-board-watch v3", "# mercury-board-watch v1", StringComparison.Ordinal).Replace("SCRIPT_VERSION = 3", "SCRIPT_VERSION = 1", StringComparison.Ordinal);

        // Then
        Assert.Equal(3, BoardScript.Version);
        Assert.Equal(1, BoardScript.VersionOf(old));
        Assert.False(BoardScript.IsCurrent(old, Values));
    }

    [Fact]
    public void Given_the_template_When_rendered_Then_it_learns_the_username_from_the_board_first_and_keeps_the_baked_one_as_fallback()
    {
        var text = BoardScript.Render(Values);
        Assert.Contains("BOARD_USER = \"bot-ada\"", text, StringComparison.Ordinal);
        Assert.Contains("def resolve_user(", text, StringComparison.Ordinal);
        Assert.Contains("/api/v1/user", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_a_v2_script_on_a_machine_When_compared_with_the_current_one_Then_it_reads_outdated()
    {
        var v2 = BoardScript.Render(Values).Replace("# mercury-board-watch v3", "# mercury-board-watch v2", StringComparison.Ordinal).Replace("SCRIPT_VERSION = 3", "SCRIPT_VERSION = 2", StringComparison.Ordinal);

        Assert.Equal(2, BoardScript.VersionOf(v2));
        Assert.False(BoardScript.IsCurrent(v2, Values));
        Assert.True(BoardScript.IsCurrent(BoardScript.Render(Values), Values));
    }

    [Fact]
    public void Given_the_template_When_rendered_Then_it_reads_the_kanban_columns_and_skips_backlog_and_done_cards()
    {
        var text = BoardScript.Render(Values);

        Assert.Contains("def layout(", text, StringComparison.Ordinal);
        Assert.Contains("/views", text, StringComparison.Ordinal);
        Assert.Contains("KANBAN_KINDS = (\"kanban\", 3)", text, StringComparison.Ordinal);
        Assert.Contains("SKIPPED_COLUMN = \"backlog\"", text, StringComparison.Ordinal);
        Assert.Contains("done_bucket_id", text, StringComparison.Ordinal);
    }
}
