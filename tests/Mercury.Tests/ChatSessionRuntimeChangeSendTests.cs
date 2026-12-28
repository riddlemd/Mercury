using System.Text.Json.Nodes;
using Mercury.Core.Chat;

namespace Mercury.Tests;

public class ChatSessionRuntimeChangeSendTests
{
    private static FakeRpc Gateway(string runtime)
    {
        var rpc = new FakeRpc();
        rpc.Answers["session.create"] = _ => Snapshot(runtime);
        rpc.Answers["session.resume"] = _ => Snapshot(runtime);
        rpc.Answers["session.transcript"] = _ => new JsonObject { ["rows"] = new JsonArray() };
        rpc.Answers["prompt.submit"] = _ => new JsonObject { ["status"] = "queued", ["admission_id"] = "a1" };
        return rpc;
    }

    private static JsonObject Snapshot(string runtime)
    {
        var snapshot = FakeRpc.Snapshot(runtime);
        snapshot["stored_session_id"] = "stored-1";
        return snapshot;
    }

    [Fact]
    public async Task Given_a_new_chat_that_re_attached_under_a_new_runtime_id_When_it_sends_Then_the_prompt_goes_to_that_runtime()
    {
        // Given
        var first = Gateway("run-1");
        var second = Gateway("run-2");
        var session = new ChatSession(first, "default", null, true);
        await session.SendAsync("one");
        Assert.True(session.Rebind(second));
        await session.OpenAsync();

        // When
        await session.SendAsync("two");

        // Then
        Assert.Equal("run-2", second.Last("prompt.submit")["session_id"]!.GetValue<string>());
        Assert.Null(session.Messages.Single(m => m.PlainText == "two").Error);
    }

    [Fact]
    public async Task Given_a_new_chat_that_re_attached_to_a_different_stored_chat_When_it_sends_Then_nothing_is_submitted()
    {
        // Given
        var first = Gateway("run-1");
        var second = Gateway("run-2");
        second.Answers["session.resume"] = _ =>
        {
            var snapshot = FakeRpc.Snapshot("run-2");
            snapshot["stored_session_id"] = "someone-elses";
            return snapshot;
        };
        var session = new ChatSession(first, "default", null, true);
        await session.SendAsync("one");
        session.Rebind(second);
        await session.OpenAsync();

        // When
        await session.SendAsync("two");

        // Then
        Assert.DoesNotContain(second.Calls, c => c.Method == "prompt.submit");
        Assert.Equal(ChatSession.NoOwnSession, session.Messages.Single(m => m.PlainText == "two").Error);
    }
}
