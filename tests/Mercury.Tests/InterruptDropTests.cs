using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

public class InterruptDropTests
{
    private static async Task<(FakeRpc Rpc, ChatSession Session)> OpenAsync()
    {
        var rpc = new FakeRpc();
        rpc.Answers["session.resume"] = _ => FakeRpc.Snapshot(generation: 3);
        rpc.Answers["session.transcript"] = _ => new JsonObject
        {
            ["rows"] = new JsonArray
            {
                new JsonObject { ["role"] = "user", ["text"] = "first", ["row_id"] = 11 },
                new JsonObject { ["role"] = "assistant", ["text"] = "answer one", ["row_id"] = 12 },
            },
        };
        var session = new ChatSession(rpc, "default", "s1", true);
        await session.OpenAsync();
        return (rpc, session);
    }

    [Fact]
    public async Task Given_the_connection_dropped_When_stop_is_pressed_Then_the_error_says_it_could_not_stop_and_nothing_throws()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        rpc.Failures["session.interrupt"] = new GatewayDisconnectedException("Connection lost");

        // When
        await session.InterruptAsync();

        // Then
        Assert.Equal("Couldn't stop: Connection lost", session.Error);
    }

    [Fact]
    public async Task Given_the_channel_is_closed_When_stop_is_pressed_Then_the_error_says_it_could_not_stop_and_nothing_throws()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        rpc.Failures["session.interrupt"] = new GatewayConnectException("Not connected");

        // When
        await session.InterruptAsync();

        // Then
        Assert.Equal("Couldn't stop: Not connected", session.Error);
    }

    [Fact]
    public async Task Given_the_gateway_refuses_the_stop_When_stop_is_pressed_Then_the_error_says_it_could_not_stop()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        rpc.Failures["session.interrupt"] = new GatewayRpcException("session.interrupt", -32000, "stale_generation");

        // When
        await session.InterruptAsync();

        // Then
        Assert.Equal("Couldn't stop: session.interrupt: stale_generation", session.Error);
    }

    [Fact]
    public async Task Given_the_connection_dropped_When_the_stop_command_runs_Then_it_still_reports_stop_and_nothing_throws()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        rpc.Failures["session.interrupt"] = new GatewayDisconnectedException("Connection lost");

        // When
        var outcome = await session.RunCommandAsync("/stop");

        // Then
        Assert.Equal(CommandOutcome.Stop, outcome);
        Assert.Equal("Couldn't stop: Connection lost", session.Error);
    }

    [Fact]
    public async Task Given_a_running_turn_and_a_dropped_connection_When_the_prompt_is_edited_Then_the_edit_fails_with_the_reason_and_nothing_throws()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        session.HandleEvent(new GatewayEvent("message.start", "s1", JsonNode.Parse("""{"turn_id":"t9"}""")));
        rpc.Failures["session.interrupt"] = new GatewayDisconnectedException("Connection lost");
        rpc.Failures["session.mutate"] = new GatewayDisconnectedException("Connection lost");

        // When
        var problem = await session.RewindAsync(session.Messages.Single(m => m.Role == ChatRole.User), "first, better");

        // Then
        Assert.Equal("Edit failed: Connection lost", problem);
        Assert.DoesNotContain(rpc.Calls, c => c.Method == "prompt.submit");
    }

    [Fact]
    public async Task Given_a_running_turn_and_a_closed_channel_When_a_reply_is_retried_Then_the_retry_fails_with_the_reason_and_nothing_throws()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        session.HandleEvent(new GatewayEvent("message.start", "s1", JsonNode.Parse("""{"turn_id":"t9"}""")));
        rpc.Failures["session.interrupt"] = new GatewayConnectException("Not connected");
        rpc.Failures["session.mutate"] = new GatewayConnectException("Not connected");

        // When
        var problem = await session.RetryAsync(session.Messages.First(m => m.Role == ChatRole.Assistant));

        // Then
        Assert.Equal("Regenerate failed: Not connected", problem);
    }
}
