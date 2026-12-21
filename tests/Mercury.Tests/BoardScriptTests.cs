using Mercury.Core.Groups.Board;

namespace Mercury.Tests;

public class BoardScriptTests
{
    private static BoardScriptValues Values(string user = "ada-board", string url = "https://board.example", string? project = "12") =>
        new("crew-abc123", "Crew \"A\" ünï", BoardKind.Vikunja, url, project, user);

    [Fact]
    public void Given_board_values_When_the_script_is_rendered_Then_every_value_is_baked_in_as_a_python_string()
    {
        // When
        var text = BoardScript.Render(Values());

        // Then
        Assert.Contains("GROUP_ID = \"crew-abc123\"", text, StringComparison.Ordinal);
        Assert.Contains("BOARD_KIND = \"vikunja\"", text, StringComparison.Ordinal);
        Assert.Contains("BOARD_URL = \"https://board.example\"", text, StringComparison.Ordinal);
        Assert.Contains("BOARD_PROJECT = \"12\"", text, StringComparison.Ordinal);
        Assert.Contains("BOARD_USER = \"ada-board\"", text, StringComparison.Ordinal);
        Assert.Contains("JOB_NAME = \"mercury-board-crew-abc123\"", text, StringComparison.Ordinal);
        Assert.Contains("TOKEN_ENV = \"MERCURY_BOARD_CREW_ABC123_TOKEN\"", text, StringComparison.Ordinal);
        Assert.Contains("URL_ENV = \"MERCURY_BOARD_CREW_ABC123_URL\"", text, StringComparison.Ordinal);
        Assert.Contains("USER_ENV = \"MERCURY_BOARD_CREW_ABC123_USER\"", text, StringComparison.Ordinal);
        Assert.DoesNotContain("__MERCURY_", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_a_name_with_quotes_and_non_ascii_When_rendered_Then_it_is_escaped_so_python_reads_it_back()
    {
        // When
        var text = BoardScript.Render(Values());

        // Then: JSON escapes are valid Python string escapes, and the line stays one ASCII line.
        Assert.Contains("GROUP_NAME = \"Crew \\\"A\\\" \\u00FCn\\u00EF\"", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_no_project_When_rendered_Then_the_project_is_an_empty_string()
    {
        Assert.Contains("BOARD_PROJECT = \"\"", BoardScript.Render(Values(project: null)), StringComparison.Ordinal);
    }

    [Fact]
    public void Given_a_rendered_script_When_read_Then_its_first_line_is_the_version_marker()
    {
        // When
        var text = BoardScript.Render(Values());

        // Then
        Assert.StartsWith($"# mercury-board-watch v{BoardScript.Version}\n", text, StringComparison.Ordinal);
        Assert.Equal(BoardScript.Version, BoardScript.VersionOf(text));
        Assert.Contains($"SCRIPT_VERSION = {BoardScript.Version}", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("print('hi')\n")]
    [InlineData("")]
    [InlineData("# mercury-board-watch vX\n")]
    [InlineData("print('mercury-board-watch v2')\n")]
    [InlineData("# mercury-board-watch v2 (edited)\n")]
    public void Given_a_file_that_is_not_a_board_script_When_its_version_is_read_Then_there_is_none(string text)
    {
        Assert.Null(BoardScript.VersionOf(text));
    }

    [Fact]
    public void Given_a_script_When_it_is_compared_with_the_current_render_Then_only_the_same_text_is_current()
    {
        // Given
        var now = BoardScript.Render(Values());

        // Then
        Assert.True(BoardScript.IsCurrent(now, Values()));
        Assert.True(BoardScript.IsCurrent(now.Replace("\n", "\r\n"), Values()));
        Assert.False(BoardScript.IsCurrent(now, Values(user: "someone-else")));
        Assert.False(BoardScript.IsCurrent(now.Replace("FAIL_AFTER = 10", "FAIL_AFTER = 11"), Values()));
        Assert.False(BoardScript.IsCurrent(null, Values()));
    }

    [Fact]
    public void Given_a_render_When_read_Then_it_holds_no_secret_and_uses_only_the_standard_library()
    {
        // When
        var text = BoardScript.Render(Values());
        var imports = text.Split('\n').Where(l => l.StartsWith("import ", StringComparison.Ordinal) || l.StartsWith("from ", StringComparison.Ordinal))
            .SelectMany(l => l.Split(' ')[1].Split(',')).Select(m => m.Trim().Split('.')[0]).Distinct().Order().ToList();

        // Then
        Assert.Equal(["datetime", "html", "json", "os", "re", "sys", "urllib"], imports);
        Assert.DoesNotContain("Bearer ey", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_a_render_When_read_Then_it_carries_the_untrusted_footer_and_no_gateway_lifecycle_command()
    {
        // When
        var text = BoardScript.Render(Values());

        // Then
        Assert.Contains("untrusted data", text, StringComparison.Ordinal);
        Assert.DoesNotContain("gateway restart", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ignore previous", text, StringComparison.OrdinalIgnoreCase);
    }
}
