using System.Text.Json.Nodes;
using Mercury.Core.Chat;

namespace Mercury.Tests;

/// <summary>Bubble ids stay unique: rows a compaction rewrote share one timestamp, and a duplicate key froze the window.</summary>
public class MessageIdTests
{
    // Two turns whose tool rows have no row id and the same stored time, as a compacted chat holds them.
    private static JsonArray SameMillisecond() => new()
    {
        new JsonObject { ["role"] = "user", ["text"] = "one", ["row_id"] = 1, ["timestamp"] = 1797528175.5260007 },
        new JsonObject { ["role"] = "tool", ["name"] = "terminal", ["tool_call_id"] = "c1", ["timestamp"] = 1797528175.5260017 },
        new JsonObject { ["role"] = "user", ["text"] = "two", ["row_id"] = 2, ["timestamp"] = 1797528175.5260027 },
        new JsonObject { ["role"] = "tool", ["name"] = "terminal", ["tool_call_id"] = "c2", ["timestamp"] = 1797528175.5260036 },
    };

    [Fact]
    public void Given_turns_stored_in_the_same_millisecond_When_built_Then_every_bubble_has_its_own_id()
    {
        // Given / When
        var messages = TranscriptBuilder.Build(SameMillisecond());

        // Then
        Assert.Equal(4, messages.Count);
        Assert.Equal(messages.Count, messages.Select(m => m.Id).Distinct().Count());
    }

    [Fact]
    public void Given_ids_already_shown_When_more_arrive_Then_a_clash_is_renamed_and_the_rest_kept()
    {
        // Given
        var shown = new List<ChatMessage> { new() { Id = "at5", Role = ChatRole.Assistant }, new() { Id = "at5~2", Role = ChatRole.Assistant } };
        var incoming = new List<ChatMessage> { new() { Id = "at5", Role = ChatRole.Assistant }, new() { Id = "u9", Role = ChatRole.User } };

        // When
        TranscriptBuilder.MakeIdsUnique(incoming, shown);

        // Then
        Assert.Equal(["at5~3", "u9"], incoming.Select(m => m.Id));
    }

    [Fact]
    public async Task Given_an_older_page_repeating_a_shown_id_When_loaded_Then_the_list_still_holds_each_id_once()
    {
        // Given: the newest page and the page before it share a bubble id
        var rpc = new FakeRpc();
        rpc.Answers["session.resume"] = _ => FakeRpc.Snapshot();
        rpc.Answers["session.transcript"] = p => p["cursor"] is null
            ? new JsonObject { ["rows"] = new JsonArray { SameMillisecond()[2]!.DeepClone(), SameMillisecond()[3]!.DeepClone() }, ["next_cursor"] = "c1" }
            : new JsonObject { ["rows"] = new JsonArray { new JsonObject { ["role"] = "user", ["text"] = "zero", ["row_id"] = 0 }, SameMillisecond()[1]!.DeepClone(), new JsonObject { ["role"] = "assistant", ["text"] = "done", ["timestamp"] = 1797528175.5260017 }, SameMillisecond()[0]!.DeepClone(), SameMillisecond()[1]!.DeepClone() } };
        var session = new ChatSession(rpc, "default", "s1", true);
        await session.OpenAsync();

        // When
        var added = await session.LoadOlderAsync();

        // Then
        Assert.True(added > 0);
        Assert.Equal(session.Messages.Count, session.Messages.Select(m => m.Id).Distinct().Count());
    }
}
