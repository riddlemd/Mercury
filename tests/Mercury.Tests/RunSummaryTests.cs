using Mercury.Core.Chat;

namespace Mercury.Tests;

public class RunSummaryTests
{
    private static ToolPart Tool(string name, object? args = null, ToolStatus status = ToolStatus.Done) => new()
    {
        ToolId = Guid.NewGuid().ToString(), Name = name, Status = status,
        Args = args is null ? null : System.Text.Json.JsonSerializer.Serialize(args),
    };

    [Fact]
    public void Given_a_finished_mixed_run_When_summarized_Then_clauses_follow_the_fixed_order_and_count_by_kind()
    {
        // Given
        var tools = new[]
        {
            Tool("terminal", new { command = "ls" }), Tool("read_file", new { path = "/w/a.cs" }), Tool("terminal", new { command = "pwd" }),
            Tool("patch", new { path = "/w/b.cs" }), Tool("search_files", new { pattern = "x" }), Tool("todo"),
        };

        // When
        var line = RunSummary.Of(tools, live: false);

        // Then
        Assert.Equal("Edited b.cs, explored 2 files, ran 2 commands, used 1 tool", line);
    }

    [Fact]
    public void Given_one_finished_command_When_summarized_Then_it_is_counted_not_named()
    {
        // Given / When / Then
        Assert.Equal("Ran 1 command", RunSummary.Of([Tool("terminal", new { command = "dotnet test" })], live: false));
    }

    [Fact]
    public void Given_a_live_run_When_summarized_Then_the_waited_on_kind_speaks_in_the_present_and_names_its_command()
    {
        // Given
        var tools = new[] { Tool("read_file", new { path = "a.cs" }), Tool("terminal", new { command = "dotnet  test\n  --no-build" }, ToolStatus.Running) };

        // When
        var line = RunSummary.Of(tools, live: true);

        // Then
        Assert.Equal("Explored a.cs, running dotnet test --no-build", line);
    }

    [Fact]
    public void Given_a_live_run_waiting_on_an_earlier_call_When_summarized_Then_the_pending_call_narrates_not_the_last()
    {
        // Given
        var tools = new[] { Tool("terminal", new { command = "make" }, ToolStatus.Running), Tool("read_file", new { path = "a.cs" }) };

        // When / Then
        Assert.Equal("Explored a.cs, running make", RunSummary.Of(tools, live: true));
    }

    [Fact]
    public void Given_one_browser_action_with_a_target_When_summarized_Then_it_is_still_counted()
    {
        // Given / When / Then
        Assert.Equal("Performed 1 browser action", RunSummary.Of([Tool("browser_type", new { query = "hello" })], live: false));
    }

    [Fact]
    public void Given_a_known_tool_behind_an_mcp_server_When_summarized_Then_it_counts_by_its_own_name()
    {
        // Given / When / Then
        Assert.Equal("Searched “x”", RunSummary.Of([Tool("mcp__srv__web_search", new { query = "x" })], live: false));
    }

    [Fact]
    public void Given_a_live_run_with_nothing_pending_When_summarized_Then_the_last_call_narrates()
    {
        // Given / When / Then
        Assert.Equal("Explored a.cs, analyzing 1 image",
            RunSummary.Of([Tool("read_file", new { path = "a.cs" }), Tool("vision_analyze", new { image_url = "https://x/y.png" })], live: true));
    }

    [Fact]
    public void Given_searches_pages_and_browser_actions_When_summarized_Then_each_names_or_counts_its_own_thing()
    {
        // Given
        var tools = new[]
        {
            Tool("web_search", new { query = "pele   mermaid renderer" }),
            Tool("web_extract", new { urls = new[] { "https://a.example/x", "https://b.example/y" } }),
            Tool("browser_navigate", new { url = "https://c.example/z" }),
            Tool("browser_click", new { @ref = "e1" }),
        };

        // When
        var line = RunSummary.Of(tools, live: false);

        // Then
        Assert.Equal("Searched “pele mermaid renderer”, read 2 pages, opened c.example, performed 1 browser action", line);
    }

    [Fact]
    public void Given_a_long_query_When_summarized_Then_it_is_clipped_to_48_characters()
    {
        // Given / When
        var line = RunSummary.Of([Tool("web_search", new { query = new string('q', 60) })], live: false);

        // Then
        Assert.Equal($"Searched “{new string('q', 47)}…”", line);
    }

    [Fact]
    public void Given_skill_calls_and_failures_When_summarized_Then_skills_lead_and_failures_close()
    {
        // Given
        var tools = new[]
        {
            Tool("terminal", new { command = "x" }, ToolStatus.Failed),
            Tool("skill_view", new { name = "pdf" }),
            Tool("skill_view", new { name = "pdf", file_path = "ref.md" }, ToolStatus.Failed),
            Tool("skills_list"),
        };

        // When
        var line = RunSummary.Of(tools, live: false);

        // Then
        Assert.Equal("Loaded skill: pdf, failed to read skill resource: pdf → ref.md, listed skills, ran 1 command, 2 tool calls failed", line);
    }

    [Fact]
    public void Given_a_skill_call_left_running_by_a_finished_turn_When_summarized_Then_its_result_reads_unavailable()
    {
        // Given / When / Then
        Assert.Equal("Skill result unavailable: pdf", RunSummary.Of([Tool("skill_view", new { name = "pdf" }, ToolStatus.Running)], live: false));
        Assert.Equal("Loading skill: pdf", RunSummary.Of([Tool("skill_view", new { name = "pdf" }, ToolStatus.Running)], live: true));
    }

    [Fact]
    public void Given_one_failed_call_and_unknown_tools_When_summarized_Then_singular_wording_and_mcp_names_count_as_tools()
    {
        // Given / When / Then
        Assert.Equal("Used 1 tool, 1 tool call failed", RunSummary.Of([Tool("mcp__srv__create_issue", null, ToolStatus.Failed)], live: false));
        Assert.Equal("Delegated 2 tasks", RunSummary.Of([Tool("delegate_task"), Tool("delegate_task")], live: false));
        Assert.Equal("Edited 2 files", RunSummary.Of([Tool("write_file", new { path = "a" }), Tool("edit_file", new { path = "b" })], live: false));
    }
}
