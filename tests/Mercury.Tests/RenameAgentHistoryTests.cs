using Mercury.Core.Tabs;

namespace Mercury.Tests;

public class RenameAgentHistoryTests
{
    [Fact]
    public void Given_a_closed_tab_of_an_agent_When_the_agent_is_renamed_and_the_tab_reopened_Then_it_has_the_new_name()
    {
        // Given
        var tabs = new TabStore();
        var tab = tabs.OpenSession(new SessionRef("coder", "c1", "box"), "Chat");
        tabs.Close(tab.Id);

        // When
        tabs.RenameAgent("box", "coder", "builder");
        var reopened = tabs.ReopenClosed();

        // Then
        Assert.Equal(("builder", new SessionRef("builder", "c1", "box")), (reopened!.Profile, reopened.Session));
    }

    [Fact]
    public void Given_a_closed_tab_of_a_same_named_agent_elsewhere_When_an_agent_is_renamed_Then_that_tab_keeps_its_name()
    {
        // Given
        var tabs = new TabStore();
        var tab = tabs.OpenSession(new SessionRef("coder", "c1", "other"), "Chat");
        tabs.Close(tab.Id);

        // When
        tabs.RenameAgent("box", "coder", "builder");
        var reopened = tabs.ReopenClosed();

        // Then
        Assert.Equal(("coder", new SessionRef("coder", "c1", "other")), (reopened!.Profile, reopened.Session));
    }

    [Fact]
    public void Given_two_closed_tabs_When_one_is_renamed_Then_the_reopen_order_is_kept()
    {
        // Given
        var tabs = new TabStore();
        var first = tabs.OpenSession(new SessionRef("coder", "c1", "box"), "One");
        var second = tabs.OpenSession(new SessionRef("writer", "w1", "box"), "Two");
        tabs.Close(first.Id);
        tabs.Close(second.Id);

        // When
        tabs.RenameAgent("box", "coder", "builder");
        var newest = tabs.ReopenClosed();
        var older = tabs.ReopenClosed();

        // Then
        Assert.Equal(["w1", "c1"], new[] { newest!.Session!.SessionId, older!.Session!.SessionId });
        Assert.Equal("builder", older.Profile);
    }

    [Fact]
    public void Given_only_a_closed_tab_of_the_agent_When_renamed_Then_the_change_is_announced_and_no_open_tab_is_listed()
    {
        // Given
        var tabs = new TabStore();
        var tab = tabs.OpenSession(new SessionRef("coder", "c1", "box"), "Chat");
        tabs.Close(tab.Id);
        var changes = 0;
        tabs.Changed += () => changes++;

        // When
        var changed = tabs.RenameAgent("box", "coder", "builder");

        // Then
        Assert.Empty(changed);
        Assert.Equal(1, changes);
    }
}
