using Mercury.Core.Chat;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

public class ChatSessionOpenRetryTests
{
    // The fake answers on the calling thread, which would finish the open before OpenAsync stores its task; a gate
    // parks the open the way a real round trip does.
    private static async Task OpenAsync(FakeRpc rpc, ChatSession session)
    {
        var gate = rpc.Gates["session.transcript"] = new TaskCompletionSource();
        var open = session.OpenAsync();
        gate.SetResult();
        await open;
    }

    [Fact]
    public async Task Given_a_transcript_that_loaded_but_a_resume_that_failed_When_opened_again_Then_each_message_shows_once()
    {
        // Given
        var rpc = new FakeRpc();
        var resumes = 0;
        rpc.Answers["session.resume"] = _ => ++resumes == 1 ? throw new GatewayRpcException("session.resume", -32000, "busy") : FakeRpc.Snapshot();
        rpc.Answers["session.transcript"] = _ => FakeRpc.Page(null, "q1", "a1");
        var session = new ChatSession(rpc, "default", "s1", true);
        await OpenAsync(rpc, session);

        // When
        await OpenAsync(rpc, session);

        // Then
        Assert.Equal(["q1", "a1"], session.Messages.Select(m => m.PlainText));
        Assert.Equal("s1", session.RuntimeId);
    }

    [Fact]
    public async Task Given_a_resume_that_failed_once_When_opened_again_Then_the_chat_is_ready_and_the_error_is_gone()
    {
        // Given
        var rpc = new FakeRpc();
        var resumes = 0;
        rpc.Answers["session.resume"] = _ => ++resumes == 1 ? throw new GatewayRpcException("session.resume", -32000, "busy") : FakeRpc.Snapshot();
        rpc.Answers["session.transcript"] = _ => FakeRpc.Page(null, "q1", "a1");
        var session = new ChatSession(rpc, "default", "s1", true);
        await OpenAsync(rpc, session);
        Assert.StartsWith("Couldn't attach", session.Error);

        // When
        await OpenAsync(rpc, session);

        // Then
        Assert.Equal(ChatLoadState.Ready, session.State);
        Assert.Null(session.Error);
    }

    [Fact]
    public async Task Given_a_transcript_and_a_resume_that_both_failed_When_opened_again_Then_the_skeleton_shows_while_it_loads()
    {
        // Given
        var rpc = new FakeRpc();
        int resumes = 0, reads = 0;
        rpc.Answers["session.resume"] = _ => ++resumes == 1 ? throw new GatewayRpcException("session.resume", -32000, "busy") : FakeRpc.Snapshot();
        rpc.Answers["session.transcript"] = _ => ++reads == 1 ? throw new GatewayRpcException("session.transcript", -32000, "busy") : FakeRpc.Page(null, "q1", "a1");
        var session = new ChatSession(rpc, "default", "s1", true);
        await OpenAsync(rpc, session);
        Assert.Equal(ChatLoadState.Failed, session.State);

        // When
        var gate = rpc.Gates["session.transcript"] = new TaskCompletionSource();
        var open = session.OpenAsync();

        // Then
        Assert.Equal(ChatLoadState.Loading, session.State);
        gate.SetResult();
        await open;
        Assert.Equal(["q1", "a1"], session.Messages.Select(m => m.PlainText));
    }
}
