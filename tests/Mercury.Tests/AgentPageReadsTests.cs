using Mercury.Core.Agents;

namespace Mercury.Tests;

/// <summary>The agent page's reads: one that failed (or never ran because the machine was offline) is read again when the machine is back.</summary>
public class AgentPageReadsTests
{
    [Fact]
    public void Given_a_failed_read_When_the_retries_are_listed_Then_it_is_in_the_list()
    {
        // Given
        var reads = new AgentPageReads();
        reads.Start("skills");
        reads.Finish("skills", "timed out");

        // When
        var retry = reads.ToRetry();

        // Then
        Assert.Equal(["skills"], retry);
        Assert.Equal("timed out", reads.Failed["skills"]);
    }

    [Fact]
    public void Given_a_read_that_succeeded_When_the_retries_are_listed_Then_it_is_not_in_the_list()
    {
        // Given
        var reads = new AgentPageReads();
        reads.Start("skills");
        reads.Finish("skills", null);

        // When
        var retry = reads.ToRetry();

        // Then
        Assert.Empty(retry);
        Assert.Empty(reads.Failed);
    }

    [Fact]
    public void Given_a_failed_read_that_is_running_again_When_the_retries_are_listed_Then_it_is_not_started_twice()
    {
        // Given
        var reads = new AgentPageReads();
        reads.Start("skills");
        reads.Finish("skills", "offline");
        reads.Start("skills");

        // When
        var retry = reads.ToRetry();

        // Then
        Assert.Empty(retry);
    }

    [Fact]
    public void Given_a_read_in_flight_When_the_same_read_starts_Then_it_is_refused()
    {
        // Given
        var reads = new AgentPageReads();
        reads.Start("skills");

        // When
        var started = reads.Start("skills");

        // Then
        Assert.False(started);
    }

    [Fact]
    public void Given_a_failed_read_When_it_succeeds_on_the_retry_Then_the_failure_is_cleared()
    {
        // Given
        var reads = new AgentPageReads();
        reads.Start("skills");
        reads.Finish("skills", "offline");
        reads.Start("skills");

        // When
        reads.Finish("skills", null);

        // Then
        Assert.Empty(reads.Failed);
        Assert.Empty(reads.ToRetry());
    }

    [Fact]
    public void Given_a_read_that_never_ran_When_the_machine_is_back_Then_it_is_not_among_the_failed_but_may_start()
    {
        // Given
        var reads = new AgentPageReads();

        // When
        var started = reads.Start("settings");

        // Then
        Assert.True(started);
        Assert.Empty(reads.ToRetry());
    }

    [Fact]
    public void Given_a_read_that_finished_When_it_starts_again_Then_it_is_allowed()
    {
        // Given
        var reads = new AgentPageReads();
        reads.Start("skills");
        reads.Finish("skills", null);

        // When
        var started = reads.Start("skills");

        // Then
        Assert.True(started);
    }
}
