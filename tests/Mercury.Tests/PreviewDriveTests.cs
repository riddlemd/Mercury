using System.Text.Json.Nodes;
using Mercury.Core.Gateway;
using Mercury.Core.Preview;

namespace Mercury.Tests;

internal sealed class FakeSurface : IPreviewSurface
{
    public List<(Guid Tab, JsonObject Command)> Ran { get; } = [];
    public Func<JsonObject, FrameAnswer> Answer { get; set; } = _ => new FrameAnswer(FrameState.NoFrame);

    public Task<FrameAnswer> RunAsync(Guid previewTabId, JsonObject command, CancellationToken ct)
    {
        Ran.Add((previewTabId, (JsonObject)command.DeepClone()));
        return Task.FromResult(Answer(command));
    }
}

public class PreviewDriveTests
{
    private static readonly Guid Chat = Guid.NewGuid();

    private static PreviewTarget Page(string name = "page.html") => new(PreviewKind.Html, "/work/" + name, name, name);

    private static (PreviewPaneState Pane, FakeSurface Surface, PreviewDriver Driver) Setup(bool active = true, bool open = true)
    {
        var pane = new PreviewPaneState(collapsed: false);
        if (open) pane.Open(Page(), Chat, PreviewOrigin.Local);
        var surface = new FakeSurface();
        return (pane, surface, new PreviewDriver(pane, surface, id => active && id == Chat));
    }

    private static GatewayServerRequest Frame(string method, string json) =>
        new(JsonValue.Create("srq-1"), method, (JsonObject)JsonNode.Parse(json)!);

    private static JsonObject Outcome(JsonObject? answer)
    {
        var value = answer?["value"]?.GetValue<string>();
        Assert.False(string.IsNullOrEmpty(value));
        return (JsonObject)JsonNode.Parse(value!)!;
    }

    [Fact]
    public void Given_a_click_frame_When_parsed_Then_the_command_carries_only_what_the_tool_sent()
    {
        // Given
        var p = (JsonObject)JsonNode.Parse("""{"session_id":"s1","action":"Click","ref":"btn-go","allow_shortcut":true,"max":5}""")!;

        // When
        var request = PreviewDriveRequest.Parse(p);
        var command = request.ToCommand();

        // Then
        Assert.Equal("click", request.Action);
        Assert.Equal("""{"kind":"click","ref":"btn-go","max":5,"allowShortcut":true}""", command.ToJsonString());
    }

    [Fact]
    public void Given_every_field_When_the_command_is_built_Then_each_one_reaches_the_page()
    {
        // Given
        var p = (JsonObject)JsonNode.Parse("""{"action":"type","ref":"r","selector":"#s","text":"t","key":"Enter","submit":true,"full":true,"to":"bottom","amount":-300.0,"max":7,"allow_shortcut":true}""")!;

        // When
        var command = PreviewDriveRequest.Parse(p).ToCommand();

        // Then
        Assert.Equal("""{"kind":"type","ref":"r","selector":"#s","text":"t","key":"Enter","submit":true,"full":true,"to":"bottom","amount":-300,"max":7,"allowShortcut":true}""", command.ToJsonString());
    }

    [Theory]
    [InlineData("elements", true, false)]
    [InlineData("scroll", true, true)]
    [InlineData("hold", true, false)]
    [InlineData("unpin", true, false)]
    [InlineData("strobe", true, false)]
    [InlineData("hover", true, true)]
    [InlineData("forward", true, true)]
    [InlineData("click", true, true)]
    [InlineData("pin", true, false)]
    [InlineData("back", true, true)]
    [InlineData("reload", true, false)]
    [InlineData("vault", true, false)]
    [InlineData("dance", false, false)]
    public void Given_a_verb_When_classified_Then_known_and_acting_verbs_are_told_apart(string action, bool known, bool acts)
    {
        // Given
        var request = PreviewDriveRequest.Parse(new JsonObject { ["action"] = action });

        // When / Then
        Assert.Equal((known, acts), (request.IsKnown, request.Acts));
    }

