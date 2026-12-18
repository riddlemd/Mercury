using System.Text.Json.Nodes;
using Mercury.Core.Chat;

namespace Mercury.Tests;

public class ComposerRefsTests
{
    private static JsonObject Items(params (string Text, string? Display, string Meta)[] items)
    {
        var array = new JsonArray();
        foreach (var (text, display, meta) in items)
        {
            var o = new JsonObject { ["text"] = text, ["meta"] = meta };
            if (display is not null) o["display"] = display;
            array.Add(o);
        }
        return new JsonObject { ["items"] = array };
    }

    [Theory]
    [InlineData("", "@")]
    [InlineData("src/ma", "@src/ma")]
    [InlineData("folder", "@folder:")]
    [InlineData("file:src/", "@file:src/")]
    [InlineData("fold", "@fold")]
    public void Given_what_follows_the_at_When_asked_for_the_word_Then_a_bare_starter_asks_for_its_listing(string query, string word)
    {
        // Given / When / Then
        Assert.Equal(word, ComposerRefs.Word(query));
    }

    [Fact]
    public void Given_a_file_and_a_folder_listed_When_made_into_rows_Then_each_inserts_its_quoted_reference_and_reads_without_dot_slash()
    {
        // Given
        var answer = Items(("@file:./src/main.ts", "main.ts", ""), ("@folder:apps/desktop/", "desktop/", "dir"));

        // When
        var rows = ComposerRefs.Rows("ma", answer);

        // Then
        Assert.Equal(new AtCompletion("file", "src/main.ts", "", "@file:`./src/main.ts`", false, "./src/main.ts"), rows[0]);
        Assert.Equal(new AtCompletion("folder", "apps/desktop/", "dir", "@folder:`apps/desktop/`", false, "apps/desktop/"), rows[1]);
    }

    [Fact]
    public void Given_simple_refs_and_a_mention_When_made_into_rows_Then_they_insert_as_written_with_their_own_kind()
    {
        // Given
        var answer = Items(("@diff", null, "Git diff"), ("@staged", null, "Staged diff"), ("@coder", "@coder (agent)", "agent"));

        // When
        var rows = ComposerRefs.Rows("", answer);

        // Then
        Assert.Equal(["diff", "staged", "simple"], rows.Select(r => r.Kind));
        Assert.Equal(["@diff", "@staged", "@coder"], rows.Select(r => r.Insert));
        Assert.Equal(["@diff", "@staged", "@coder (agent)"], rows.Select(r => r.Display));
        Assert.All(rows, r => Assert.False(r.KeepOpen));
    }

    [Fact]
    public void Given_starters_listed_When_made_into_rows_Then_they_keep_the_menu_open_to_browse()
    {
        // Given
        var answer = Items(("@file:", null, "Attach a file"), ("@folder:", "@folder: (browse)", "Attach a folder"), ("@web:", "@web:", "plugin: web"));

        // When
        var rows = ComposerRefs.Rows("", answer);

        // Then
        Assert.Equal([("@file:", "@file:", true), ("@folder:", "@folder: (browse)", true), ("@web:", "@web:", true)], rows.Select(r => (r.Insert, r.Display, r.KeepOpen)));
        Assert.Equal("file", rows[0].Kind);
        Assert.Equal("", rows[0].Value);
    }

    [Fact]
    public void Given_no_listing_When_made_into_rows_Then_the_matching_starters_are_offered()
    {
        // Given / When
        var rows = ComposerRefs.Rows("f", new JsonObject { ["items"] = new JsonArray() });

        // Then
        Assert.Equal(["@file:", "@folder:"], rows.Select(r => r.Insert));
        Assert.Equal(["Attach a file reference", "Attach a folder reference"], rows.Select(r => r.Meta));
        Assert.All(rows, r => Assert.True(r.KeepOpen));
    }

    [Fact]
    public void Given_a_bare_at_When_starters_are_listed_Then_all_six_show_and_case_is_ignored()
    {
        // Given / When / Then
        Assert.Equal(["file", "folder", "url", "image", "tool", "git"], ComposerRefs.StarterRows("").Select(r => r.Kind));
        Assert.Equal(["url"], ComposerRefs.StarterRows(" U ").Select(r => r.Kind));
        Assert.Empty(ComposerRefs.StarterRows("l"));
        Assert.Empty(ComposerRefs.StarterRows("zz"));
    }

    [Fact]
    public void Given_an_entry_without_text_When_made_into_rows_Then_it_is_skipped()
    {
        // Given
        var answer = new JsonObject { ["items"] = new JsonArray { new JsonObject { ["display"] = "x" }, new JsonObject { ["text"] = "@file:a.txt" } } };

        // When
        var rows = ComposerRefs.Rows("a", answer);

        // Then
        Assert.Equal(["@file:`a.txt`"], rows.Select(r => r.Insert));
    }

