using System.Text.Json.Nodes;
using Mercury.Core.CommandCenter;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

public class SessionSearchTests
{
    private sealed class Rest(JsonNode? body) : IRestClient
    {
        public readonly List<(string Path, string? Home)> Calls = [];

        public Task<RestResponse> GetAsync(string path, string? profileHome, string? etag = null, CancellationToken ct = default)
        {
            Calls.Add((path, profileHome));
            return Task.FromResult(new RestResponse(body, null, false));
        }

        public Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? b, string? profileHome, CancellationToken ct = default) => throw new NotSupportedException();
        public void Dispose() { }
    }

    private static JsonNode Answer() => JsonNode.Parse("""
        {"results":[
          {"session_id":"s2","lineage_root":"s1","profile":"work","title":"Trip plan","snippet":"book the >>>flight<<< to Rome","source":"matrix","role":"user","last_active":1700000100.5,"archived":false},
          {"session_id":"s9","snippet":"no title >>>flight<<<","session_started":1700000000,"archived":true},
          {"snippet":"no id"}
        ]}
        """)!;

    [Fact]
    public async Task Given_a_query_and_an_agent_When_searching_Then_it_gets_the_sessions_search_route_with_the_query_limit_and_profile()
    {
        // Given
        var rest = new Rest(Answer());
        var search = new SessionSearch(rest, "local");

        // When
        await search.SearchAsync("work", "/h/work", "flight & rome", 10, default);

        // Then
        var call = Assert.Single(rest.Calls);
        Assert.Equal("/api/sessions/search?q=flight%20%26%20rome&limit=10&profile=work&exclude_sources=acp,kanban,oneshot,subagent,tool", call.Path);
        Assert.Equal("/h/work", call.Home);
    }

    [Fact]
    public async Task Given_the_gateways_answer_When_parsing_Then_each_hit_has_its_chat_title_snippet_source_and_time_and_rows_without_an_id_are_skipped()
    {
        // Given
        var search = new SessionSearch(new Rest(Answer()), "remote1");

        // When
        var hits = await search.SearchAsync("default", null, "flight", 10, default);

        // Then
        Assert.Equal(2, hits.Count);
        Assert.Equal(new Mercury.Core.Tabs.SessionRef("work", "s2", "remote1"), hits[0].Ref);
        Assert.Equal("Trip plan", hits[0].DisplayTitle);
        Assert.Equal("matrix", hits[0].Source);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1700000100500), hits[0].LastActive);
        Assert.Equal("default", hits[1].Profile);
        Assert.True(hits[1].Archived);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1700000000), hits[1].LastActive);
    }

    [Fact]
    public void Given_a_snippet_with_match_markers_When_splitting_Then_the_matched_words_are_flagged_and_the_markers_are_gone()
    {
        // Given
        var snippet = "book the >>>flight<<< to >>>Rome<<<";

        // When
        var parts = SearchHit.Parts(snippet);

        // Then
        Assert.Equal([("book the ", false), ("flight", true), (" to ", false), ("Rome", true)], parts.Select(p => (p.Text, p.Match)));
    }

    [Fact]
    public void Given_an_untitled_chat_When_naming_its_hit_Then_the_snippet_without_markers_stands_in()
    {
        // Given
        var hit = new SearchHit("local", "default", "s9", null, ">>>flight<<< to Rome", null, null, DateTimeOffset.UnixEpoch, false);

        // When / Then
        Assert.Equal("flight to Rome", hit.DisplayTitle);
    }

    [Fact]
    public void Given_an_unclosed_marker_When_splitting_Then_the_stray_markers_do_not_leak_into_the_text()
    {
        // Given / When
        var parts = SearchHit.Parts("a >>>b");

        // Then
        Assert.Equal("a b", string.Concat(parts.Select(p => p.Text)));
    }
}
