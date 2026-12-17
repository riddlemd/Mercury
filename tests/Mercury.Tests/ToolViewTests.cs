using System.Text.Json.Nodes;
using Mercury.Core.Chat;

namespace Mercury.Tests;

public class DiffTests
{
    private static string Show(IEnumerable<DiffLine> lines) =>
        string.Join("|", lines.Select(l => l.Kind switch
        {
            DiffKind.Add => $"+{l.NewNo}:{l.Text}",
            DiffKind.Remove => $"-{l.OldNo}:{l.Text}",
            DiffKind.Gap => "~",
            _ => $" {l.OldNo}/{l.NewNo}:{l.Text}",
        }));

    private static ToolPart Tool(string name, object? args = null, string? result = null, ToolStatus status = ToolStatus.Done) => new()
    {
        ToolId = "t", Name = name, Status = status, Result = result,
        Args = args is null ? null : System.Text.Json.JsonSerializer.Serialize(args),
    };

    [Fact]
    public void Given_a_turns_edits_When_listing_changed_files_Then_each_file_shows_once_in_first_touch_order_with_summed_stats()
    {
        // Given
        var tools = new[]
        {
            Tool("patch", new { path = "/w/b.cs" }, """{"diff":"@@ -1,2 +1,2 @@\n-a\n+b\n c\n"}"""),
            Tool("read_file", new { path = "/w/c.cs" }),
            Tool("write_file", new { path = "/w/a.md", content = "x\ny\n" }, """{"bytes_written":4}"""),
            Tool("edit_file", new { path = "/w/b.cs", old_string = "q", new_string = "r\ns" }),
            Tool("patch", new { path = "/w/z.cs" }, status: ToolStatus.Failed),
            Tool("patch", new { path = "/w/y.cs" }, status: ToolStatus.Running),
        };

        // When
        var files = ToolViews.ChangedFiles(tools);

        // Then
        Assert.Equal(["/w/b.cs +3 −2", "/w/a.md +2 −0"], files.Select(f => $"{f.Path} +{f.Added} −{f.Removed}"));
        Assert.Equal("b.cs", files[0].Name);
    }

    [Fact]
    public void Given_edits_naming_their_file_another_way_When_listing_changed_files_Then_each_path_is_found()
    {
        // Given
        var tools = new[]
        {
            Tool("edit_file", new { file_path = "/w/q.cs", old_string = "a", new_string = "b" }),
            Tool("patch", new { file = "/w/r.cs", old_string = "a", new_string = "b" }),
            Tool("write_file", new { content = "x" }, """{"resolved_path":"/w/s.md"}"""),
            Tool("write_file", new { content = "y" }, """{"path":"/w/t.md"}"""),
        };

        // When / Then
        Assert.Equal(["/w/q.cs", "/w/r.cs", "/w/s.md", "/w/t.md"], ToolViews.ChangedFiles(tools).Select(f => f.Path));
    }

    [Fact]
    public void Given_a_multi_file_patch_without_a_path_When_listing_changed_files_Then_each_named_file_gets_its_own_stats()
    {
        // Given
        var tool = Tool("patch", new { mode = "patch", patch = "*** Begin Patch\n*** Update File: a.txt\n-x\n+y\n+z\n*** Add File: /w/b.md\n+q\n*** End Patch" });

        // When
        var files = ToolViews.ChangedFiles([tool]);

        // Then
        Assert.Equal(["a.txt +2 −1", "/w/b.md +1 −0"], files.Select(f => $"{f.Path} +{f.Added} −{f.Removed}"));
    }

    [Fact]
    public void Given_a_live_edit_with_the_gateways_preview_When_listing_changed_files_Then_the_preview_counts()
    {
        // Given
        var tool = Tool("edit_file", new { path = "/w/x.cs", old_string = "a", new_string = "b" });
        tool.InlineDiff = "\u001b[2m┊ review diff\u001b[0m\n--- a/x.cs\n+++ b/x.cs\n@@ -1,3 +1,3 @@\n k\n-a\n-a2\n+b\n";

        // When / Then
        Assert.Equal((1, 2), ToolViews.ChangedFiles([tool]) is [var f] ? (f.Added, f.Removed) : (-1, -1));
    }

