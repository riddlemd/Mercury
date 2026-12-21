using Mercury.Core.Groups.Board;

namespace Mercury.Tests;

public class BoardScriptVersionTests
{
    private static readonly BoardScriptValues Values = new("crew-abc123", "Crew", BoardKind.Vikunja, "https://board.example", "12", "bot-ada");

    [Fact]
    public void Given_the_bot_user_script_When_rendered_Then_its_version_is_2_so_older_scripts_read_outdated()
    {
        // Given a script written by the first version
        var old = BoardScript.Render(Values).Replace("# mercury-board-watch v2", "# mercury-board-watch v1", StringComparison.Ordinal).Replace("SCRIPT_VERSION = 2", "SCRIPT_VERSION = 1", StringComparison.Ordinal);

        // Then
        Assert.Equal(2, BoardScript.Version);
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
}