    [Fact]
    public void Given_text_longer_than_the_cap_When_windowed_Then_the_read_is_cut_at_the_cap_and_reports_the_total()
    {
        // Given
        var text = new string('x', PreviewDriveReply.ReadMaxChars + 500);

        // When
        var whole = PreviewDriveReply.Window([], text, new PreviewReadRequest(null, null));
        var tail = PreviewDriveReply.Window([], text, new PreviewReadRequest(PreviewDriveReply.ReadMaxChars, 100_000));
        var past = PreviewDriveReply.Window([], "abc", new PreviewReadRequest(99, 5));
        var greedy = PreviewDriveReply.Window([], text, new PreviewReadRequest(0, 1_000_000));

        // Then
        Assert.Equal((0, PreviewDriveReply.ReadMaxChars, text.Length), (whole["start"]!.GetValue<int>(), whole["end"]!.GetValue<int>(), whole["total_chars"]!.GetValue<int>()));
        Assert.Equal(PreviewDriveReply.ReadMaxChars, greedy["end"]!.GetValue<int>());
        Assert.Equal(500, tail["text"]!.GetValue<string>().Length);
        Assert.Equal((3, 3, ""), (past["start"]!.GetValue<int>(), past["end"]!.GetValue<int>(), past["text"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Given_a_background_chat_When_the_agent_acts_Then_it_is_refused_in_words_and_the_page_is_not_touched()
    {
        // Given
        var (_, surface, driver) = Setup(active: false);

        // When
        var answer = await driver.AnswerAsync(Chat, Frame("preview.act", """{"action":"click","ref":"btn-go"}"""), default);

        // Then
        var outcome = Outcome(answer);
        Assert.Equal((PreviewDriveReply.NotActive, false), (outcome["error"]!.GetValue<string>(), outcome["success"]!.GetValue<bool>()));
        Assert.Empty(surface.Ran);
    }

    [Fact]
    public async Task Given_a_vault_frame_When_it_arrives_Then_it_is_refused_not_guessed_at()
    {
        // Given
        var (_, surface, driver) = Setup();

        // When
        var answer = await driver.AnswerAsync(Chat, Frame("preview.act", """{"action":"vault","vault":{"operation":"evaluate","target":"t","expression":"1"}}"""), default);

        // Then
        Assert.Equal(PreviewDriveReply.VaultUnavailable, Outcome(answer)["error"]!.GetValue<string>());
        Assert.Empty(surface.Ran);
    }

    [Fact]
    public async Task Given_no_tab_open_When_the_agent_acts_Then_it_hears_that_no_page_is_open()
    {
        // Given
        var (_, surface, driver) = Setup(open: false);

        // When
        var answer = await driver.AnswerAsync(Chat, Frame("preview.act", """{"action":"elements"}"""), default);

        // Then
        Assert.Equal(PreviewDriveReply.NothingOpen, Outcome(answer)["error"]!.GetValue<string>());
        Assert.Empty(surface.Ran);
    }

    [Fact]
    public async Task Given_an_unknown_verb_When_the_agent_acts_Then_it_is_named_back()
    {
        // Given
        var (_, _, driver) = Setup();

        // When
        var answer = await driver.AnswerAsync(Chat, Frame("preview.act", """{"action":"dance"}"""), default);

        // Then
        Assert.Equal("Unknown action: dance", Outcome(answer)["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task Given_a_page_in_the_pane_When_the_agent_clicks_Then_the_page_is_asked_and_its_answer_comes_back_with_the_pages_own_address()
    {
        // Given
        var (pane, surface, driver) = Setup();
        surface.Answer = _ => new FrameAnswer(FrameState.Answered, (JsonObject)JsonNode.Parse("""{"acted":"clicked button \"Go\"","success":true,"url":"about:srcdoc#x","title":"T"}""")!);

        // When
        var answer = await driver.AnswerAsync(Chat, Frame("preview.act", """{"action":"click","ref":"btn-go"}"""), default);

        // Then
        var outcome = Outcome(answer);
        Assert.Equal(("clicked button \"Go\"", "/work/page.html#x"), (outcome["acted"]!.GetValue<string>(), outcome["url"]!.GetValue<string>()));
        var (tab, command) = Assert.Single(surface.Ran);
        Assert.Equal(pane.SelectedFor(Chat)!.Id, tab);
        Assert.Equal("""{"kind":"click","ref":"btn-go"}""", command.ToJsonString());
    }

    [Theory]
    [InlineData("click", true)]
    [InlineData("elements", false)]
    public async Task Given_a_page_that_stops_answering_When_the_agent_acts_Then_an_action_counts_as_done_and_a_read_as_unanswered(string action, bool acted)
    {
        // Given
        var (_, surface, driver) = Setup();
        surface.Answer = _ => new FrameAnswer(FrameState.Silent);

        // When
        var outcome = Outcome(await driver.AnswerAsync(Chat, Frame("preview.act", $$"""{"action":"{{action}}","ref":"r"}"""), default));

        // Then
        Assert.Equal(acted, outcome["success"]!.GetValue<bool>());
        Assert.Equal(acted ? PreviewDriveReply.Navigated : PreviewDriveReply.Unanswered, (acted ? outcome["note"] : outcome["error"])!.GetValue<string>());
    }

    [Fact]
    public async Task Given_a_frame_that_is_not_ready_When_the_agent_acts_Then_it_is_told_to_try_again()
    {
        // Given
        var (_, surface, driver) = Setup();

        // When
        var outcome = Outcome(await driver.AnswerAsync(Chat, Frame("preview.act", """{"action":"elements"}"""), default));

        // Then
        Assert.Equal(PreviewDriveReply.NotReady, outcome["error"]!.GetValue<string>());
        Assert.Single(surface.Ran);
    }

    [Fact]
    public async Task Given_a_page_in_the_pane_When_the_agent_reloads_Then_the_pane_reloads_it_without_asking_the_page()
    {
        // Given
        var (pane, surface, driver) = Setup();
        var before = pane.SelectedFor(Chat)!.Revision;

        // When
        var outcome = Outcome(await driver.AnswerAsync(Chat, Frame("preview.act", """{"action":"reload"}"""), default));

        // Then
        Assert.Equal((before + 1, "reload", PreviewDriveReply.Loading), (pane.SelectedFor(Chat)!.Revision, outcome["acted"]!.GetValue<string>(), outcome["note"]!.GetValue<string>()));
        Assert.Empty(surface.Ran);
    }

    [Theory]
    [InlineData(PreviewKind.Url, "https://a.dev/", "web address")]
    [InlineData(PreviewKind.Image, "/work/a.png", "image")]
    [InlineData(PreviewKind.Pdf, "/work/a.pdf", "PDF")]
    public async Task Given_a_tab_the_pane_cannot_act_in_When_the_agent_acts_Then_it_is_refused_with_the_reason(PreviewKind kind, string location, string mention)
    {
        // Given
        var pane = new PreviewPaneState(collapsed: false);
        pane.Open(new PreviewTarget(kind, location, "x", location), Chat, PreviewOrigin.Local);
        var surface = new FakeSurface();
        var driver = new PreviewDriver(pane, surface, _ => true);

        // When
        var outcome = Outcome(await driver.AnswerAsync(Chat, Frame("preview.act", """{"action":"click","ref":"r"}"""), default));

        // Then
        Assert.False(outcome["success"]!.GetValue<bool>());
        Assert.Contains(mention, outcome["error"]!.GetValue<string>());
        Assert.Empty(surface.Ran);
    }

    [Fact]
    public async Task Given_a_page_from_another_machine_or_a_folded_pane_When_the_agent_acts_Then_it_is_refused()
    {
        // Given
        var pane = new PreviewPaneState(collapsed: false);
        pane.Open(Page(), Chat, new PreviewOrigin("remote-1", "default", "s", null));
        var driver = new PreviewDriver(pane, new FakeSurface(), _ => true);

        // When
        var remote = Outcome(await driver.AnswerAsync(Chat, Frame("preview.act", """{"action":"click","ref":"r"}"""), default));
        pane.Close(pane.SelectedFor(Chat)!.Id);
        pane.Open(Page("b.html"), Chat, PreviewOrigin.Local);
        pane.SetCollapsed(true);
        var folded = Outcome(await driver.AnswerAsync(Chat, Frame("preview.act", """{"action":"click","ref":"r"}"""), default));

        // Then
        Assert.Equal(PreviewDriveReply.RemotePage, remote["error"]!.GetValue<string>());
        Assert.Equal(PreviewDriveReply.Folded, folded["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task Given_a_page_in_the_pane_When_the_agent_reads_Then_the_page_text_comes_back_windowed_with_the_tabs_identity()
    {
        // Given
        var (_, surface, driver) = Setup();
        surface.Answer = _ => new FrameAnswer(FrameState.Answered, (JsonObject)JsonNode.Parse("""{"success":true,"text":"Hello there, world","title":"Greeting","url":"about:srcdoc"}""")!);

        // When
        var outcome = Outcome(await driver.AnswerAsync(Chat, Frame("preview.read", """{"start":6,"count":5}"""), default));

        // Then
        Assert.Equal(("there", 6, 11, 18, "Greeting", "file", "/work/page.html"), (outcome["text"]!.GetValue<string>(), outcome["start"]!.GetValue<int>(), outcome["end"]!.GetValue<int>(),
            outcome["total_chars"]!.GetValue<int>(), outcome["title"]!.GetValue<string>(), outcome["kind"]!.GetValue<string>(), outcome["path"]!.GetValue<string>()));
        Assert.Equal("""{"kind":"read"}""", surface.Ran.Single().Command.ToJsonString());
    }

    [Fact]
    public async Task Given_nothing_open_When_the_agent_reads_Then_the_answer_is_empty_so_the_tool_says_no_tab_answered()
    {
        // Given
        var (_, _, driver) = Setup(open: false);

        // When
        var answer = await driver.AnswerAsync(Chat, Frame("preview.read", "{}"), default);

        // Then
        Assert.Equal("", answer!["value"]!.GetValue<string>());
    }

    [Fact]
    public async Task Given_a_web_address_tab_When_the_agent_reads_Then_it_answers_with_who_it_is_and_points_at_the_tool_that_can_read_it()
    {
        // Given
        var pane = new PreviewPaneState(collapsed: false);
        pane.Open(new PreviewTarget(PreviewKind.Url, "https://a.dev/x", "a.dev/x", "https://a.dev/x"), Chat, PreviewOrigin.Local);
        var surface = new FakeSurface();
        var driver = new PreviewDriver(pane, surface, _ => true);

        // When
        var outcome = Outcome(await driver.AnswerAsync(Chat, Frame("preview.read", "{}"), default));

        // Then
        Assert.Equal(("url", "iframe", "", "https://a.dev/x"), (outcome["kind"]!.GetValue<string>(), outcome["surface"]!.GetValue<string>(), outcome["text"]!.GetValue<string>(), outcome["url"]!.GetValue<string>()));
        Assert.Contains("web_extract", outcome["note"]!.GetValue<string>());
        Assert.Empty(surface.Ran);
    }

    [Fact]
    public async Task Given_two_tabs_When_the_agent_reads_Then_the_answer_lists_them_and_names_the_one_read()
    {
        // Given
        var (pane, surface, driver) = Setup();
        pane.Open(new PreviewTarget(PreviewKind.Image, "/work/a.png", "a.png", "/work/a.png"), Chat, PreviewOrigin.Local);
        surface.Answer = _ => new FrameAnswer(FrameState.Answered, (JsonObject)JsonNode.Parse("""{"success":true,"text":"t"}""")!);

        // When
        var outcome = Outcome(await driver.AnswerAsync(Chat, Frame("preview.read", "{}"), default));

        // Then
        Assert.Equal(2, outcome["tabs"]!.AsArray().Count);
        Assert.Equal(pane.SelectedFor(Chat)!.Id.ToString(), outcome["active_tab_id"]!.GetValue<string>());
        Assert.Contains("read the file itself", outcome["note"]!.GetValue<string>());
    }

    [Fact]
    public async Task Given_a_page_whose_engine_is_not_up_When_the_agent_reads_Then_it_is_told_the_page_is_still_loading()
    {
        // Given
        var (_, _, driver) = Setup();

        // When
        var outcome = Outcome(await driver.AnswerAsync(Chat, Frame("preview.read", "{}"), default));

        // Then
        Assert.Contains("not finished loading", outcome["note"]!.GetValue<string>());
        Assert.Equal("", outcome["text"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("""{"state":"answered","result":{"success":true}}""", FrameState.Answered)]
    [InlineData("""{"state":"silent"}""", FrameState.Silent)]
    [InlineData("""{"state":"noframe"}""", FrameState.NoFrame)]
    [InlineData("""{"state":"answered"}""", FrameState.NoFrame)]
    [InlineData("not json", FrameState.NoFrame)]
    [InlineData(null, FrameState.NoFrame)]
    public void Given_the_page_bridges_json_When_read_Then_each_state_is_told_apart_and_garbage_means_no_frame(string? json, FrameState expected)
    {
        // Given / When
        var answer = FrameAnswer.FromJson(json);

        // Then
        Assert.Equal(expected, answer.State);
    }

    [Fact]
    public void Given_a_page_When_the_driver_is_added_Then_it_goes_before_the_body_closes_and_a_script_closer_in_the_engine_is_refused()
    {
        // Given
        const string html = "<html><body><p>hi</p></body></html>";

        // When
        var driven = PreviewFrame.WithDriver(html, "function(t){}", "tok\"en");
        var bare = PreviewFrame.WithDriver("<p>x</p>", "function(t){}", "t");
        var refused = PreviewFrame.WithDriver(html, "function(t){ '</script>' }", "t");

        // Then
        Assert.Equal("<html><body><p>hi</p><script>(function(t){})(\"tok\\u0022en\")</script></body></html>", driven);
        Assert.EndsWith("<script>(function(t){})(\"t\")</script>", bare);
        Assert.Equal(html, refused);
        Assert.Equal(html, PreviewFrame.WithDriver(html, "", "t"));
    }

    [Fact]
    public async Task Given_a_deleted_file_or_a_source_view_When_the_agent_acts_Then_there_is_no_page_to_act_on()
    {
        // Given
        var (pane, surface, driver) = Setup();
        var tab = pane.SelectedFor(Chat)!;

        // When
        pane.SetShowSource(tab.Id, true);
        var source = Outcome(await driver.AnswerAsync(Chat, Frame("preview.act", """{"action":"click","ref":"r"}"""), default));
        pane.SetShowSource(tab.Id, false);
        pane.SetMissing(tab.Id, true);
        var missing = Outcome(await driver.AnswerAsync(Chat, Frame("preview.act", """{"action":"click","ref":"r"}"""), default));

        // Then
        Assert.Equal(PreviewDriveReply.NotAPage, source["error"]!.GetValue<string>());
        Assert.Equal(PreviewDriveReply.Missing, missing["error"]!.GetValue<string>());
        Assert.Empty(surface.Ran);
    }

    [Fact]
    public async Task Given_two_pages_When_the_agent_reads_Then_the_note_says_which_tab_was_read()
    {
        // Given
        var (pane, surface, driver) = Setup();
        pane.Open(Page("b.html"), Chat, PreviewOrigin.Local);
        surface.Answer = _ => new FrameAnswer(FrameState.Answered, (JsonObject)JsonNode.Parse("""{"success":true,"text":"t","url":"about:srcdoc"}""")!);

        // When
        var outcome = Outcome(await driver.AnswerAsync(Chat, Frame("preview.read", "{}"), default));

        // Then
        Assert.Contains("Multiple preview tabs are open", outcome["note"]!.GetValue<string>());
        Assert.Equal("/work/b.html", outcome["url"]!.GetValue<string>());
    }
}