    [Fact]
    public void Given_a_unified_diff_When_parsed_Then_headers_go_lines_are_numbered_and_hunks_are_parted()
    {
        // Given
        const string diff = "--- a/src/x.cs\n+++ b/src/x.cs\n@@ -10,4 +10,4 @@\n keep\n-old\n-older\n+new\n+newer\n@@ -40,1 +40,2 @@ class X\n ctx\n+added\n\\ No newline at end of file\n";

        // When
        var lines = Diff.Parse(diff);

        // Then
        Assert.Equal(" 10/10:keep|-11:old|-12:older|+11:new|+12:newer|~| 40/40:ctx|+41:added", Show(lines));
        Assert.Equal((3, 2), Diff.Stats(lines));
    }

    [Fact]
    public void Given_a_listing_with_its_file_headers_When_parsed_Then_the_headers_and_banner_go()
    {
        // Given / When / Then
        Assert.Equal("-:a|+:b| /:c", Show(Diff.Parse("┊ review diff\ndiff --git a/x b/x\n--- a/x\n+++ b/x\nx.cs → x.cs\n-a\n+b\n c\n")));
    }

    [Fact]
    public void Given_the_gateways_rendered_preview_When_parsed_Then_colours_banner_and_arrow_header_are_dropped()
    {
        // Given
        const string rendered = "┊ review diff\n\x1b[2mx.cs → x.cs\x1b[0m\n\x1b[36m@@ -1 +1 @@\x1b[0m\n\x1b[31m-a\x1b[0m\n\x1b[32m+b\x1b[0m\n";

        // When / Then
        Assert.Equal("-1:a|+1:b", Show(Diff.Parse(rendered)));
    }

    [Fact]
    public void Given_a_bare_listing_without_hunks_When_parsed_Then_it_is_drawn_as_it_is()
    {
        // Given / When / Then
        Assert.Equal("-:old| /:same|+:new", Show(Diff.Parse("*** Begin Patch\n-old\n same\n+new\n").Skip(1)));
    }

    [Fact]
    public void Given_text_replaced_or_created_When_drawn_Then_old_lines_are_removed_and_new_added()
    {
        // Given / When / Then
        Assert.Equal("-:a|-:b|+:c", Show(Diff.Replacement("a\nb\n", "c")));
        Assert.Equal("+1:x|+2:y", Show(Diff.Created("x\r\ny\n")));
        Assert.Empty(Diff.Replacement(null, ""));
        Assert.Equal("", Diff.Clean("   "));
    }

    [Fact]
    public void Given_a_blank_line_inside_a_hunk_When_parsed_Then_it_stays_a_line()
    {
        // Given / When / Then
        Assert.Equal(" 1/1:a| 2/2:| 3/3:b", Show(Diff.Parse("@@ -1,3 +1,3 @@\n a\n\n b\n")));
    }

    [Fact]
    public void Given_changed_lines_whose_text_starts_with_signs_When_parsed_Then_they_are_still_changes()
    {
        // Given / When / Then
        Assert.Equal("-1:--i;|+1:++i;", Show(Diff.Parse("@@ -1 +1 @@\n---i;\n+++i;\n")));
    }
}

public class ToolViewTests
{
    private static ToolPart Tool(string name, object? args = null, string? result = null, ToolStatus status = ToolStatus.Done, string? context = null) => new()
    {
        ToolId = "t", Name = name, Context = context, Status = status, Result = result,
        Args = args is null ? null : System.Text.Json.JsonSerializer.Serialize(args),
    };

    [Fact]
    public void Given_a_terminal_step_When_viewed_Then_its_command_shows_and_options_and_bookkeeping_do_not()
    {
        // Given
        var tool = Tool("terminal", new { command = "dotnet test", timeout = 300, background = false, workdir = "/w" },
            """{"output":"\u001b[32mPassed!\u001b[0m","exit_code":0,"error":null}""");

        // When
        var view = ToolViews.For(tool);

        // Then
        Assert.Equal(("Ran", "dotnet test", "dotnet test", "/w"), (view.Title, view.Target, view.Command, view.WorkingDirectory));
        Assert.Null(view.Meta);
        Assert.Equal("\x1b[32mPassed!\x1b[0m", view.Output);
        Assert.True(view.OutputIsTerminal);
        Assert.Empty(view.Fields);
        Assert.Null(view.Error);
    }

