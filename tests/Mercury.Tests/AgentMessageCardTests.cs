using System.Text.Json.Nodes;
using Mercury.Core.Chat;

namespace Mercury.Tests;

/// <summary>The Mercury plugin's <c>agent_message</c> drawn as the same letter card as <c>message_agent</c>, and peer answers
/// (plain text from <c>hermes peer dm</c>, then the plugin's reply keeper) attached to it.</summary>
public class AgentMessageCardTests
{
    private const string Delivery = "da318536eefd9bb4b30b22b047550c994051d9345cb4dc7d7c6ddfd3dcae3000";
    private const string Runner = "proc_0f59d30f1bc1";
    private const string Keeper = "proc_fe8e73264735";

    private static JsonObject Call(string name, string args, string? result) => new()
    {
        ["role"] = "tool", ["name"] = name, ["tool_call_id"] = "c1", ["timestamp"] = 1_000,
        ["args"] = JsonNode.Parse(args), ["content"] = result,
    };

    private static string PeerAck(string process = Runner) =>
        $$"""{"status":"queued","delivery_id":"{{Delivery}}","to":"@painter on peer 'box'","reply_delivery":"notification","process_id":"{{process}}"}""";

    private static string PeerNotice(string output, int code = 0, string process = Runner) =>
        $"[IMPORTANT: Background process {process} completed normally (exit code {code}).\nCommand: python3 dm_delivery.py --run-delivery --author '{{\"id\":\"bot:tower/scribe\"}}' stdin /tmp/dm.txt hermes -p default peer dm box/painter\nOutput:\n{output}\n]";

    private static string KeeperNotice(string json) =>
        $"[IMPORTANT: Background process {Keeper} completed normally (exit code 0).\nCommand: python3 reply_keeper.py peer --agent painter --delivery {Delivery} --peer box\nOutput:\n{json}\n]";

    private const string LeftThere = "Peer 'box' has its Bot Chat open, so the message went into that chat (session 2026_bc) and is answered there. The reply cannot come back on this call. Do NOT resend.";

    private static JsonObject Notice(string content, double at) => new()
    {
        ["role"] = "user", ["display_kind"] = "process_complete", ["timestamp"] = at, ["text"] = content,
    };

    private static List<ChatMessage> Build(params JsonObject[] rows) => TranscriptBuilder.Build(rows);

    private static AgentLetter Letter(List<ChatMessage> messages) =>
        AgentDelivery.Letter(messages.SelectMany(m => m.Parts).OfType<ToolPart>().Single())!;

    [Fact]
    public void Given_an_agent_message_call_When_read_Then_it_is_a_letter_to_the_member_its_reach_names()
    {
        // Given
        var messages = Build(Call("agent_message", """{"target":"box/painter","message":"Check the build."}""", PeerAck()));

        // When
        var letter = Letter(messages);

        // Then
        Assert.Equal(LetterStatus.Queued, letter.Status);
        Assert.Equal(("painter", Delivery), (letter.Targets[0].Handle, letter.Targets[0].DeliveryId));
        Assert.True(AgentDelivery.IsMessageTool("agent_message"));
    }

    [Fact]
    public void Given_an_agent_message_call_and_its_runners_answer_When_built_Then_the_card_is_answered_and_the_notice_folded()
    {
        // Given
        var settled = new JsonObject { ["outcome"] = "@helper answered.", ["reply"] = "done", ["status"] = "settled", ["delivery_id"] = Delivery }.ToJsonString();
        var messages = Build(Call("agent_message", """{"target":"Helper","message":"Do it."}""", PeerAck()), Notice(PeerNotice(settled), 1_100));

        // When
        var letter = Letter(messages);

        // Then
        Assert.Equal(LetterStatus.Answered, letter.Status);
        Assert.Equal("done", letter.Targets[0].Reply!.Text);
        Assert.True(messages.Single(m => m.Notice is not null).Folded);
    }

