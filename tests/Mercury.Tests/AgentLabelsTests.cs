using Mercury.Core.Gateway;

namespace Mercury.Tests;

public class AgentLabelsTests
{
    private static readonly AgentPlace[] Fleet =
    [
        new("local", "Tower", "coder-mac", "Coder"),
        new("local", "Tower", "writer-mac", "Writer"),
        new("local", "Tower", "planner-mac", "Planner"),
        new("studio", "Studio", "coder-win", "Coder"),
        new("laptop", "Laptop", "planner-bot", "planner "),
    ];

    [Fact]
    public void Given_an_agent_whose_name_another_machine_also_uses_When_labelled_Then_its_machine_is_added()
    {
        // Given / When
        var label = AgentLabels.Distinct("local", "coder-mac", Fleet);

        // Then
        Assert.Equal("Coder · Tower", label);
    }

    [Fact]
    public void Given_an_agent_with_a_unique_name_When_labelled_Then_it_stays_plain()
    {
        // Given / When
        var label = AgentLabels.Distinct("local", "writer-mac", Fleet);

        // Then
        Assert.Equal("Writer", label);
    }

    [Fact]
    public void Given_names_that_differ_only_in_case_and_spaces_When_labelled_Then_they_count_as_the_same_name()
    {
        // Given / When
        var label = AgentLabels.Distinct("local", "planner-mac", Fleet);

        // Then
        Assert.Equal("Planner · Tower", label);
    }

    [Fact]
    public void Given_two_agents_with_one_name_on_the_same_machine_When_labelled_Then_no_machine_is_added()
    {
        // Given
        AgentPlace[] fleet = [new("local", "Tower", "a", "Scout"), new("local", "Tower", "b", "Scout"), new("studio", "Studio", "c", "Other")];

        // When
        var label = AgentLabels.Distinct("local", "a", fleet);

        // Then
        Assert.Equal("Scout", label);
    }

    [Fact]
    public void Given_an_agent_not_in_the_roster_When_labelled_Then_its_profile_name_is_shown()
    {
        // Given / When
        var label = AgentLabels.Distinct("local", "gone", Fleet);

        // Then
        Assert.Equal("gone", label);
    }

    [Fact]
    public void Given_agents_with_shared_and_unique_names_When_asked_whether_they_share_Then_only_the_shared_ones_do()
    {
        // Given / When
        var shared = (AgentLabels.Shares("studio", "coder-win", Fleet), AgentLabels.Shares("local", "writer-mac", Fleet), AgentLabels.Shares("local", "gone", Fleet));

        // Then
        Assert.Equal((true, false, false), shared);
    }

    [Theory]
    [InlineData("Coder", "coder-win", "Coder · Studio")]
    [InlineData("Coder", "coder-win@tower", "Coder · Studio")]
    [InlineData("Writer", "writer-mac", "Writer")]
    [InlineData("Coder", null, "Coder")]
    [InlineData("Coder", "nobody", "Coder")]
    public void Given_a_message_from_an_agent_When_its_sender_is_shown_Then_a_shared_name_gets_the_senders_machine(string name, string? handle, string expected)
    {
        // Given / When
        var shown = AgentLabels.Sender(name, handle, Fleet);

        // Then
        Assert.Equal(expected, shown);
    }
}
