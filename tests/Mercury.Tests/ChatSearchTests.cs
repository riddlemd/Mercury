using System.Collections.Immutable;
using Mercury.Core.Sessions;

namespace Mercury.Tests;

public class ChatSearchTests
{
    private static ProfileSessions Agent(string name, string label, params string[] titles) =>
        new(new ProfileInfo(name, "/h/" + name, label, "red", false, false),
            [.. titles.Select((t, i) => new SessionRow(name, $"{name}-{i}", t, null, "local", DateTimeOffset.UnixEpoch, 2, false, false))],
            ImmutableDictionary<string, SessionStatus>.Empty, 50, false, titles.Length, true, null);

    private static IReadOnlyList<string> Shown(string machine, string query, params ProfileSessions[] agents) =>
        [.. ChatSearch.AgentsShown(machine, agents, _ => null, query).Select(a => a.Profile.Name)];

    [Fact]
    public void Given_a_query_naming_an_agent_When_searched_Then_only_that_agent_shows_with_all_its_chats()
    {
        // Given
        var khost = Agent("khost-win", "kHost", "Fix the installer", "Lyrics sync");
        var mercury = Agent("mercury", "Mercury", "Title bar");

        // When
        var shown = Shown("Wojtek", "khost", khost, mercury);

        // Then
        Assert.Equal(["khost-win"], shown);
        Assert.Equal("", ChatSearch.RowQuery(khost.Profile, "khost"));
    }

    [Fact]
    public void Given_a_query_matching_the_shown_name_only_When_searched_Then_the_agent_matches()
    {
        // Given / When / Then
        Assert.True(ChatSearch.AgentMatches(Agent("default", "Wojtek's Hermes").Profile, "wojtek"));
    }

    [Fact]
    public void Given_a_query_matching_one_chat_When_searched_Then_its_agent_shows_filtered_and_the_rest_hide()
    {
        // Given
        var khost = Agent("khost-win", "kHost", "Fix the installer", "Lyrics sync");
        var mercury = Agent("mercury", "Mercury", "Title bar");

        // When
        var shown = Shown("Wojtek", "lyrics", khost, mercury);

        // Then
        Assert.Equal(["khost-win"], shown);
        Assert.Equal("lyrics", ChatSearch.RowQuery(khost.Profile, "lyrics"));
        Assert.Single(khost.Rows, r => ChatSearch.RowMatches(r, "lyrics"));
    }

    [Fact]
    public void Given_nothing_matches_When_searched_Then_the_machine_shows_no_agents()
    {
        // Given / When / Then
        Assert.Empty(Shown("Wojtek", "zzz", Agent("mercury", "Mercury", "Title bar")));
    }

    [Fact]
    public void Given_a_query_naming_the_machine_When_searched_Then_all_its_agents_show()
    {
        // Given / When / Then
        Assert.Equal(["khost-win", "mercury"], Shown("Wojtek", "wojt", Agent("khost-win", "kHost"), Agent("mercury", "Mercury")));
    }

    [Fact]
    public void Given_no_query_When_listed_Then_every_agent_shows_unfiltered()
    {
        // Given / When / Then
        Assert.Equal(["a", "b"], Shown("Wojtek", "", Agent("a", "A"), Agent("b", "B")));
        Assert.False(ChatSearch.AgentMatches(Agent("a", "A").Profile, ""));
    }
}
