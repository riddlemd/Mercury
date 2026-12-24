using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Groups;

namespace Mercury.Tests;

public class GroupTimelineMultiTargetTests
{
    private static readonly GroupMember Mac = new("scribe-mac", "Laptop", [], "laptop/scribe-mac");
    private static readonly GroupMember Bot = new("scribe-bot", "Tower", [], "tower/scribe-bot");
    private static readonly GroupMember Editor = new("editor", "Tower", [], "tower/editor");

    private static JsonObject Call(string target, string message, double at, string id = "c1") => new()
    {
        ["role"] = "tool", ["name"] = "message_agent", ["tool_call_id"] = id, ["timestamp"] = at,
        ["args"] = new JsonObject { ["target"] = target, ["message"] = message },
        ["content"] = "{\"status\":\"queued\",\"delivery_id\":\"d-" + id + "\"}",
    };

    private static JsonObject Prompt(string text, double at, long row) => new() { ["role"] = "user", ["row_id"] = row, ["timestamp"] = at, ["text"] = text };

    private static List<ChatMessage> Chat(params JsonObject[] rows) => TranscriptBuilder.Build(rows);

    [Fact]
    public void Given_one_letter_to_two_members_and_both_arrivals_When_built_Then_it_shows_once_marked_delivered_by_the_first_arrival()
    {
        // Given
        var mac = Chat(Call("scribe-bot,editor", "Please re-run the tests.", 110));
        var bot = Chat(Prompt("Message from 🤖 Scribe (mac) (@scribe-mac): Please re-run the tests.", 112, 9));
        var editor = Chat(Prompt("Message from 🤖 Scribe (mac) (@scribe-mac): Please re-run the tests.", 115, 4));

        // When
        var items = GroupTimeline.Build([Mac, Bot, Editor], [mac, bot, editor]);

        // Then
        var item = Assert.Single(items);
        Assert.NotNull(item.Letter);
        Assert.Equal([1, 2], item.To);
        Assert.Equal((1, bot[0].Id), (item.Delivered!.Member, item.Delivered.MessageId));
    }

    [Fact]
    public void Given_one_letter_to_two_members_and_only_the_second_arrival_When_built_Then_the_letter_is_marked_delivered_by_it()
    {
        // Given
        var mac = Chat(Call("scribe-bot,editor", "Please re-run the tests.", 110));
        var editor = Chat(Prompt("Message from 🤖 Scribe (mac) (@scribe-mac): Please re-run the tests.", 115, 4));

        // When
        var items = GroupTimeline.Build([Mac, Bot, Editor], [mac, null, editor]);

        // Then
        var item = Assert.Single(items);
        Assert.Equal((2, editor[0].Id), (item.Delivered!.Member, item.Delivered.MessageId));
    }

    [Fact]
    public void Given_two_multi_member_letters_with_the_same_words_When_built_Then_each_letter_gets_its_own_arrivals()
    {
        // Given
        var mac = Chat(Call("scribe-bot,editor", "ping", 100), Call("scribe-bot,editor", "ping", 500, "c2"));
        var bot = Chat(Prompt("Message from 🤖 Scribe (mac) (@scribe-mac): ping", 101, 1), Prompt("Message from 🤖 Scribe (mac) (@scribe-mac): ping", 501, 2));
        var editor = Chat(Prompt("Message from 🤖 Scribe (mac) (@scribe-mac): ping", 102, 1), Prompt("Message from 🤖 Scribe (mac) (@scribe-mac): ping", 502, 2));

        // When
        var items = GroupTimeline.Build([Mac, Bot, Editor], [mac, bot, editor]);

        // Then
        Assert.Equal(2, items.Count);
        Assert.Equal([bot[0].Id, bot[1].Id], items.Select(i => i.Delivered!.MessageId));
    }
}