    [Fact]
    public void Given_a_failing_command_When_viewed_Then_its_exit_code_and_error_show()
    {
        // Given / When
        var view = ToolViews.For(Tool("terminal", new { command = "false" }, """{"output":"","exit_code":2,"error":"boom"}"""));

        // Then
        Assert.Equal(("exit 2", "boom"), (view.Meta, view.Error));
    }

    [Fact]
    public void Given_a_heredoc_command_When_summarized_Then_the_body_folds_away()
    {
        // Given / When / Then
        Assert.Equal("cd x && python3 - <<'EOF' …", ToolViews.Summarize("cd x && python3 - <<'EOF'\nimport re\nEOF"));
        Assert.Equal("a b c", ToolViews.Summarize("a \\\n  b\n c"));
        Assert.Equal(160, ToolViews.Summarize(new string('x', 400)).Length);
        Assert.Equal(new string('y', 160), ToolViews.Summarize(new string('y', 160)));
    }

    [Fact]
    public void Given_a_running_command_When_viewed_Then_it_reads_running()
    {
        // Given / When
        var view = ToolViews.For(Tool("terminal", new { command = "sleep 5" }, status: ToolStatus.Running));

        // Then
        Assert.Equal(("Running", "running"), (view.Title, view.Meta));
    }

    [Fact]
    public void Given_a_patch_with_the_gateways_diff_When_viewed_Then_it_is_the_diff_named_by_its_file()
    {
        // Given
        var tool = Tool("patch", new { path = "/w/src/X.cs", old_string = "a", new_string = "b" },
            """{"success":true,"diff":"--- a/w/src/X.cs\n+++ b/w/src/X.cs\n@@ -3,1 +3,2 @@\n-a\n+b\n+c\n","files_modified":["/w/src/X.cs"]}""");

        // When
        var view = ToolViews.For(tool);

        // Then
        Assert.Equal(("Edited", "X.cs", "+2 −1"), (view.Title, view.Target, view.Meta));
        Assert.Equal([DiffKind.Remove, DiffKind.Add, DiffKind.Add], view.Diff!.Select(l => l.Kind));
        Assert.Equal([new ToolFile("/w/src/X.cs")], view.Files);
        Assert.Empty(view.Fields);
        Assert.Null(view.Output);
    }

    [Fact]
    public void Given_a_patch_with_only_the_live_preview_When_viewed_Then_the_preview_is_drawn()
    {
        // Given
        var tool = Tool("patch", new { path = "X.cs", old_string = "q", new_string = "r" }, """{"success":true}""");
        tool.InlineDiff = "┊ review diff\n@@ -1 +1 @@\n-from\n+to\n";

        // When / Then
        Assert.Equal(["from", "to"], ToolViews.For(tool).Diff!.Select(l => l.Text));
        Assert.Equal([new ToolFile("X.cs")], ToolViews.For(tool).Files);
    }

    [Fact]
    public void Given_a_patch_still_running_or_stored_without_a_diff_When_viewed_Then_its_replacement_is_drawn()
    {
        // Given / When
        var view = ToolViews.For(Tool("patch", new { path = "X.cs", old_string = "one\ntwo", new_string = "three" }, status: ToolStatus.Running));

        // Then
        Assert.Equal(("Editing", "-one|-two|+three"), (view.Title, string.Join("|", view.Diff!.Select(l => (l.Kind == DiffKind.Add ? "+" : "-") + l.Text))));
    }

    [Fact]
    public void Given_a_multi_file_patch_When_viewed_Then_it_reads_as_patched_files()
    {
        // Given / When
        var view = ToolViews.For(Tool("patch", new { mode = "patch", patch = "*** Begin Patch\n*** Update File: a.txt\n-x\n+y\n*** Add File: /w/b.md\n+z\n*** End Patch" }));

        // Then
        Assert.Equal(("Patched files", (string?)null, "+2 −1"), (view.Title, view.Target, view.Meta));
        Assert.Equal(["a.txt", "/w/b.md"], view.Files.Select(f => f.Path));
    }

