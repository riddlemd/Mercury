using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

public class SlashCommandTests
{
    private static JsonObject J(string json) => (JsonObject)JsonNode.Parse(json)!;

    [Theory]
    [InlineData("/compress", "compress", "")]
    [InlineData("  /Compress here 3 ", "compress", "here 3")]
    [InlineData("/title My chat\nname", "title", "My chat\nname")]
    [InlineData("/goal\tship it", "goal", "ship it")]
    [InlineData("/goal    ship it", "goal", "ship it")]
    public void Given_typed_text_that_starts_with_a_command_When_parsed_Then_name_and_argument_split(string text, string name, string arg)
    {
        // Given / When
        var parsed = SlashCommands.Parse(text);

        // Then
        Assert.Equal((name, arg), parsed);
    }

    [Theory]
    [InlineData("hello")]
    [InlineData("/")]
    [InlineData("/ not a command")]
    [InlineData("//etc/hosts is a path")]
    [InlineData("")]
    public void Given_text_that_is_not_a_command_When_parsed_Then_it_is_a_message(string text)
    {
        // Given / When / Then
        Assert.Null(SlashCommands.Parse(text));
    }

    [Theory]
    [InlineData("//etc/hosts", "/etc/hosts")]
    [InlineData("  //x", "/x")]
    [InlineData("plain", "plain")]
    public void Given_the_double_slash_escape_When_unescaped_Then_one_slash_is_dropped(string text, string sent)
    {
        // Given / When / Then
        Assert.Equal(sent, SlashCommands.Unescape(text));
    }

    [Fact]
    public void Given_complete_slash_items_When_parsed_Then_commands_keep_name_display_and_description()
    {
        // Given
        var result = J("""{"items":[{"text":"compress","display":"/compress","meta":"Compress conversation context","kind":"command"},{"text":"x","kind":"file"},{"text":"","display":"/"}]}""");

        // When
        var items = SlashCommands.ParseCompletions(result);

        // Then
        var item = Assert.Single(items);
        Assert.Equal(("compress", "/compress", "Compress conversation context"), (item.Name, item.Display, item.Description));
    }

    [Theory]
    [InlineData("""{"status":"compressed","summary":{"headline":"Compressed: 80 → 12 messages"}}""", "Compressed: 80 → 12 messages")]
    [InlineData("""{"status":"noop","summary":{"noop":true}}""", "Nothing to compress yet.")]
    [InlineData("""{"status":"noop"}""", "Nothing to compress yet.")]
    [InlineData("""{"status":"compressed","summary":{"noop":true,"headline":"Already compact"}}""", "Already compact")]
    [InlineData("""{"status":"preview","lines":["would drop 40 messages","keeps last 2 turns"]}""", "**Preview** (nothing changed)\n\nwould drop 40 messages\nkeeps last 2 turns")]
    [InlineData("""{}""", "Compressed.")]
    public void Given_a_compress_receipt_When_reported_Then_it_reads_as_what_happened(string json, string report)
    {
        // Given / When / Then
        Assert.Equal(report, SlashCommands.CompressReport(J(json)));
    }

    private static async Task<(FakeRpc Rpc, ChatSession Session)> OpenAsync()
    {
        var rpc = new FakeRpc();
        rpc.Answers["session.resume"] = _ => FakeRpc.Snapshot();
        rpc.Answers["session.transcript"] = _ => FakeRpc.Page(null, "q1", "a1", "q2", "a2");
        var session = new ChatSession(rpc, "default", "s1", true);
        await session.OpenAsync();
        return (rpc, session);
    }

    private static ChatMessage Note(ChatSession s) => s.Messages.Last(m => m.Command is not null);

    [Fact]
    public async Task Given_a_gateway_command_When_run_Then_its_output_lands_as_a_note_under_the_command()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        rpc.Answers["slash.exec"] = _ => J("""{"type":"exec","output":"**Account limits**\nweek: 67% left"}""");

        // When
        var outcome = await session.RunCommandAsync("/usage");

