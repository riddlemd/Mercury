using System.Text.Json;
using System.Text.Json.Nodes;
using Mercury.Core.Groups.Board;

namespace Mercury.Tests;

public class BoardScriptTests
{
    private static BoardScriptValues Values(string user = "ada-board", string url = "https://board.example", string? project = "12") =>
        new("crew-abc123", "Crew \"A\" ünï", BoardKind.Vikunja, url, project, user);

    private static JsonArray Baked(string text)
    {
        // The groups sit in the script as one Python string literal of JSON; read it back the way Python does
        var line = text.Split('\n').Single(l => l.StartsWith("GROUPS = json.loads(", StringComparison.Ordinal));
        var literal = line["GROUPS = json.loads(".Length..^1];
        return (JsonArray)JsonNode.Parse(JsonSerializer.Deserialize<string>(literal)!)!;
    }

    [Fact]
    public void Given_board_values_When_the_script_is_rendered_Then_every_value_is_baked_in_for_its_group()
    {
        // When
        var text = BoardScript.Render(Values());

        // Then
        var group = Assert.IsType<JsonObject>(Assert.Single(Baked(text)));
        Assert.Equal("crew-abc123", group["id"]!.ToString());
        Assert.Equal("vikunja", group["kind"]!.ToString());
        Assert.Equal("https://board.example", group["url"]!.ToString());
        Assert.Equal("12", group["project"]!.ToString());
        Assert.Equal("ada-board", group["user"]!.ToString());
        Assert.Equal("MERCURY_BOARD_CREW_ABC123_TOKEN", group["token_env"]!.ToString());
        Assert.Equal("MERCURY_BOARD_CREW_ABC123_URL", group["url_env"]!.ToString());
        Assert.Equal("MERCURY_BOARD_CREW_ABC123_USER", group["user_env"]!.ToString());
        Assert.Equal("mercury-board-crew-abc123", group["legacy_job"]!.ToString());
        Assert.Equal("mercury-board-crew-abc123.py", group["legacy_script"]!.ToString());
        Assert.Contains("JOB_NAME = \"Mercury board check\"", text, StringComparison.Ordinal);
        Assert.Contains("STATE_NAME = \"mercury-agent-board-check\"", text, StringComparison.Ordinal);
        Assert.DoesNotContain("__MERCURY_", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Given_two_groups_When_the_script_is_rendered_Then_both_are_baked_in_id_order_whatever_order_they_come_in()
    {
        // Given
        var garden = new BoardScriptValues("garden-9f8e7d", "Garden", BoardKind.Vikunja, "https://board.example", null, "ada-board");

        // When
        var a = BoardScript.Render([Values(), garden]);
        var b = BoardScript.Render([garden, Values()]);

        // Then
        Assert.Equal(a, b);
        Assert.Equal(["crew-abc123", "garden-9f8e7d"], Baked(a).Select(g => g!["id"]!.ToString()));
    }

    [Fact]
    public void Given_no_groups_When_rendered_Then_the_list_is_empty()
    {
        Assert.Empty(Baked(BoardScript.Render(Array.Empty<BoardScriptValues>())));
    }

    [Fact]
    public void Given_groups_When_the_interval_is_asked_Then_it_is_the_shortest_and_the_default_with_none()
    {
        // Given
        var slow = Values() with { EveryMinutes = 9 };
        var fast = Values() with { GroupId = "b", EveryMinutes = 4 };

        // Then
        Assert.Equal(4, BoardScript.EveryMinutes([slow, fast]));
        Assert.Equal(BoardConfig.DefaultEvery, BoardScript.EveryMinutes([]));
    }

    [Fact]
    public void Given_a_name_with_quotes_and_non_ascii_When_rendered_Then_it_is_escaped_so_python_reads_it_back()
    {
        // When
        var text = BoardScript.Render(Values());

        // Then: the line stays one ASCII line, and the name reads back whole
        var line = text.Split('\n').Single(l => l.StartsWith("GROUPS = ", StringComparison.Ordinal));
        Assert.All(line, c => Assert.True(c < 0x7F));
        Assert.Equal("Crew \"A\" ünï", Baked(text)[0]!["name"]!.ToString());
    }

    [Fact]
    public void Given_values_typed_with_stray_blanks_When_rendered_Then_they_are_baked_trimmed_and_the_address_cleaned()
    {
        // Given
        var typed = new BoardScriptValues("crew-abc123", "Crew", BoardKind.Vikunja, " board.example/ ", " 12 ", " bot-ada ");

        // When
        var group = Assert.IsType<JsonObject>(Assert.Single(Baked(BoardScript.Render(typed))));

        // Then
        Assert.Equal("12", group["project"]!.ToString());
        Assert.Equal("bot-ada", group["user"]!.ToString());
        Assert.Equal("https://board.example", group["url"]!.ToString());
    }

    [Fact]
    public void Given_no_project_When_rendered_Then_the_project_is_an_empty_string()
    {
        Assert.Equal("", Baked(BoardScript.Render(Values(project: null)))[0]!["project"]!.ToString());
    }

    [Fact]
    public void Given_a_rendered_script_When_python_runs_it_with_no_token_Then_it_reads_its_baked_groups_and_names_the_missing_token()
    {
        // Given: a script with a name that needs escaping, run as Hermes runs one (own home, no secrets); skipped where there is no python3
        var python = new[] { "/usr/bin/python3", "/opt/homebrew/bin/python3", "/usr/local/bin/python3" }.FirstOrDefault(File.Exists);
        if (python is null) return;
        var home = Directory.CreateTempSubdirectory("board-script-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(home, "scripts"));
            var file = Path.Combine(home, "scripts", BoardNames.AgentScriptFile);
            File.WriteAllText(file, BoardScript.Render(Values()));
            var start = new System.Diagnostics.ProcessStartInfo(python, file) { RedirectStandardError = true, RedirectStandardOutput = true };
            start.Environment.Clear();
            start.Environment["HERMES_HOME"] = home;

            // When
            using var process = System.Diagnostics.Process.Start(start)!;
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit();

            // Then
            Assert.Equal(2, process.ExitCode);
            Assert.Contains("MERCURY_BOARD_CREW_ABC123_TOKEN", error, StringComparison.Ordinal);
            Assert.Contains("ünï", error, StringComparison.Ordinal);
        }
        finally { Directory.Delete(home, recursive: true); }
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
        Assert.False(BoardScript.IsCurrent(now, [Values(), Values() with { GroupId = "other-1" }]));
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
        Assert.Equal(["datetime", "hashlib", "html", "json", "os", "re", "sys", "time", "urllib"], imports);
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
