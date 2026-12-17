using System.Text.Json.Nodes;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

public class PromptHistoryTests
{
    private static async Task<ChatSession> OpenAsync(params string[] rows)
    {
        var rpc = new FakeRpc();
        rpc.Answers["session.resume"] = _ => FakeRpc.Snapshot();
        rpc.Answers["session.transcript"] = _ => FakeRpc.Page(null, rows);
        rpc.Answers["prompt.submit"] = _ => new JsonObject { ["admission_id"] = Guid.NewGuid().ToString(), ["status"] = "started" };
        var session = new ChatSession(rpc, "default", "s1", true);
        await session.OpenAsync();
        return session;
    }

    [Fact]
    public async Task Given_a_chat_with_replies_When_history_is_asked_Then_only_the_persons_messages_come_back_oldest_first()
    {
        // Given (Page alternates user, assistant)
        var session = await OpenAsync("first", "reply one", "second", "reply two");

        // When
        var history = session.PromptHistory();

        // Then
        Assert.Equal(["first", "second"], history);
    }

    [Fact]
    public async Task Given_a_message_sent_in_this_session_When_history_is_asked_Then_it_is_the_newest()
    {
        // Given
        var session = await OpenAsync("first", "reply");
        session.HandleEvent(new GatewayEvent("message.complete", "s1", JsonNode.Parse("""{"text":"","status":"complete"}"""), new JsonObject { ["seq"] = 20 }));

        // When
        await session.SendAsync("  just sent  ");

        // Then
        Assert.Equal(["first", "just sent"], session.PromptHistory());
    }

    [Fact]
    public async Task Given_stored_messages_with_surrounding_space_or_none_at_all_When_history_is_asked_Then_text_is_trimmed_and_blanks_dropped()
    {
        // Given
        var session = await OpenAsync("  padded  \n", "reply", "   ", "reply");

        // When
        var history = session.PromptHistory();

        // Then
        Assert.Equal(["padded"], history);
    }

    [Fact]
    public async Task Given_the_same_message_twice_in_a_row_When_history_is_asked_Then_it_is_kept_once_but_a_later_repeat_stays()
    {
        // Given
        var session = await OpenAsync("go", "ok", "go", "ok", "other", "ok", "go", "ok");

        // When
        var history = session.PromptHistory();

        // Then
        Assert.Equal(["go", "other", "go"], history);
    }

    [Fact]
    public async Task Given_a_send_the_gateway_refused_When_history_is_asked_Then_it_is_left_out()
    {
        // Given
        var rpc = new FakeRpc();
        rpc.Answers["session.resume"] = _ => FakeRpc.Snapshot();
        rpc.Answers["session.transcript"] = _ => FakeRpc.Page(null, "kept", "reply");
        rpc.Answers["prompt.submit"] = _ => new JsonObject { ["status"] = "terminal", ["outcome"] = "rejected" };
        var session = new ChatSession(rpc, "default", "s1", true);
        await session.OpenAsync();
        session.HandleEvent(new GatewayEvent("message.complete", "s1", JsonNode.Parse("""{"text":"","status":"complete"}"""), new JsonObject { ["seq"] = 20 }));

        // When
        await session.SendAsync("refused one");

        // Then
        Assert.Equal(["kept"], session.PromptHistory());
    }
}
