using Mercury.Core.Chat;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

public class LoadOlderDropTests
{
    private static async Task<(FakeRpc Rpc, ChatSession Session)> OpenAsync()
    {
        var rpc = new FakeRpc();
        rpc.Answers["session.resume"] = _ => FakeRpc.Snapshot();
        rpc.Answers["session.transcript"] = p => p["cursor"] is null ? FakeRpc.Page("c1", "q2", "a2") : FakeRpc.Page(null, "q1", "a1");
        var session = new ChatSession(rpc, "default", "s1", true);
        var gate = rpc.Gates["session.transcript"] = new TaskCompletionSource();
        var open = session.OpenAsync();
        gate.SetResult();
        await open;
        rpc.Gates.Remove("session.transcript");
        return (rpc, session);
    }

    [Fact]
    public async Task Given_the_channel_is_closed_When_older_messages_are_asked_for_Then_it_returns_nothing_and_says_why()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        rpc.Failures["session.transcript"] = new GatewayConnectException("Not connected");

        // When
        var added = await session.LoadOlderAsync();

        // Then
        Assert.Equal(0, added);
        Assert.Equal("Not connected", session.Error);
        Assert.False(session.LoadingOlder);
    }

    [Fact]
    public async Task Given_the_connection_dropped_When_older_messages_are_asked_for_Then_it_returns_nothing_and_says_why()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        rpc.Failures["session.transcript"] = new GatewayDisconnectedException("Dropped");

        // When
        var added = await session.LoadOlderAsync();

        // Then
        Assert.Equal(0, added);
        Assert.Equal("Dropped", session.Error);
        Assert.False(session.LoadingOlder);
    }

    [Fact]
    public async Task Given_a_failed_older_page_When_asked_again_after_the_channel_returns_Then_the_older_page_shows()
    {
        // Given
        var (rpc, session) = await OpenAsync();
        rpc.Failures["session.transcript"] = new GatewayConnectException("Not connected");
        await session.LoadOlderAsync();
        rpc.Failures.Remove("session.transcript");

        // When
        var added = await session.LoadOlderAsync();

        // Then
        Assert.Equal(2, added);
        Assert.Equal(["q1", "a1", "q2", "a2"], session.Messages.Select(m => m.PlainText));
    }
}