    [Fact]
    public void Given_a_peers_plain_text_answer_When_built_Then_it_is_attached_as_the_answer_and_the_notice_folded()
    {
        // Given
        var messages = Build(Call("message_agent", """{"target":"box/painter","message":"Ping?"}""", PeerAck()), Notice(PeerNotice("PONG"), 1_100));

        // When
        var letter = Letter(messages);

        // Then
        Assert.Equal(LetterStatus.Answered, letter.Status);
        Assert.Equal(("PONG", "painter"), (letter.Targets[0].Reply!.Text, letter.Targets[0].Reply!.To));
        Assert.True(messages.Single(m => m.Notice is not null).Folded);
    }

    [Fact]
    public void Given_a_peer_that_kept_the_message_When_built_Then_the_card_still_waits_and_the_notice_stays()
    {
        // Given
        var messages = Build(Call("agent_message", """{"target":"box/painter","message":"Long job."}""", PeerAck()), Notice(PeerNotice(LeftThere), 1_100));

        // When
        var letter = Letter(messages);

        // Then
        Assert.Equal(LetterStatus.Queued, letter.Status);
        Assert.False(messages.Single(m => m.Notice is not null).Folded);
    }

    [Fact]
    public void Given_the_reply_keepers_answer_after_the_peer_kept_the_message_When_built_Then_the_card_is_answered_with_it()
    {
        // Given
        var keeper = new JsonObject { ["status"] = "settled", ["reply"] = "All green.", ["outcome"] = "@painter on peer 'box' answered.", ["to"] = "painter", ["delivery_id"] = Delivery }.ToJsonString();
        var messages = Build(Call("agent_message", """{"target":"box/painter","message":"Long job."}""", PeerAck()),
            Notice(PeerNotice(LeftThere), 1_100), Notice(KeeperNotice(keeper), 1_900));

        // When
        var letter = Letter(messages);

        // Then
        Assert.Equal(LetterStatus.Answered, letter.Status);
        Assert.Equal("All green.", letter.Targets[0].Reply!.Text);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1_900), letter.Targets[0].Reply!.At);
    }

    [Fact]
    public void Given_a_pending_receipt_then_the_keepers_answer_for_the_same_delivery_When_built_Then_the_newest_answer_wins()
    {
        // Given
        var pending = new JsonObject { ["outcome"] = "@helper has not answered yet.", ["status"] = "claimed", ["delivery_id"] = Delivery }.ToJsonString();
        var keeper = new JsonObject { ["status"] = "settled", ["reply"] = "finally", ["outcome"] = "@helper answered.", ["to"] = "helper", ["delivery_id"] = Delivery }.ToJsonString();
        var messages = Build(Call("agent_message", """{"target":"Helper","message":"Long job."}""", PeerAck()),
            Notice(PeerNotice(pending), 1_100), Notice(KeeperNotice(keeper), 1_900));

        // When
        var letter = Letter(messages);

        // Then
        Assert.Equal(LetterStatus.Answered, letter.Status);
        Assert.Equal("finally", letter.Targets[0].Reply!.Text);
    }

    [Fact]
    public void Given_a_peer_runner_that_failed_When_built_Then_the_card_failed_with_the_peers_words()
    {
        // Given
        var messages = Build(Call("agent_message", """{"target":"box/painter","message":"Ping?"}""", PeerAck()),
            Notice(PeerNotice("Could not reach peer 'box': connection refused", 1).Replace("completed normally", "exited"), 1_100));

        // When
        var letter = Letter(messages);

        // Then
        Assert.Equal(LetterStatus.Failed, letter.Status);
        Assert.Contains("connection refused", letter.Targets[0].Reply!.Error);
    }

    [Fact]
    public void Given_an_unrelated_process_whose_output_is_text_When_built_Then_it_is_no_answer()
    {
        // Given
        var make = "[IMPORTANT: Background process proc_zzzz completed normally (exit code 0).\nCommand: make\nOutput:\nbuilt\n]";

        // When
        var parsed = AgentDelivery.ParseReplyNotice(make);

        // Then
        Assert.Null(parsed);
    }
}
