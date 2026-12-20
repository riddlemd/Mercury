using Mercury.Core.Groups;

namespace Mercury.Tests;

public class GroupTagWordingTests
{
    [Fact]
    public void Given_the_default_rules_When_read_Then_they_talk_about_tags_not_platforms_and_name_no_machine()
    {
        // When
        var rules = GroupTemplates.DefaultRules;

        // Then
        Assert.Contains("tags", rules);
        Assert.DoesNotContain("platform", rules, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("whose tags cover", rules);
    }

    [Fact]
    public void Given_the_hand_off_option_When_written_into_the_rules_Then_it_names_another_members_tags()
    {
        // When
        var block = GroupRules.Block(new GroupOptions(null, true, null, []));

        // Then
        Assert.Contains("work that needs another member's tags (another OS, architecture or hardware)", block);
        Assert.DoesNotContain("platform", block, StringComparison.OrdinalIgnoreCase);
    }
}
