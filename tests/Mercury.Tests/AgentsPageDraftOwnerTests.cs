using Mercury.Core.Agents;

namespace Mercury.Tests;

/// <summary>The unsaved draft belongs to one agent: a late answer for an agent the page has left must not touch the agent now shown.</summary>
public class AgentsPageDraftOwnerTests
{
    private static AgentsPageState PageOn(string agent, string saved)
    {
        var page = new AgentsPageState();
        page.Go(AgentsView.Of("local", agent));
        page.Loaded(saved, AgentsView.Of("local", agent));
        return page;
    }

    [Fact]
    public void Given_a_save_in_flight_for_agent_a_When_the_page_moved_to_agent_b_and_the_save_answers_Then_b_keeps_its_own_text()
    {
        // Given
        var page = PageOn("a", "a-old");
        page.Edit("a-new");
        var revision = page.Revision;
        page.Discard();
        page.Go(AgentsView.Of("local", "b"));
        page.Loaded("b-text", AgentsView.Of("local", "b"));

        // When
        page.Saved("a-new", revision, AgentsView.Of("local", "a"));

        // Then
        Assert.Equal("b-text", page.Text);
        Assert.False(page.Dirty);
    }

    [Fact]
    public void Given_a_save_in_flight_for_agent_a_When_the_page_is_still_on_agent_a_and_the_save_answers_Then_the_text_is_saved()
    {
        // Given
        var page = PageOn("a", "a-old");
        page.Edit("a-new");

        // When
        page.Saved("a-new", page.Revision, AgentsView.Of("local", "a"));

        // Then
        Assert.Equal("a-new", page.Text);
        Assert.False(page.Dirty);
    }

    [Fact]
    public void Given_the_same_agent_name_on_another_machine_When_its_save_answers_Then_it_is_ignored()
    {
        // Given
        var page = PageOn("a", "a-old");
        page.Edit("a-draft");

        // When
        page.Saved("other", page.Revision, AgentsView.Of("remote", "a"));

        // Then
        Assert.Equal("a-draft", page.Text);
        Assert.True(page.Dirty);
    }

    [Fact]
    public void Given_a_read_in_flight_for_agent_a_When_the_page_moved_to_agent_b_and_the_read_answers_Then_b_keeps_its_own_text()
    {
        // Given
        var page = PageOn("b", "b-text");

        // When
        page.Loaded("a-text", AgentsView.Of("local", "a"));

        // Then
        Assert.Equal("b-text", page.Text);
    }

    [Fact]
    public void Given_the_page_is_on_the_directory_When_a_read_answers_for_an_agent_Then_its_text_is_taken()
    {
        // Given
        var page = new AgentsPageState();

        // When
        page.Loaded("a-text", AgentsView.Of("local", "a"));

        // Then
        Assert.Equal("a-text", page.Text);
    }

    [Fact]
    public void Given_the_page_is_on_agent_b_When_a_read_answers_without_an_owner_Then_its_text_is_taken()
    {
        // Given
        var page = PageOn("b", "b-text");

        // When
        page.Loaded("fresh");

        // Then
        Assert.Equal("fresh", page.Text);
    }
}
