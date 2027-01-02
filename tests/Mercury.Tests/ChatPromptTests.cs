using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

internal sealed class AnsweringRpc : IGatewayRpc
{
    public FakeRpc Inner { get; } = new();
    public List<(JsonNode Id, JsonObject Result)> FrameAnswers { get; } = [];

    public Task<JsonNode?> RequestAsync(string method, JsonObject? parameters = null, TimeSpan? timeout = null, CancellationToken ct = default) =>
        Inner.RequestAsync(method, parameters, timeout, ct);

    public Task AnswerServerRequestAsync(JsonNode id, JsonObject result)
    {
        FrameAnswers.Add((id.DeepClone(), (JsonObject)result.DeepClone()));
        return Task.CompletedTask;
    }
}

public class ChatPromptTests
{
    private static async Task<(AnsweringRpc Rpc, ChatSession Session)> OpenAsync(JsonArray? prompts = null, bool running = true)
    {
        var rpc = new AnsweringRpc();
        rpc.Inner.Answers["session.resume"] = _ =>
        {
            var snap = FakeRpc.Snapshot(running: running);
            if (prompts is not null) snap["prompts"] = prompts.DeepClone();
            return snap;
        };
        rpc.Inner.Answers["session.transcript"] = _ => FakeRpc.Page(null, "q", "a");
        rpc.Inner.Answers["session.events.since"] = _ => new JsonObject { ["events"] = new JsonArray() };
        var session = new ChatSession(rpc, "default", "s1", true);
        await session.OpenAsync();
        return (rpc, session);
    }

    private static GatewayEvent Ev(string type, string payload, long seq) =>
        new(type, "s1", JsonNode.Parse(payload), new JsonObject { ["seq"] = seq, ["session_id"] = "s1", ["type"] = type });

    private const string ApprovalEvent = """{"kind":"approval","prompt_id":"p1","execution_generation":3,"command":"rm -rf build","description":"recursive delete","choices":["once","deny","session","always"],"timeout_s":120}""";

    private static GatewayServerRequest Frame(string method, string json) => new(JsonValue.Create("srv-1"), method, (JsonObject)JsonNode.Parse(json)!);

    [Fact]
    public async Task Given_an_open_chat_When_an_approval_event_arrives_Then_a_prompt_shows_and_the_strip_waits_for_the_person()
    {
        // Given
        var (_, session) = await OpenAsync();

        // When
        session.HandleEvent(Ev("approval.request", ApprovalEvent, 11));

        // Then
        var prompt = Assert.Single(session.Prompts);
        Assert.Equal((PromptKind.Approval, "rm -rf build", "recursive delete"), (prompt.Kind, prompt.Command, prompt.Description));
        Assert.Equal(["once", "deny", "session", "always"], prompt.Choices);
        Assert.NotNull(prompt.Deadline);
        Assert.True(session.NeedsInput);
        Assert.Equal(("Waiting for your approval", ActivityKind.NeedsInput), (session.Activity!.Text, session.Activity.Kind));
    }

    [Fact]
    public async Task Given_an_approval_from_an_event_When_the_person_allows_it_Then_approval_respond_carries_the_prompt_and_its_generation()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        session.HandleEvent(Ev("approval.request", ApprovalEvent, 11));

        // When
        await session.ApproveAsync(session.Prompts[0], "session");

