using Mercury.Core.Groups.Board;

namespace Mercury.Tests;

public class BoardScriptVersionTests
{
    private static readonly BoardScriptValues Values = new("crew-abc123", "Crew", BoardKind.Vikunja, "https://board.example", "12", "bot-ada");

    private static string AsVersion(int version) => BoardScript.Render(Values)
        .Replace($"# mercury-board-watch v{BoardScript.Version}", $"# mercury-board-watch v{version}", StringComparison.Ordinal)
        .Replace($"SCRIPT_VERSION = {BoardScript.Version}", $"SCRIPT_VERSION = {version}", StringComparison.Ordinal);

    [Fact]
    public void Given_the_card_claims_script_When_rendered_Then_its_version_is_5_so_older_scripts_read_outdated()
    {
        // Given a script written by the first version
        var old = AsVersion(1);

        // Then
        Assert.Equal(5, BoardScript.Version);
        Assert.Equal(1, BoardScript.VersionOf(old));
        Assert.False(BoardScript.IsCurrent(old, Values));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void Given_a_v3_or_v4_script_on_a_machine_When_compared_with_the_current_one_Then_it_reads_outdated(int version)
    {
        // Given: the per-group script (v3) and the one-per-agent script before card claims (v4)
        var older = AsVersion(version);

        // Then
        Assert.Equal(version, BoardScript.VersionOf(older));
        Assert.False(BoardScript.IsCurrent(older, Values));
        Assert.True(BoardScript.IsCurrent(BoardScript.Render(Values), Values));
    }

    [Fact]
    public void Given_the_template_When_rendered_Then_it_learns_the_username_from_the_board_first_and_keeps_the_baked_one_as_fallback()
    {
        var text = BoardScript.Render(Values);
        Assert.Contains("bot-ada", text, StringComparison.Ordinal);
        Assert.Contains("def resolve_user(", text, StringComparison.Ordinal);
        Assert.Contains("/api/v1/user", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_a_v2_script_on_a_machine_When_compared_with_the_current_one_Then_it_reads_outdated()
    {
        var v2 = AsVersion(2);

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

    [Fact]
    public void Given_the_template_When_rendered_Then_it_honours_the_plugins_card_claims_and_warns_about_other_chats()
    {
        var text = BoardScript.Render(Values);

        Assert.Contains("\"board-claims.json\"", text, StringComparison.Ordinal);
        Assert.Contains("CLAIM_SECONDS = 2 * 3600", text, StringComparison.Ordinal);
        Assert.Contains("\"board-notes\"", text, StringComparison.Ordinal);
        Assert.Contains("If you are already working on one of these cards in another chat, don't start it again here.", text, StringComparison.Ordinal);
        Assert.Contains("A card marked claimed_by is already being worked on in another of your chats", text, StringComparison.Ordinal);
    }
}
