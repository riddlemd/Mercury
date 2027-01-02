using System.Text.Json.Nodes;
using Mercury.Core.Gateway;
using Mercury.Core.Sessions;

namespace Mercury.Tests;

public class SubagentRosterTests
{
    private static JsonNode Roster(string json) => JsonNode.Parse(json)!;

    private const string TwoChats = """
        {"sessions":[
          {"session_id":"s1","subagents":2,"background":0,"tasks":[
            {"subagent_id":"sa-1","goal":"Review the diff","status":"running","started_at":1798850000.5},
            {"subagent_id":"sa-2","goal":"Write the tests","status":"queued","started_at":null}]},
          {"session_id":"s2","subagents":0,"background":1,"tasks":[]}]}
        """;

    [Fact]
    public async Task Given_agents_with_live_work_When_the_roster_is_read_Then_each_agent_is_asked_once_and_its_chats_carry_the_work()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["subagent.roster"] = p => p["profile"]?.ToString() == "work" ? Roster(TwoChats) : Roster("""{"sessions":[]}""");
        var roster = new SubagentRoster();

        // When
        await roster.RefreshAsync(rpc, ["default", "work"]);

        // Then
        Assert.Equal(2, rpc.Calls.Count(c => c.Method == "subagent.roster"));
        Assert.False(rpc.Calls.First(c => c.Method == "subagent.roster").Params.ContainsKey("profile"));
        Assert.Empty(roster.For("default"));
        var s1 = roster.For("work")["s1"];
        Assert.Equal((2, 0, 2), (s1.Subagents, s1.Background, s1.Count));
        Assert.Equal(["Review the diff", "Write the tests"], s1.Tasks.Select(t => t.Goal));
        Assert.Null(s1.Tasks[1].StartedAt);
        Assert.Equal(1, roster.For("work")["s2"].Background);
        Assert.True(roster.Any);
    }

    [Fact]
    public void Given_live_work_When_its_tooltip_is_read_Then_it_counts_each_kind_and_lists_the_goals()
    {
        // Given
        var work = SubagentRoster.Parse(Roster("""
            {"sessions":[{"session_id":"s1","subagents":2,"background":1,"tasks":[
              {"subagent_id":"a","goal":"Review the diff","status":"running"},
              {"subagent_id":"b","goal":"Write the tests","status":"queued"}]}]}
            """))["s1"];

        // When
        var tooltip = work.Tooltip;

        // Then
        Assert.Equal("2 subagents working, 1 background process\n• Review the diff\n• Write the tests (queued)", tooltip);
    }

    [Fact]
    public async Task Given_the_same_answer_twice_When_the_roster_is_read_again_Then_nothing_changes_and_the_agents_object_stays()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["subagent.roster"] = _ => Roster(TwoChats);
        var roster = new SubagentRoster();
        await roster.RefreshAsync(rpc, ["work"]);
        var before = roster.For("work");
        var changes = 0;
        roster.Changed += () => changes++;

        // When
        await roster.RefreshAsync(rpc, ["work"]);

        // Then
        Assert.Equal(0, changes);
        Assert.Same(before, roster.For("work"));
    }

    [Fact]
    public async Task Given_a_chat_whose_work_finished_When_the_roster_is_read_again_Then_its_badge_goes()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["subagent.roster"] = _ => Roster(TwoChats);
        var roster = new SubagentRoster();
        await roster.RefreshAsync(rpc, ["work"]);
        var changes = 0;
        roster.Changed += () => changes++;

        // When
        rpc.Answers["subagent.roster"] = _ => Roster("""{"sessions":[{"session_id":"s1","subagents":0,"background":0,"tasks":[]}]}""");
        await roster.RefreshAsync(rpc, ["work"]);

        // Then
        Assert.Equal(1, changes);
        Assert.Empty(roster.For("work"));
        Assert.False(roster.Any);
    }

    [Fact]
    public async Task Given_an_older_gateway_When_the_roster_is_read_Then_there_are_no_badges_and_it_is_not_asked_again_until_a_new_connection()
    {
        // Given
        var old = new FakeRpc();
        old.Failures["subagent.roster"] = new GatewayRpcException("subagent.roster", -32601, "unknown_method");
        var roster = new SubagentRoster();

        // When
        await roster.RefreshAsync(old, ["default", "work"]);
        await roster.RefreshAsync(old, ["default", "work"]);
        var fresh = new FakeRpc();
        fresh.Answers["subagent.roster"] = _ => Roster(TwoChats);
        await roster.RefreshAsync(fresh, ["work"]);

        // Then
        Assert.Single(old.Calls, c => c.Method == "subagent.roster");
        Assert.True(roster.For("work").ContainsKey("s1"));
    }

    [Fact]
    public async Task Given_a_read_that_fails_for_one_agent_When_the_roster_is_read_Then_that_agent_keeps_its_last_answer()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["subagent.roster"] = _ => Roster(TwoChats);
        var roster = new SubagentRoster();
        await roster.RefreshAsync(rpc, ["work"]);

        // When
        rpc.Failures["subagent.roster"] = new GatewayRpcException("subagent.roster", null, "request_timeout");
        await roster.RefreshAsync(rpc, ["work"]);

        // Then
        Assert.Equal(2, roster.For("work").Count);
    }
}
