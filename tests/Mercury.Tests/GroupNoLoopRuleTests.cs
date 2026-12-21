using Mercury.Core.Groups;

namespace Mercury.Tests;

public class GroupNoLoopRuleTests
{
    private static string Line(string containing) =>
        GroupTemplates.DefaultRules.Split('\n').First(l => l.Contains(containing, StringComparison.Ordinal));

    [Fact]
    public void Given_the_default_rules_When_a_member_sends_a_result_Then_it_asks_nothing_back_and_ends_silently()
    {
        // Given
        var line = Line("send the result back");

        // When
        var quiet = line.Contains("expects_reply=false", StringComparison.Ordinal);

        // Then
        Assert.True(quiet);
        Assert.Contains("NO_REPLY", line);
    }

    [Fact]
    public void Given_the_default_rules_When_a_result_reaches_a_member_Then_it_must_not_acknowledge_it()
    {
        // Given
        var line = Line("When a result or an answer reaches you");

        // When
        var forbidsThanks = line.Contains("no thanks", StringComparison.Ordinal);

        // Then
        Assert.True(forbidsThanks);
        Assert.Contains("NO_REPLY", line);
    }

    [Fact]
    public void Given_the_default_rules_When_read_Then_every_message_needs_a_request_result_or_blocker()
    {
        // Given
        var rules = GroupTemplates.DefaultRules;

        // When
        var hasRule = rules.Contains("Every message carries a request, a result or a blocker", StringComparison.Ordinal);

        // Then
        Assert.True(hasRule);
    }
}