        // Then
        var sent = rpc.Inner.Last("approval.respond");
        Assert.Equal(("s1", 3L, "p1", "session"), (sent["session_id"]!.GetValue<string>(), sent["execution_generation"]!.GetValue<long>(), sent["prompt_id"]!.GetValue<string>(), sent["choice"]!.GetValue<string>()));
        Assert.Empty(session.Prompts);
        Assert.Empty(rpc.FrameAnswers);
    }

    [Fact]
    public async Task Given_a_tool_running_When_its_approval_is_answered_Then_the_strip_goes_back_to_the_tool()
    {
        // Given
        var (_, session) = await OpenAsync();
        session.HandleEvent(Ev("tool.start", """{"tool_id":"t","name":"terminal","context":"rm -rf build"}""", 11));
        session.HandleEvent(Ev("approval.request", ApprovalEvent, 12));

        // When
        await session.ApproveAsync(session.Prompts[0], "once");

        // Then
        Assert.Equal(("Running command", ActivityKind.RunningTool), (session.Activity!.Text, session.Activity.Kind));
        Assert.False(session.NeedsInput);
    }

    [Fact]
    public async Task Given_a_prompt_showing_When_another_window_answers_it_Then_the_settled_event_removes_it()
    {
        // Given
        var (_, session) = await OpenAsync();
        session.HandleEvent(Ev("approval.request", ApprovalEvent, 11));

        // When
        session.HandleEvent(Ev("approval.settled", """{"prompt_id":"p1","execution_generation":3}""", 12));

        // Then
        Assert.Empty(session.Prompts);
    }

    [Fact]
    public async Task Given_a_prompt_showing_When_the_gateway_withdraws_it_Then_request_cancel_removes_it()
    {
        // Given
        var (_, session) = await OpenAsync();
        Assert.True(session.ClaimRequest(Frame("approval", """{"session_id":"s1","request_id":"q1","command":"ls"}""")));

        // When
        session.HandleEvent(Ev("request.cancel", """{"id":"srv-1","method":"approval","reason":"timeout"}""", 11));

        // Then
        Assert.Empty(session.Prompts);
    }

    [Fact]
    public async Task Given_a_prompt_showing_When_the_turn_ends_Then_it_goes_with_the_turn()
    {
        // Given
        var (_, session) = await OpenAsync();
        session.HandleEvent(Ev("message.start", """{"turn_id":"t1"}""", 11));
        session.HandleEvent(Ev("approval.request", ApprovalEvent, 12));

        // When
        session.HandleEvent(Ev("message.complete", """{"text":"done","status":"complete"}""", 13));

        // Then
        Assert.Empty(session.Prompts);
    }

    [Fact]
    public async Task Given_the_same_approval_delivered_twice_When_applied_Then_one_prompt_shows()
    {
        // Given
        var (_, session) = await OpenAsync();
        session.HandleEvent(Ev("approval.request", ApprovalEvent, 11));

        // When
        session.HandleEvent(Ev("approval.request", ApprovalEvent, 12));

        // Then
        Assert.Single(session.Prompts);
    }

    [Fact]
    public async Task Given_a_chat_opened_while_a_prompt_waits_When_the_snapshot_lists_it_Then_it_shows()
    {
        // Given
        var open = new JsonArray(JsonNode.Parse("""{"kind":"clarify","prompt_id":"c1","execution_generation":3,"question":"Which branch?","choices":["main","dev"],"multi_select":false}"""));

        // When
        var (_, session) = await OpenAsync(open);

        // Then
        var prompt = Assert.Single(session.Prompts);
        var question = Assert.Single(prompt.Questions);
        Assert.Equal((PromptKind.Clarify, "c1", "Which branch?"), (prompt.Kind, question.Id, question.Question));
        Assert.Equal(["main", "dev"], question.Choices);
        Assert.Equal("Waiting for your answer", session.Activity!.Text);
    }

    [Fact]
    public async Task Given_a_clarify_from_an_event_When_answered_Then_clarify_respond_carries_the_answer()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        session.HandleEvent(Ev("clarify.request", """{"kind":"clarify","prompt_id":"c1","execution_generation":3,"question":"Which?","choices":[]}""", 11));

        // When
        await session.AnswerAsync(session.Prompts[0], new Dictionary<string, string?> { ["c1"] = "the second one" });

        // Then
        var sent = rpc.Inner.Last("clarify.respond");
        Assert.Equal(("c1", "the second one"), (sent["prompt_id"]!.GetValue<string>(), sent["answer"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Given_someone_filling_in_a_question_When_they_keep_typing_Then_the_gateway_hears_once_per_five_seconds_and_the_deadline_moves()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        var calls = 0;
        rpc.Inner.Answers["clarify.activity"] = _ => { calls++; return new JsonObject { ["status"] = "ok" }; };
        session.HandleEvent(Ev("clarify.request", """{"kind":"clarify","prompt_id":"c1","execution_generation":3,"question":"Which?","timeout_s":90}""", 11));
        var first = session.Prompts[0];
        await Task.Delay(30);

        // When
        await session.ClarifyActivityAsync(first);
        await session.ClarifyActivityAsync(session.Prompts[0]);

        // Then
        Assert.Equal(1, calls);
        var sent = rpc.Inner.Last("clarify.activity");
        Assert.Equal(("s1", "c1"), (sent["session_id"]!.GetValue<string>(), sent["request_id"]!.GetValue<string>()));
        Assert.True(session.Prompts[0].Deadline > first.Deadline);
    }

    [Fact]
    public async Task Given_an_older_gateway_When_activity_is_reported_Then_its_refusal_is_ignored()
    {
        // Given: no answer for clarify.activity, so the fake refuses it as unknown
        var (_, session) = await OpenAsync();
        session.HandleEvent(Ev("clarify.request", """{"kind":"clarify","prompt_id":"c1","execution_generation":3,"question":"Which?","timeout_s":90}""", 11));
        var before = session.Prompts[0].Deadline;

        // When
        await session.ClarifyActivityAsync(session.Prompts[0]);

        // Then
        Assert.Equal(before, session.Prompts[0].Deadline);
    }

    [Fact]
    public async Task Given_a_clarify_from_an_event_When_skipped_Then_the_answer_is_empty_which_is_the_gateways_skip()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        session.HandleEvent(Ev("clarify.request", """{"kind":"clarify","prompt_id":"c1","execution_generation":3,"question":"Which?"}""", 11));

        // When
        await session.AnswerAsync(session.Prompts[0], new Dictionary<string, string?> { ["c1"] = null });

        // Then
        Assert.Equal("", rpc.Inner.Last("clarify.respond")["answer"]!.GetValue<string>());
    }

    [Fact]
    public async Task Given_an_approval_frame_claimed_When_the_person_denies_it_Then_the_frame_is_answered_not_the_rpc()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        session.ClaimRequest(Frame("approval", """{"session_id":"s1","request_id":"q1","command":"ls","allow_permanent":false}"""));

        // When
        await session.ApproveAsync(session.Prompts[0], "deny");

        // Then
        var (id, result) = Assert.Single(rpc.FrameAnswers);
        Assert.Equal(("srv-1", "deny"), (id.ToString(), result["choice"]!.GetValue<string>()));
        Assert.DoesNotContain(rpc.Inner.Calls, c => c.Method == "approval.respond");
    }

    [Theory]
    [InlineData("sudo", """{"session_id":"s1","command":"sudo apt install x"}""", "Password for sudo", true)]
    [InlineData("secret", """{"session_id":"s1","env_var":"GITHUB_TOKEN","prompt":"Paste a token"}""", "Value for GITHUB_TOKEN", true)]
    [InlineData("vault.unlock_prompt", """{"session_id":"s1","backend":"bitwarden","display_name":"Bitwarden"}""", "Unlock Bitwarden", true)]
    [InlineData("vault.save_login", """{"session_id":"s1","origin":"https://x.com","site":"x.com"}""", "Save a login for x.com", true)]
    [InlineData("vault.code", """{"session_id":"s1","site":"x.com"}""", "Code for x.com", false)]
    public async Task Given_a_one_value_request_When_claimed_Then_a_card_asks_for_it_and_needs_the_person(string method, string ps, string title, bool masked)
    {
        // Given
        var (_, session) = await OpenAsync();

        // When
        var claimed = session.ClaimRequest(Frame(method, ps));

        // Then
        Assert.True(claimed);
        var prompt = Assert.Single(session.Prompts);
        Assert.Equal((PromptKind.Secret, title, masked), (prompt.Kind, prompt.SecretTitle, prompt.SecretMasked));
        Assert.True(GatewayServerRequest.AsksAPerson(method));
    }

    [Fact]
    public async Task Given_a_sudo_card_When_answered_or_a_login_saved_Then_the_frame_gets_the_value_and_a_skip_sends_empty()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        session.ClaimRequest(Frame("sudo", """{"session_id":"s1","command":"sudo ls"}"""));
        session.ClaimRequest(new GatewayServerRequest(JsonValue.Create("srv-2"), "vault.save_login", (JsonObject)JsonNode.Parse("""{"session_id":"s1","origin":"o","site":"x.com"}""")!));
        session.ClaimRequest(new GatewayServerRequest(JsonValue.Create("srv-3"), "vault.code", (JsonObject)JsonNode.Parse("""{"session_id":"s1"}""")!));

        // When
        await session.AnswerSecretAsync(session.Prompts[0], "hunter2");
        await session.AnswerSecretAsync(session.Prompts[0], PendingPrompt.SecretAnswer(SecretAsk.SaveLogin, "pw", "me@x.com"));
        await session.AnswerSecretAsync(session.Prompts[0], "");

        // Then
        Assert.Empty(session.Prompts);
        Assert.Equal(["srv-1=hunter2", "srv-2={\"identifier\":\"me@x.com\",\"password\":\"pw\"}", "srv-3="],
            rpc.FrameAnswers.Select(a => $"{a.Id}={a.Result["value"]!.GetValue<string>()}"));
    }

    [Fact]
    public async Task Given_an_approval_frame_that_forbids_remembering_When_claimed_Then_only_the_allowed_choices_show()
    {
        // Given
        var (_, session) = await OpenAsync();

        // When
        session.ClaimRequest(Frame("approval", """{"session_id":"s1","request_id":"q1","command":"ls","allow_permanent":false}"""));
        session.ClaimRequest(new GatewayServerRequest(JsonValue.Create("srv-2"), "approval", (JsonObject)JsonNode.Parse("""{"session_id":"s1","request_id":"q2","smart_denied":true}""")!));

        // Then
        Assert.Equal(["once", "deny", "session"], session.Prompts[0].Choices);
        Assert.Equal(["once", "deny"], session.Prompts[1].Choices);
    }

    [Fact]
    public async Task Given_an_approval_shown_from_its_event_When_its_frame_arrives_Then_one_card_remains_answered_through_the_frame()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        session.HandleEvent(Ev("approval.request", ApprovalEvent.Replace("\"p1\"", "\"q1\""), 11));

        // When
        session.ClaimRequest(Frame("approval", """{"session_id":"s1","request_id":"q1","command":"rm -rf build"}"""));
        await session.ApproveAsync(Assert.Single(session.Prompts), "once");

        // Then
        Assert.Single(rpc.FrameAnswers);
        Assert.DoesNotContain(rpc.Inner.Calls, c => c.Method == "approval.respond");
    }

    [Fact]
    public async Task Given_a_batch_clarify_frame_When_answered_Then_every_question_is_in_the_answers_with_skips_as_null()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        session.ClaimRequest(Frame("clarify", """{"session_id":"s1","questions":[{"qid":"a","question":"Name?"},{"qid":"b","question":"Color?","choices":["red","blue"],"multi_select":true}]}"""));

        // When
        await session.AnswerAsync(session.Prompts[0], new Dictionary<string, string?> { ["a"] = "Mercury", ["b"] = " " });

        // Then
        var result = Assert.Single(rpc.FrameAnswers).Result;
        Assert.Equal("submitted", result["outcome"]!.GetValue<string>());
        Assert.Equal("Mercury", result["answers"]!["a"]!.GetValue<string>());
        Assert.True(result["answers"]!.AsObject().ContainsKey("b"));
        Assert.Null(result["answers"]!["b"]);
        Assert.Empty(session.Prompts);
    }

    [Theory]
    [InlineData("preview.open")]
    [InlineData("setup_beat")]
    public async Task Given_a_frame_this_client_does_not_show_When_offered_Then_it_is_not_claimed(string method)
    {
        // Given
        var (_, session) = await OpenAsync();

        // When
        var claimed = session.ClaimRequest(Frame(method, """{"session_id":"s1"}"""));

        // Then
        Assert.False(claimed);
        Assert.Empty(session.Prompts);
    }

    [Fact]
    public async Task Given_the_gateway_refuses_an_answer_When_approving_Then_the_card_comes_back_with_the_reason()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        session.HandleEvent(Ev("approval.request", ApprovalEvent, 11));
        rpc.Inner.Failures["approval.respond"] = new GatewayRpcException("approval.respond", 4001, "invalid_params", null);

        // When
        await session.ApproveAsync(session.Prompts[0], "once");

        // Then
        Assert.Single(session.Prompts);
        Assert.Contains("invalid_params", session.Error);
    }

    [Theory]
    [InlineData("once", "Run")]
    [InlineData("session", "Allow this session")]
    [InlineData("always", "Always allow…")]
    [InlineData("deny", "Reject")]
    [InlineData("view", "View")]
    public void Given_a_choice_When_labelled_Then_it_reads_as_an_action(string choice, string label)
    {
        // Given / When
        var said = PendingPrompt.ChoiceLabel(choice);

        // Then
        Assert.Equal(label, said);
    }
}
