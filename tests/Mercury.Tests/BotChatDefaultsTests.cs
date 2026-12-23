using System.Text.Json.Nodes;
using Mercury.Core.Gateway;
using Mercury.Core.Sessions;

namespace Mercury.Tests;

public class BotChatDefaultsTests
{
    private static JsonObject Obj(string json) => (JsonObject)JsonNode.Parse(json)!;

    private static ProfileInfo Agent(string name, bool bot = true, string? chatId = null) =>
        new(name, $"/h/{name}", name, "red", false, false)
        {
            IsBot = bot,
            BotChat = chatId is null ? null : new BotChatInfo(chatId, chatId, null, DateTimeOffset.UnixEpoch, 0),
        };

    // A gateway whose registry has no Bot Chat and that takes a create.
    private static FakeRpc EmptyGateway()
    {
        var rpc = new FakeRpc();
        rpc.Answers["session.list"] = _ => Obj("""{"sessions":[]}""");
        var n = 0;
        rpc.Answers["session.create"] = _ => Obj($$"""{"session_id":"run-{{++n}}","stored_session_id":"made-{{n}}"}""");
        return rpc;
    }

    private static int Count(FakeRpc rpc, string method) => rpc.Calls.Count(c => c.Method == method);

    private static (BotChatDefaults Defaults, List<(string Machine, string Event)> Log) Make()
    {
        var log = new List<(string, string)>();
        return (new BotChatDefaults((machine, evt) => { lock (log) log.Add((machine, evt)); }), log);
    }

    [Fact]
    public async Task Given_a_bot_with_no_bot_chat_When_the_roster_is_read_Then_one_is_created_and_logged()
    {
        // Given
        var rpc = EmptyGateway();
        var (defaults, log) = Make();

        // When
        await defaults.EnsureAsync("local", "Tower", [Agent("coder")], new BotChatClient(rpc), default);

        // Then
        Assert.Equal(1, Count(rpc, "session.create"));
        Assert.Equal([("Tower", "bot-chat coder Created")], log);
    }

    [Fact]
    public async Task Given_a_bot_whose_roster_row_already_names_a_bot_chat_When_the_roster_is_read_Then_the_gateway_is_not_called()
    {
        // Given
        var rpc = EmptyGateway();
        var (defaults, log) = Make();

        // When
        await defaults.EnsureAsync("local", "Tower", [Agent("coder", chatId: "root")], new BotChatClient(rpc), default);

        // Then
        Assert.Empty(rpc.Calls);
        Assert.Empty(log);
    }

    [Fact]
    public async Task Given_a_roster_without_the_chat_but_a_title_lookup_that_finds_it_When_read_Then_nothing_is_created_and_it_is_logged_as_existing()
    {
        // Given
        var rpc = EmptyGateway();
        rpc.Answers["session.list"] = _ => Obj("""{"sessions":[{"id":"root","resolved_id":"tip","title":"Bot Chat","root_title":"Bot Chat"}]}""");
        var (defaults, log) = Make();

        // When
        await defaults.EnsureAsync("local", "Tower", [Agent("coder")], new BotChatClient(rpc), default);

        // Then
        Assert.Equal(0, Count(rpc, "session.create"));
        Assert.Equal([("Tower", "bot-chat coder Exists")], log);
    }

    [Fact]
    public async Task Given_a_roster_read_twice_When_the_agent_still_shows_no_chat_Then_it_is_created_only_once()
    {
        // Given
        var rpc = EmptyGateway();
        var (defaults, _) = Make();
        var client = new BotChatClient(rpc);

        // When
        await defaults.EnsureAsync("local", "Tower", [Agent("coder")], client, default);
        await defaults.EnsureAsync("local", "Tower", [Agent("coder")], client, default);

        // Then
        Assert.Equal(1, Count(rpc, "session.create"));
        Assert.Equal(1, Count(rpc, "session.list"));
    }

    [Fact]
    public async Task Given_two_reads_of_the_roster_at_once_When_they_overlap_Then_the_chat_is_created_once()
    {
        // Given
        var rpc = EmptyGateway();
        var gate = new TaskCompletionSource();
        rpc.Gates["session.list"] = gate;
        var (defaults, log) = Make();
        var client = new BotChatClient(rpc);

        // When
        var first = defaults.EnsureAsync("local", "Tower", [Agent("coder")], client, default);
        var second = defaults.EnsureAsync("local", "Tower", [Agent("coder")], client, default);
        gate.SetResult();
        await Task.WhenAll(first, second);

        // Then
        Assert.Equal(1, Count(rpc, "session.create"));
        Assert.Single(log);
    }

    [Fact]
    public async Task Given_a_failed_create_When_the_roster_is_read_again_Then_it_is_not_retried_this_run()
    {
        // Given
        var rpc = EmptyGateway();
        rpc.Failures["session.create"] = new GatewayRpcException("session.create", 5000, "boom");
        var (defaults, log) = Make();
        var client = new BotChatClient(rpc);

        // When
        await defaults.EnsureAsync("local", "Tower", [Agent("coder")], client, default);
        await defaults.EnsureAsync("local", "Tower", [Agent("coder")], client, default);

        // Then
        Assert.Equal(1, Count(rpc, "session.create"));
        Assert.Single(log);
    }

    [Fact]
    public async Task Given_a_create_the_gateway_refuses_When_the_roster_is_read_Then_the_failure_and_its_reason_are_logged_and_nothing_throws()
    {
        // Given
        var rpc = EmptyGateway();
        rpc.Failures["session.create"] = new GatewayRpcException("session.create", 5000, "disk full");
        var (defaults, log) = Make();

        // When
        await defaults.EnsureAsync("local", "Tower", [Agent("coder")], new BotChatClient(rpc), default);

        // Then
        var line = Assert.Single(log);
        Assert.Equal("Tower", line.Machine);
        Assert.StartsWith("bot-chat coder Failed ", line.Event);
        Assert.Contains("disk full", line.Event);
    }