    [Fact]
    public void Given_a_written_file_When_viewed_Then_its_content_shows_as_added_lines()
    {
        // Given / When
        var view = ToolViews.For(Tool("write_file", new { path = "new.md", content = "# Hi\nthere\n" }, """{"bytes_written":12}"""));

        // Then
        Assert.Equal(("Wrote", "new.md", "+2 −0"), (view.Title, view.Target, view.Meta));
    }

    [Fact]
    public void Given_file_and_web_tools_When_viewed_Then_each_names_what_it_touched()
    {
        // Given / When
        var read = ToolViews.For(Tool("read_file", new { path = "/w/a.txt", offset = 10, limit = 5 }));
        var search = ToolViews.For(Tool("search_files", new { pattern = "TODO", path = "/w", file_glob = "*.cs", limit = 50 },
            """{"matches":[{"path":"a.cs","line":3,"content":"  // TODO x"}]}"""));
        var web = ToolViews.For(Tool("web_search", new { query = "pele mermaid" }, """{"data":{"web":[{"title":"Pele","url":"https://pele.run"}]}}"""));
        var extract = ToolViews.For(Tool("web_extract", new { urls = new[] { "https://a.example/x", "https://b.example/y" } }));
        var single = ToolViews.For(Tool("web_extract", new { url = "https://c.example/z" }));

        // Then
        Assert.Equal(("Read", "a.txt", "Lines: 10–14"), (read.Title, read.Target, string.Join(",", read.Fields.Select(f => $"{f.Label}: {f.Value}"))));
        Assert.Equal([new ToolFile("/w/a.txt")], read.Files);
        Assert.Equal(("Searched files", "TODO", "Files: *.cs", "a.cs:3:// TODO x"),
            (search.Title, search.Target, string.Join(",", search.Fields.Select(f => $"{f.Label}: {f.Value}")), search.Output));
        Assert.Equal([new ToolFile("/w", IsFolder: true)], search.Files);
        Assert.Equal(("Searched the web", "“pele mermaid”", "Pele — https://pele.run"), (web.Title, web.Target, web.Output));
        Assert.Equal(("Read", "a.example, b.example"), (extract.Title, extract.Target));
        Assert.Equal("c.example", single.Target);
        Assert.Empty(extract.Files);
    }

    [Fact]
    public void Given_a_browser_step_with_its_comment_When_viewed_Then_the_comment_is_its_title()
    {
        // Given / When
        var view = ToolViews.For(Tool("browser_exec", new { code = "# Searching for paper towels\nnew_tab('x')" }, "\"done\""));

        // Then
        Assert.Equal(("Searching for paper towels", (string?)null, "done"), (view.Title, view.Target, view.Output));
    }

    [Fact]
    public void Given_an_unknown_tool_When_viewed_Then_its_plain_options_show_and_its_bookkeeping_does_not()
    {
        // Given
        var tool = Tool("mcp__srv__create_issue", new { title = "Bug", labels = new[] { "a", "b" }, body = new { x = 1 }, timeout = 5, notes = new string('n', 401), path = "~/x.txt" },
            """{"success":true,"message":"Created #12","id":12}""", context: "Bug");

        // When
        var view = ToolViews.For(tool);
        var running = ToolViews.For(Tool("create_issue", status: ToolStatus.Running));

        // Then
        Assert.Equal(("Create issue", "Bug", "Created #12"), (view.Title, view.Target, view.Output));
        Assert.Equal(["Title: Bug", "Labels: a, b"], view.Fields.Select(f => $"{f.Label}: {f.Value}"));
        Assert.Equal([new ToolFile("~/x.txt")], view.Files);
        Assert.Equal("Create issue…", running.Title);
    }

    [Fact]
    public void Given_an_image_looked_at_When_viewed_Then_it_is_an_image_link_and_a_web_image_is_none()
    {
        // Given / When
        var local = ToolViews.For(Tool("vision_analyze", new { image_url = "/w/shot.jpeg", question = "what?" }, "\"a cat\""));
        var web = ToolViews.For(Tool("vision_analyze", new { image_url = "https://x.example/a.png" }));
        var inline = ToolViews.For(Tool("vision_analyze", new { image_url = "data:image/png;base64,AA" }));

        // Then
        Assert.Equal(("Looked at an image", "shot.jpeg", "a cat"), (local.Title, local.Target, local.Output));
        Assert.Equal([new ToolFile("/w/shot.jpeg", IsImage: true)], local.Files);
        Assert.Empty(web.Files);
        Assert.Empty(inline.Files);
    }

