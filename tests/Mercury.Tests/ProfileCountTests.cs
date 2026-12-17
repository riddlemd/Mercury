using System.Collections.Immutable;
using Mercury.Core.Sessions;

namespace Mercury.Tests;

public class ProfileCountTests
{
    private static ProfileSessions State(int rows, bool truncated, int? total, bool loaded = true) => new(
        new ProfileInfo("default", "/h/default", "Hermes", "red", true, false),
        [.. Enumerable.Range(0, rows).Select(i => new SessionRow("default", $"s{i}", $"t{i}", null, "local", DateTimeOffset.UnixEpoch, 2, false, false))],
        ImmutableDictionary<string, SessionStatus>.Empty, 20, truncated, total, loaded, null);

    [Fact]
    public void Given_a_complete_list_and_a_total_that_counts_hidden_chats_When_counted_Then_the_list_counts_itself()
    {
        // Given / When / Then
        Assert.Equal(0, State(rows: 0, truncated: false, total: 16).Count);
        Assert.Equal(3, State(rows: 3, truncated: false, total: 19).Count);
    }

    [Fact]
    public void Given_a_paged_list_When_counted_Then_the_gateways_total_stands_in()
    {
        // Given / When / Then
        Assert.Equal(57, State(rows: 20, truncated: true, total: 57).Count);
    }

    [Fact]
    public void Given_a_list_not_loaded_yet_When_counted_Then_the_total_is_shown_meanwhile()
    {
        // Given / When / Then
        Assert.Equal(16, State(rows: 0, truncated: false, total: 16, loaded: false).Count);
    }
}
