using System.Text.Json.Nodes;
using Mercury.Core.Chat;

namespace Mercury.Tests;

public class ChatSessionDetachedPollTests
{
    private const string Listed = """{"processes":[{"session_id":"proc_a","command":"sleep 600","status":"running","uptime_seconds":3,"output_tail":"started"}]}""";

    [Fact]
    public async Task Given_a_process_list_in_flight_When_the_chat_detaches_before_it_answers_Then_the_poll_does_not_restart()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["session.resume"] = _ => FakeRpc.Snapshot();
        rpc.Answers["session.transcript"] = _ => FakeRpc.Page(null, "go");
        rpc.Answers["process.list"] = _ => JsonNode.Parse(Listed);
        var gate = rpc.Gates["process.list"] = new TaskCompletionSource();
        var session = new ChatSession(rpc, "default", "s1", true) { ProcessPollInterval = TimeSpan.FromMilliseconds(30) };
        await session.OpenAsync();

        // When
        await session.DetachAsync();
        gate.SetResult();
        await Task.Delay(300);

        // Then
        Assert.Equal(1, rpc.Calls.Count(c => c.Method == "process.list"));
    }

    [Fact]
    public async Task Given_a_chat_detached_and_attached_again_When_a_process_runs_Then_the_poll_runs()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["session.resume"] = _ => FakeRpc.Snapshot();
        rpc.Answers["session.transcript"] = _ => FakeRpc.Page(null, "go");
        rpc.Answers["process.list"] = _ => JsonNode.Parse(Listed);
        var session = new ChatSession(rpc, "default", "s1", true) { ProcessPollInterval = TimeSpan.FromMilliseconds(30) };
        await session.OpenAsync();
        await session.DetachAsync();
        session.Rebind(rpc);
        await session.OpenAsync();
        var before = rpc.Calls.Count(c => c.Method == "process.list");

        // When
        await Task.Delay(300);

        // Then
        Assert.True(rpc.Calls.Count(c => c.Method == "process.list") > before + 1);
    }
}