    [Fact]
    public async Task Given_a_registry_lookup_that_fails_When_the_roster_is_read_Then_nothing_is_created()
    {
        // Given
        var rpc = EmptyGateway();
        rpc.Failures["session.list"] = new GatewayRpcException("session.list", 5000, "unavailable");
        var (defaults, log) = Make();

        // When
        await defaults.EnsureAsync("local", "Tower", [Agent("coder")], new BotChatClient(rpc), default);

        // Then
        Assert.Equal(0, Count(rpc, "session.create"));
        Assert.StartsWith("bot-chat coder Failed ", Assert.Single(log).Event);
    }

    [Fact]
    public async Task Given_one_agent_failing_When_the_others_follow_Then_they_are_still_created()
    {
        // Given
        var rpc = EmptyGateway();
        rpc.Answers["session.list"] = p => p["profile"]?.GetValue<string>() == "bad" ? throw new GatewayRpcException("session.list", 5000, "nope") : Obj("""{"sessions":[]}""");
        var (defaults, log) = Make();

        // When
        await defaults.EnsureAsync("local", "Tower", [Agent("bad"), Agent("good")], new BotChatClient(rpc), default);

        // Then
        Assert.Equal(1, Count(rpc, "session.create"));
        Assert.Contains(("Tower", "bot-chat good Created"), log);
    }

    [Fact]
    public async Task Given_an_agent_the_roster_does_not_treat_as_a_bot_When_the_roster_is_read_Then_it_gets_no_chat()
    {
        // Given
        var rpc = EmptyGateway();
        var (defaults, log) = Make();

        // When
        await defaults.EnsureAsync("local", "Tower", [Agent("plain", bot: false)], new BotChatClient(rpc), default);

        // Then
        Assert.Empty(rpc.Calls);
        Assert.Empty(log);
    }

    [Fact]
    public async Task Given_an_agent_created_after_the_first_read_When_the_roster_is_read_again_Then_only_the_new_agent_is_created()
    {
        // Given
        var rpc = EmptyGateway();
        var (defaults, log) = Make();
        var client = new BotChatClient(rpc);
        await defaults.EnsureAsync("local", "Tower", [Agent("old")], client, default);

        // When
        await defaults.EnsureAsync("local", "Tower", [Agent("old"), Agent("fresh")], client, default);

        // Then
        Assert.Equal(["bot-chat old Created", "bot-chat fresh Created"], log.Select(l => l.Event));
        Assert.Equal(2, Count(rpc, "session.create"));
    }

    [Fact]
    public async Task Given_the_same_agent_name_on_two_machines_When_each_roster_is_read_Then_each_machine_creates_its_own()
    {
        // Given
        var one = EmptyGateway();
        var two = EmptyGateway();
        var (defaults, log) = Make();

        // When
        await defaults.EnsureAsync("local", "Tower", [Agent("coder")], new BotChatClient(one), default);
        await defaults.EnsureAsync("lab", "Studio", [Agent("coder")], new BotChatClient(two, "lab"), default);

        // Then
        Assert.Equal((1, 1), (Count(one, "session.create"), Count(two, "session.create")));
        Assert.Equal(["Tower", "Studio"], log.Select(l => l.Machine));
    }

    [Fact]
    public async Task Given_a_request_that_times_out_When_the_roster_is_read_Then_it_is_logged_as_failed_and_nothing_throws()
    {
        // Given
        var rpc = EmptyGateway();
        rpc.Failures["session.list"] = new TaskCanceledException();
        var (defaults, log) = Make();

        // When
        await defaults.EnsureAsync("local", "Tower", [Agent("coder")], new BotChatClient(rpc), default);

        // Then
        Assert.Equal([("Tower", "bot-chat coder Failed the machine didn't answer in time")], log);
    }

    [Fact]
    public async Task Given_mercury_is_closing_When_a_read_is_cancelled_Then_the_cancel_is_not_swallowed_or_logged()
    {
        // Given
        var rpc = EmptyGateway();
        var (defaults, log) = Make();
        using var closing = new CancellationTokenSource();
        rpc.Answers["session.list"] = _ => { closing.Cancel(); throw new OperationCanceledException(closing.Token); };

        // When
        var run = defaults.EnsureAsync("local", "Tower", [Agent("coder")], new BotChatClient(rpc), closing.Token);

        // Then
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.Empty(log);
    }

    [Fact]
    public async Task Given_a_refusal_with_a_multi_line_reason_When_logged_Then_the_line_stays_on_one_line()
    {
        // Given
        var rpc = EmptyGateway();
        rpc.Failures["session.create"] = new GatewayRpcException("session.create", 5000, "first\nsecond");
        var (defaults, log) = Make();

        // When
        await defaults.EnsureAsync("local", "Tower", [Agent("coder")], new BotChatClient(rpc), default);

        // Then
        Assert.DoesNotContain('\n', Assert.Single(log).Event);
    }

    [Fact]
    public async Task Given_a_bot_without_a_chat_When_it_is_created_Then_no_prompt_is_sent_to_it()
    {
        // Given
        var rpc = EmptyGateway();
        var (defaults, _) = Make();

        // When
        await defaults.EnsureAsync("local", "Tower", [Agent("coder")], new BotChatClient(rpc), default);

        // Then
        Assert.All(rpc.Calls, c => Assert.Contains(c.Method, new[] { "session.list", "session.create", "session.title", "session.info" }));
    }
}
