using Mercury.Core.Chat;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

public class ChatSessionStaleSubscriptionTests
{
    private static FakeRpc Gateway(string subscription)
    {
        var rpc = new FakeRpc();
        rpc.Answers["session.resume"] = _ =>
        {
            var snapshot = FakeRpc.Snapshot();
            snapshot["subscription_id"] = subscription;
            return snapshot;
        };
        rpc.Answers["session.transcript"] = _ => FakeRpc.Page(null, "q1", "a1");
        return rpc;
    }

    [Fact]
    public async Task Given_a_chat_attached_over_a_connection_When_it_rebinds_and_resumes_Then_the_first_subscription_is_detached()
    {
        // Given
        var first = Gateway("sub-1");
        var second = Gateway("sub-2");
        var session = new ChatSession(first, "default", "s1", true);
        await session.OpenAsync();

        // When
        Assert.True(session.Rebind(second));
        await session.OpenAsync();

        // Then
        var detach = first.Last("session.detach");
        Assert.Equal(("s1", "sub-1"), (detach["session_id"]!.GetValue<string>(), detach["subscription_id"]!.GetValue<string>()));
        Assert.Equal("sub-2", session.SubscriptionId);
    }

    [Fact]
    public async Task Given_a_rebind_When_the_resume_returns_the_same_subscription_Then_nothing_is_detached()
    {
        // Given
        var first = Gateway("sub-1");
        var second = Gateway("sub-1");
        var session = new ChatSession(first, "default", "s1", true);
        await session.OpenAsync();

        // When
        session.Rebind(second);
        await session.OpenAsync();

        // Then
        Assert.DoesNotContain(first.Calls, c => c.Method == "session.detach");
        Assert.DoesNotContain(second.Calls, c => c.Method == "session.detach");
    }

    [Fact]
    public async Task Given_a_rebind_When_the_old_connection_is_gone_Then_the_chat_still_attaches()
    {
        // Given
        var first = Gateway("sub-1");
        var second = Gateway("sub-2");
        var session = new ChatSession(first, "default", "s1", true);
        await session.OpenAsync();
        first.Failures["session.detach"] = new GatewayConnectException("closed");

        // When
        session.Rebind(second);
        await session.OpenAsync();

        // Then
        Assert.Equal(("sub-2", ChatLoadState.Ready), (session.SubscriptionId, session.State));
        await session.SubscriptionDrop!;
    }
}