        // Then
        Assert.Equal(CommandOutcome.Done, outcome);
        Assert.Equal(("s1", "usage"), (rpc.Last("slash.exec")["session_id"]!.GetValue<string>(), rpc.Last("slash.exec")["command"]!.GetValue<string>()));
        var note = Note(session);
        Assert.Equal(("/usage", "**Account limits**\nweek: 67% left", false, (string?)null), (note.Command, note.PlainText, note.Pending, note.Error));
        Assert.DoesNotContain(rpc.Calls, c => c.Method == "prompt.submit");
    }

    [Fact]
    public async Task Given_a_command_that_becomes_a_prompt_When_run_Then_its_message_is_sent()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        rpc.Answers["slash.exec"] = _ => J("""{"type":"send","message":"Make a plan for: ship it","display":"/plan ship it","notice":"Planning…"}""");

        // When
        await session.RunCommandAsync("/plan ship it");

        // Then
        Assert.Equal("Make a plan for: ship it", rpc.Last("prompt.submit")["text"]!.GetValue<string>());
        Assert.Equal("Planning…", Note(session).PlainText);
    }

    [Fact]
    public async Task Given_a_command_the_gateway_refuses_When_run_Then_the_note_says_so_with_its_hint()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        rpc.Failures["slash.exec"] = new GatewayRpcException("slash.exec", 4001, "unsupported_command", J("""{"detail":"Run it in a terminal."}"""));

        // When
        await session.RunCommandAsync("/backup export");

        // Then
        var note = Note(session);
        Assert.Equal("`/backup` isn't available here. Run it in a terminal.", note.PlainText);
        Assert.NotNull(note.Error);
    }

    [Fact]
    public async Task Given_compress_When_run_Then_the_compress_mutation_carries_its_arguments_and_the_transcript_reloads()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        var transcriptReads = rpc.Calls.Count(c => c.Method == "session.transcript");
        rpc.Answers["session.mutate"] = _ => J("""{"status":"compressed","revision":4,"execution_generation":5,"summary":{"headline":"Compressed: 4 → 2 messages"}}""");
        rpc.Answers["session.transcript"] = _ => FakeRpc.Page(null, "summary", "ok");

        // When
        await session.RunCommandAsync("/compact here 2");

        // Then
        var sent = rpc.Last("session.mutate");
        Assert.Equal(("compress", "here 2"), (sent["operation"]!.GetValue<string>(), sent["payload"]!["focus"]!.GetValue<string>()));
        Assert.Equal(transcriptReads + 1, rpc.Calls.Count(c => c.Method == "session.transcript"));
        Assert.Equal(["summary", "ok", "Compressed: 4 → 2 messages"], session.Messages.Select(m => m.PlainText));
        Assert.Equal((4L, 5L), (session.Revision, session.ExecutionGeneration));
    }

    [Fact]
    public async Task Given_a_compress_preview_When_run_Then_nothing_reloads_and_the_preview_shows()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        rpc.Answers["session.mutate"] = _ => J("""{"status":"preview","lines":["would drop 2"]}""");
        var before = rpc.Calls.Count(c => c.Method == "session.transcript");

        // When
        await session.RunCommandAsync("/compress --preview");

        // Then
        Assert.Equal(before, rpc.Calls.Count(c => c.Method == "session.transcript"));
        Assert.Contains("would drop 2", Note(session).PlainText);
        Assert.Equal(0, rpc.Last("session.mutate")["payload"]!.AsObject().Count(kv => kv.Key != "focus"));
    }

    [Fact]
    public async Task Given_bare_compress_When_run_Then_the_payload_is_empty()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        rpc.Answers["session.mutate"] = _ => J("""{"status":"noop"}""");

        // When
        await session.RunCommandAsync("/compress");

        // Then
        Assert.Empty(rpc.Last("session.mutate")["payload"]!.AsObject());
    }

    [Theory]
    [InlineData("/new", CommandOutcome.NewChat)]
    [InlineData("/clear", CommandOutcome.NewChat)]
    [InlineData("/model", CommandOutcome.OpenModelPicker)]
    public async Task Given_a_command_the_window_acts_on_When_run_Then_it_comes_back_as_an_outcome_and_nothing_is_sent(string typed, CommandOutcome expected)
    {
        // Given
        var (rpc, session) = await OpenAsync();
        var before = rpc.Calls.Count;

        // When
        var outcome = await session.RunCommandAsync(typed);

        // Then
        Assert.Equal(expected, outcome);
        Assert.Equal(before, rpc.Calls.Count);
        Assert.DoesNotContain(session.Messages, m => m.Command is not null);
    }

    [Fact]
    public async Task Given_stop_When_run_Then_the_turn_is_interrupted()
    {
        // Given
        var (rpc, session) = await OpenAsync();

        // When
        var outcome = await session.RunCommandAsync("/stop");

        // Then
        Assert.Equal(CommandOutcome.Stop, outcome);
        Assert.Contains(rpc.Calls, c => c.Method == "session.interrupt");
    }

    [Fact]
    public async Task Given_title_with_a_name_When_run_Then_session_title_sets_it()
    {
        // Given
        var (rpc, session) = await OpenAsync();

        // When
        await session.RunCommandAsync("/title Release notes");

        // Then
        Assert.Equal("Release notes", rpc.Last("session.title")["title"]!.GetValue<string>());
        Assert.Contains("Release notes", Note(session).PlainText);
    }

    [Fact]
    public async Task Given_model_with_a_name_When_run_Then_the_best_match_is_switched_to()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        rpc.Answers["model.options"] = _ => J("""{"provider":"anthropic","providers":[{"slug":"anthropic","name":"Anthropic","models":["claude-sonnet-5-5","claude-sonnet-5"]}]}""");

        // When
        await session.RunCommandAsync("/model claude-sonnet-5");

        // Then
        Assert.Equal("claude-sonnet-5", rpc.Last("session.mutate")["payload"]!["model"]!.GetValue<string>());
        Assert.Equal("Switched to Claude Sonnet 5.", Note(session).PlainText);
    }

    [Fact]
    public async Task Given_model_with_no_match_When_run_Then_the_note_says_so_and_nothing_switches()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        rpc.Answers["model.options"] = _ => J("""{"providers":[{"slug":"anthropic","models":["claude-sonnet-5-5"]}]}""");

        // When
        await session.RunCommandAsync("/model gpt-9");

        // Then
        Assert.DoesNotContain(rpc.Calls, c => c.Method == "session.mutate");
        Assert.Equal("No model matches “gpt-9”.", Note(session).PlainText);
    }

    [Fact]
    public async Task Given_a_chat_with_no_session_yet_When_a_command_runs_Then_the_note_asks_for_a_first_message()
    {
        // Given
        var rpc = new FakeRpc();
        var session = new ChatSession(rpc, "default", null, true);

        // When
        await session.RunCommandAsync("/usage");

        // Then
        Assert.Empty(rpc.Calls);
        Assert.Contains("send a message first", Note(session).PlainText);
    }

    [Fact]
    public async Task Given_an_escaped_slash_When_run_Then_it_is_sent_as_a_message()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        session.HandleEvent(new GatewayEvent("message.complete", "s1", J("""{"text":"","status":"complete"}"""), new JsonObject { ["seq"] = 30 }));

        // When
        await session.RunCommandAsync("//etc/hosts holds names");

        // Then
        Assert.Equal("/etc/hosts holds names", rpc.Last("prompt.submit")["text"]!.GetValue<string>());
    }

    [Fact]
    public async Task Given_commands_were_run_When_history_is_asked_Then_they_recall_in_order_with_messages()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        rpc.Answers["slash.exec"] = _ => J("""{"type":"exec","output":"ok"}""");

        // When
        await session.RunCommandAsync("/usage");

        // Then
        Assert.Equal(["q1", "q2", "/usage"], session.PromptHistory());
    }
}