    [Fact]
    public void Given_a_result_that_names_a_file_When_viewed_Then_it_is_a_link_once()
    {
        // Given / When
        var view = ToolViews.For(Tool("browser_take_screenshot", null, """{"screenshot_path":"/c/s.png","file_path":"/c/s.png"}"""));

        // Then
        Assert.Equal([new ToolFile("/c/s.png", IsImage: true)], view.Files);
    }

    [Theory]
    [InlineData("~/a/b.txt", "/home/me/a/b.txt")]
    [InlineData("~", "/home/me")]
    [InlineData("/abs/c", "/abs/c")]
    [InlineData("rel/d", null)]
    public void Given_a_path_When_placed_on_this_mac_Then_home_expands_and_relative_is_unplaced(string path, string? local)
    {
        // Given / When / Then
        Assert.Equal(local, new ToolFile(path).Local("/home/me"));
    }

    [Fact]
    public void Given_code_run_When_viewed_Then_it_reads_as_code_with_its_first_line()
    {
        // Given / When
        var view = ToolViews.For(Tool("execute_code", new { code = "\n  import os\nprint(1)" }, """{"output":"1","exit_code":0}"""));

        // Then
        Assert.Equal(("Ran code", "import os", "1", (string?)null), (view.Title, view.Target, view.Output, view.Meta));
    }

    [Fact]
    public void Given_a_result_with_only_bookkeeping_When_viewed_Then_nothing_is_shown_as_output()
    {
        // Given / When / Then
        Assert.Null(ToolViews.For(Tool("todo", new { }, """{"success":true,"count":3}""")).Output);
        Assert.Equal("plain words", ToolViews.For(Tool("thing", null, "plain words")).Output);
    }

    [Fact]
    public void Given_a_failed_step_with_a_bare_message_When_viewed_Then_the_message_is_its_error()
    {
        // Given / When
        var view = ToolViews.For(Tool("thing", null, "Permission denied", ToolStatus.Failed));

        // Then
        Assert.Equal("Permission denied", view.Error);
    }

    [Fact]
    public void Given_a_duration_When_viewed_Then_it_is_the_meta()
    {
        // Given
        var fast = Tool("skill_view", new { name = "x" });
        fast.DurationS = 0.25;

        // When / Then
        Assert.Equal(("Loaded skill", "x", "250 ms"), (ToolViews.For(fast).Title, ToolViews.For(fast).Target, ToolViews.For(fast).Meta));
        Assert.Equal("1.5 s", ToolViews.For(Tool("thing", null, """{"duration_s":1.5}""")).Meta);
    }
}

public class ToolDiffEventTests
{
    [Fact]
    public async Task Given_an_edit_completing_live_When_applied_Then_its_preview_is_kept_on_the_step()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["session.resume"] = _ => FakeRpc.Snapshot();
        rpc.Answers["session.transcript"] = _ => new JsonObject { ["rows"] = new JsonArray() };
        var session = new ChatSession(rpc, "default", "s1", true);
        await session.OpenAsync();
        session.HandleEvent(new Mercury.Core.Gateway.GatewayEvent("message.start", "s1", JsonNode.Parse("""{"turn_id":"t"}""")));
        session.HandleEvent(new Mercury.Core.Gateway.GatewayEvent("tool.start", "s1", JsonNode.Parse("""{"tool_id":"p1","name":"patch","args":{"path":"a"}}""")));

        // When
        session.HandleEvent(new Mercury.Core.Gateway.GatewayEvent("tool.complete", "s1", JsonNode.Parse("""{"tool_id":"p1","name":"patch","inline_diff":"@@ -1 +1 @@\n-a\n+b"}""")));

        // Then
        var tool = session.Messages.SelectMany(m => m.Parts.OfType<ToolPart>()).Single();
        Assert.Equal("@@ -1 +1 @@\n-a\n+b", tool.InlineDiff);
    }
}
