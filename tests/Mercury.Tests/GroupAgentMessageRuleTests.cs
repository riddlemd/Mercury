using Mercury.Core.Groups;

namespace Mercury.Tests;

/// <summary>The default rules tell bots which tool reaches a member from which chat, and how to answer an agent_message request.</summary>
public class GroupAgentMessageRuleTests
{
    private static string Line(string marker) =>
        GroupTemplates.DefaultRules.Split('\n').First(l => l.Contains(marker, StringComparison.Ordinal));

    [Fact]
    public void Given_the_default_rules_When_read_Then_ordinary_chats_use_agent_message_and_bot_chat_uses_message_agent()
    {
        // Given / When
        var line = Line("Reach a member");

        // Then
        Assert.Contains("`agent_message` in an ordinary chat", line);
        Assert.Contains("`message_agent` in your Bot Chat", line);
    }

    [Fact]
    public void Given_the_default_rules_When_read_Then_messages_are_never_relayed_through_default_or_matrix()
    {
        // Given / When
        var line = Line("Reach a member");

        // Then
        Assert.Contains("never relay it through `default`, another bot or Matrix", line);
    }

    [Fact]
    public void Given_the_default_rules_When_read_Then_a_request_sent_with_agent_message_is_answered_in_the_final_reply()
    {
        // Given / When
        var line = Line("send the result back");

        // Then
        Assert.Contains("`(ref am-", line);
        Assert.Contains("answer in your final reply", line);
    }
}