    [Theory]
    [InlineData("url", "https://www.example.com/docs/page/?q=1", "example.com/docs/page/?q=1")]
    [InlineData("url", "https://example.com/", "example.com")]
    [InlineData("url", "not a url", "not a url")]
    [InlineData("url", "file:///tmp/notes", "/tmp/notes")]
    [InlineData("url", "file:///", "file:///")]
    [InlineData("folder", "./src/", "src/")]
    [InlineData("file", "./", "./")]
    public void Given_a_reference_When_labelled_Then_it_reads_as_the_reference_client_shows_it(string kind, string value, string label)
    {
        // Given / When / Then
        Assert.Equal(label, ComposerRefs.ChipLabel(kind, value));
    }

    [Theory]
    [InlineData("a b.txt", "`a b.txt`")]
    [InlineData("we`ird", "\"we`ird\"")]
    [InlineData("we`i\"rd", "'we`i\"rd'")]
    [InlineData("a`b\"c'd", "a`b\"c'd")]
    public void Given_a_value_When_quoted_Then_backticks_come_first_then_the_quote_it_lacks(string value, string quoted)
    {
        // Given / When / Then
        Assert.Equal(quoted, ComposerRefs.QuoteRefValue(value));
    }

    [Theory]
    [InlineData("https://example.com/a", "https://example.com/a")]
    [InlineData("a b", "`a b`")]
    [InlineData("x(1)", "`x(1)`")]
    [InlineData("a`b c", "\"a`b c\"")]
    [InlineData("a`b\"c d", "'a`b\"c d'")]
    [InlineData("a`b\"c'd e", "a`b\"c'd e")]
    public void Given_a_value_When_formatted_Then_it_is_quoted_only_when_it_must_be(string value, string formatted)
    {
        // Given / When / Then
        Assert.Equal(formatted, ComposerRefs.FormatRefValue(value));
    }

    [Theory]
    [InlineData("look at @apps/desktop/ now", "look at @folder:`apps/desktop` now")]
    [InlineData("@src/main.ts", "@file:`src/main.ts`")]
    [InlineData("ask @coder and @diff", "ask @coder and @diff")]
    [InlineData("mail me@x.com/a", "mail me@x.com/a")]
    [InlineData("see @file:`a/b.ts` and @c/d", "see @file:`a/b.ts` and @file:`c/d`")]
    [InlineData("@file:`x @a/b`", "@file:`x @a/b`")]
    [InlineData("@/", "@/")]
    [InlineData("no refs here", "no refs here")]
    public void Given_a_draft_When_sent_Then_bare_paths_become_typed_references(string draft, string sent)
    {
        // Given / When / Then
        Assert.Equal(sent, ComposerRefs.Pathify(draft));
    }
}

public class AtCompletionSessionTests
{
    private static async Task<(FakeRpc Rpc, ChatSession Session)> OpenAsync(string profile = "default")
    {
        var rpc = new FakeRpc();
        rpc.Answers["session.resume"] = _ => FakeRpc.Snapshot();
        rpc.Answers["session.transcript"] = _ => new JsonObject { ["rows"] = new JsonArray() };
        rpc.Answers["prompt.submit"] = _ => new JsonObject { ["status"] = "started" };
        var session = new ChatSession(rpc, profile, "s1", profile == "default");
        await session.OpenAsync();
        return (rpc, session);
    }

    [Fact]
    public async Task Given_an_open_chat_When_an_at_query_is_typed_Then_the_owner_lists_paths_for_this_chat()
    {
        // Given
        var (rpc, session) = await OpenAsync("coder");
        rpc.Answers["complete.path"] = _ => new JsonObject { ["items"] = new JsonArray { new JsonObject { ["text"] = "@folder:src/", ["meta"] = "dir" } } };

        // When
        var rows = await session.CompletePathAsync("folder");

        // Then
        var call = rpc.Last("complete.path");
        Assert.Equal(("s1", "@folder:", "coder"), (call["session_id"]!.GetValue<string>(), call["word"]!.GetValue<string>(), call["profile"]!.GetValue<string>()));
        Assert.Equal(["@folder:`src/`"], rows.Select(r => r.Insert));
    }

    [Fact]
    public async Task Given_a_listing_that_fails_When_an_at_query_is_typed_Then_the_starters_are_offered()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        rpc.Failures["complete.path"] = new Mercury.Core.Gateway.GatewayRpcException("complete.path", 4001, "not_found");

        // When
        var rows = await session.CompletePathAsync("ur");

        // Then
        Assert.Equal(["@url:"], rows.Select(r => r.Insert));
    }

    [Fact]
    public async Task Given_a_new_chat_without_a_session_When_an_at_query_is_typed_Then_starters_come_without_asking()
    {
        // Given
        var rpc = new FakeRpc();
        var session = new ChatSession(rpc, "default", null, true);

        // When
        var rows = await session.CompletePathAsync("");

        // Then
        Assert.Equal(6, rows.Count);
        Assert.DoesNotContain(rpc.Calls, c => c.Method == "complete.path");
    }

    [Fact]
    public async Task Given_a_draft_with_a_folder_walked_into_When_sent_Then_the_bare_path_goes_as_a_typed_reference()
    {
        // Given
        var (rpc, session) = await OpenAsync();

        // When
        await session.SendAsync("explain @apps/desktop/ please");

        // Then
        Assert.Equal("explain @folder:`apps/desktop` please", rpc.Last("prompt.submit")["text"]!.GetValue<string>());
    }
}
