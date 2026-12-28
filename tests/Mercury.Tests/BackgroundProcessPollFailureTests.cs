using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

public class BackgroundProcessPollFailureTests
{
    private const string Listed = """{"processes":[{"session_id":"proc_a38aa0808bba","command":"sleep 600","status":"running","uptime_seconds":3,"output_tail":"started"}]}""";
    private const string Done = """{"processes":[{"session_id":"proc_a38aa0808bba","command":"sleep 600","status":"exited","exit_code":0,"uptime_seconds":9,"output_tail":"bye"}]}""";

    private static async Task<(FakeRpc Rpc, ChatSession Session)> OpenWithRunningProcessAsync()
    {
        var rpc = new FakeRpc();
        rpc.Answers["session.resume"] = _ => FakeRpc.Snapshot();
        rpc.Answers["session.transcript"] = _ => FakeRpc.Page(null, "go");
        rpc.Answers["process.list"] = _ => JsonNode.Parse(Listed);
        var session = new ChatSession(rpc, "default", "s1", true) { ProcessPollInterval = TimeSpan.FromMilliseconds(30) };
        await session.OpenAsync();
        await WaitAsync(() => session.BackgroundProcesses.Count > 0);
        return (rpc, session);
    }

    private static async Task WaitAsync(Func<bool> done)
    {
        for (var i = 0; i < 100 && !done(); i++) await Task.Delay(20);
    }

    private static int Lists(FakeRpc rpc) => rpc.Calls.Count(c => c.Method == "process.list");

    [Fact]
    public async Task Given_a_polled_running_process_When_one_list_times_out_Then_polling_goes_on_and_the_row_updates()
    {
        // Given
        var (rpc, session) = await OpenWithRunningProcessAsync();
        rpc.Failures["process.list"] = new GatewayRpcException("process.list", null, "request_timeout");
        var before = Lists(rpc);
        await WaitAsync(() => Lists(rpc) > before);

        // When
        await session.RefreshProcessesAsync();
        rpc.Failures.Remove("process.list");
        rpc.Answers["process.list"] = _ => JsonNode.Parse(Done);
        await WaitAsync(() => session.BackgroundProcesses.Any(p => p.State == BackgroundProcessState.Exited));

        // Then
        Assert.Equal(BackgroundProcessState.Exited, Assert.Single(session.BackgroundProcesses).State);
    }

    [Fact]
    public async Task Given_a_polled_running_process_When_the_connection_drops_once_Then_polling_goes_on_and_the_row_updates()
    {
        // Given
        var (rpc, session) = await OpenWithRunningProcessAsync();
        rpc.Failures["process.list"] = new GatewayDisconnectedException("dropped");
        var before = Lists(rpc);
        await WaitAsync(() => Lists(rpc) > before);

        // When
        await session.RefreshProcessesAsync();
        rpc.Failures.Remove("process.list");
        rpc.Answers["process.list"] = _ => JsonNode.Parse(Done);
        await WaitAsync(() => session.BackgroundProcesses.Any(p => p.State == BackgroundProcessState.Exited));

        // Then
        Assert.Equal(BackgroundProcessState.Exited, Assert.Single(session.BackgroundProcesses).State);
    }

    [Fact]
    public async Task Given_a_polled_running_process_When_the_gateway_refuses_the_list_Then_polling_stops()
    {
        // Given
        var (rpc, _) = await OpenWithRunningProcessAsync();

        // When
        rpc.Failures["process.list"] = new GatewayRpcException("process.list", -32000, "session_not_found");
        var before = Lists(rpc);
        await WaitAsync(() => Lists(rpc) > before);
        await Task.Delay(100);
        var settled = Lists(rpc);
        await Task.Delay(200);

        // Then
        Assert.Equal(settled, Lists(rpc));
    }
}
