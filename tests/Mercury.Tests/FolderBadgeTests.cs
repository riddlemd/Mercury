using Mercury.Core.Agents.Folders;

namespace Mercury.Tests;

public class FolderBadgeTests
{
    [Fact]
    public void Given_six_idle_agents_When_summarised_Then_the_count_is_six_with_four_faces_and_no_attention()
    {
        // Given
        (bool, bool)[] agents = [.. Enumerable.Repeat((false, false), 6)];

        // When
        var badge = FolderBadge.Of(agents);

        // Then
        Assert.Equal(new FolderBadge(6, 0, false, 4), badge);
    }

    [Fact]
    public void Given_two_working_agents_and_one_needing_attention_When_summarised_Then_working_is_two_and_attention_is_set()
    {
        // When
        var badge = FolderBadge.Of([(true, false), (true, false), (false, true)]);

        // Then
        Assert.Equal(new FolderBadge(3, 2, true, 3), badge);
    }

    [Fact]
    public void Given_an_empty_folder_When_summarised_Then_everything_is_zero()
    {
        // When
        var badge = FolderBadge.Of([]);

        // Then
        Assert.Equal(new FolderBadge(0, 0, false, 0), badge);
    }
}
