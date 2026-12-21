using Mercury.Core.Groups;

namespace Mercury.Tests;

public class GroupReplyRuleTests
{
    [Fact]
    public void Given_the_default_rules_When_read_Then_a_member_asked_for_work_must_send_the_result_back_with_message_agent()
    {
        // Given
        var rules = GroupTemplates.DefaultRules;

        // When
        var line = rules.Split('\n').FirstOrDefault(l => l.Contains("send the result back", StringComparison.Ordinal));

        // Then
        Assert.NotNull(line);
        Assert.Contains("message_agent", line);
        Assert.Contains("does not reach them", line);
    }

    [Fact]
    public void Given_the_default_rules_When_read_Then_every_request_says_where_to_send_the_result()
    {
        // Given
        var rules = GroupTemplates.DefaultRules;

        // When
        var line = rules.Split('\n').First(l => l.Contains("One request per message", StringComparison.Ordinal));

        // Then
        Assert.Contains("where to send it", line);
    }

    [Fact]
    public void Given_a_new_group_file_When_rendered_Then_its_rules_carry_the_reply_rule()
    {
        // Given
        var file = GroupTemplates.Render(GroupTemplates.DefaultRules, "Studio", "ship it", "owner/name", ["A", "B"]);

        // When
        var rules = GroupMembership.Rules(file);

        // Then
        Assert.Contains("send the result back", rules);
    }
}
