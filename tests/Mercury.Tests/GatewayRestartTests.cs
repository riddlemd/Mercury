using System.Text.Json.Nodes;
using Mercury.Core.Gateway;
using Mercury.Core.Gateway.Health;

namespace Mercury.Tests;

public class GatewayFactsReaderTests
{
    private sealed class ScriptedRest : IRestClient
    {
        public List<(string Method, string Path)> Calls { get; } = [];
        public Func<string, JsonNode?> Answer { get; set; } = _ => null;

        public Task<RestResponse> GetAsync(string path, string? profileHome, string? etag = null, CancellationToken ct = default)
        {
            Calls.Add(("GET", path));
            return Task.FromResult(new RestResponse(Answer(path), null, false));
        }

        public Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, string? profileHome, CancellationToken ct = default)
        {
            Calls.Add((method.Method, path));
            return Task.FromResult<JsonNode?>(null);
        }

        public void Dispose() { }
    }

    private const string Idle = """{"gateway_busy":false,"active_agents":0}""";

    private static string Plan(string defaultServices) =>
        $$"""{"profiles":[{"profile":"default","pid":1,"services":{{defaultServices}}},{"profile":"other","pid":null,"services":[]}]}""";

    private static GatewayFactsReader Reader(ScriptedRest rest) => new(rest, () => null);

    [Fact]
    public async Task Given_a_default_profile_with_an_installed_service_When_read_Then_it_has_that_supervisor()
    {
        // Given
        var rest = new ScriptedRest
        {
            Answer = path => path == "/api/status" ? JsonNode.Parse(Idle) : JsonNode.Parse(Plan("""[{"kind":"launchd","system":false}]""")),
        };
        // When
        var facts = await Reader(rest).ReadAsync();
        // Then
        Assert.Equal(GatewaySupervision.Installed, facts.Supervision);
        Assert.Equal("launchd", facts.ServiceKind);
    }

    [Fact]
    public async Task Given_a_default_profile_with_no_service_When_read_Then_it_has_no_supervisor()
    {
        // Given
        var rest = new ScriptedRest
        {
            Answer = path => path == "/api/status" ? JsonNode.Parse(Idle) : JsonNode.Parse(Plan("[]")),
        };
        // When
        var facts = await Reader(rest).ReadAsync();
        // Then
        Assert.Equal(GatewaySupervision.None, facts.Supervision);
        Assert.Null(facts.ServiceKind);
    }

    [Fact]
    public async Task Given_a_machine_without_the_plan_route_When_read_Then_the_supervisor_is_unknown_and_busy_still_reads()
    {
        // Given
        var rest = new ScriptedRest
        {
            Answer = path => path == "/api/status"
                ? JsonNode.Parse("""{"gateway_busy":true,"active_agents":2}""")
                : throw new GatewayRpcException("GET " + path, 404, "Not Found"),
        };
        // When
        var facts = await Reader(rest).ReadAsync();
        // Then
        Assert.Equal(GatewaySupervision.Unknown, facts.Supervision);
        Assert.True(facts.Busy);
        Assert.Equal(2, facts.ActiveAgents);
    }

    [Fact]
    public async Task Given_a_plan_without_the_default_profile_When_read_Then_the_supervisor_is_unknown()
    {
        // Given
        var rest = new ScriptedRest
        {
            Answer = path => path == "/api/status" ? JsonNode.Parse(Idle) : JsonNode.Parse("""{"profiles":[{"profile":"other","services":[{"kind":"systemd"}]}]}"""),
        };
        // When
        var facts = await Reader(rest).ReadAsync();
        // Then
        Assert.Equal(GatewaySupervision.Unknown, facts.Supervision);
    }

    [Fact]
    public async Task Given_an_answer_that_is_not_a_plan_When_read_Then_the_supervisor_is_unknown()
    {
        // Given
        var rest = new ScriptedRest { Answer = path => path == "/api/status" ? JsonNode.Parse(Idle) : JsonNode.Parse("""{"nothing":1}""") };
        // When
        var facts = await Reader(rest).ReadAsync();
        // Then
        Assert.Equal(GatewaySupervision.Unknown, facts.Supervision);
    }

    [Fact]
    public async Task Given_an_idle_status_When_read_Then_the_gateway_is_not_busy()
    {
        // Given
        var rest = new ScriptedRest { Answer = path => path == "/api/status" ? JsonNode.Parse(Idle) : JsonNode.Parse(Plan("[]")) };
        // When
        var facts = await Reader(rest).ReadAsync();
        // Then
        Assert.False(facts.Busy);
        Assert.Equal(0, facts.ActiveAgents);
    }

    [Fact]
    public async Task Given_a_status_without_counts_When_read_Then_nothing_is_running()
    {
        // Given
        var rest = new ScriptedRest { Answer = path => path == "/api/status" ? JsonNode.Parse("""{"version":"1.0.8"}""") : JsonNode.Parse(Plan("[]")) };
        // When
        var facts = await Reader(rest).ReadAsync();
        // Then
        Assert.False(facts.Busy);
        Assert.Equal(0, facts.ActiveAgents);
    }

    [Fact]
    public async Task Given_a_machine_When_read_Then_only_GET_requests_are_sent()
    {
        // Given
        var rest = new ScriptedRest { Answer = path => path == "/api/status" ? JsonNode.Parse(Idle) : JsonNode.Parse(Plan("[]")) };
        // When
        await Reader(rest).ReadAsync();
        // Then
        Assert.All(rest.Calls, c => Assert.Equal("GET", c.Method));
        Assert.Contains(rest.Calls, c => c.Path == "/api/status");
        Assert.Contains(rest.Calls, c => c.Path == "/api/gateway/migrate/plan");
    }

    [Fact]
    public async Task Given_the_status_cannot_be_read_When_read_Then_the_failure_reaches_the_caller()
    {
        // Given
        var rest = new ScriptedRest { Answer = path => throw new GatewayRpcException("GET " + path, 500, "boom") };
        // When / Then
        await Assert.ThrowsAsync<GatewayRpcException>(() => Reader(rest).ReadAsync());
    }
}

public class SafeGatewayRestartTests
{
    private sealed class Machine
    {
        public Queue<GatewayFacts> Reads { get; } = new();
        public GatewayFacts Last { get; set; } = new();
        public int Restarts { get; private set; }
        public int Delays { get; private set; }
        public List<string> Said { get; } = [];

        public SafeGatewayRestart Restart() => new(
            _ => Task.FromResult(Reads.Count > 0 ? Last = Reads.Dequeue() : Last),
            _ => { Restarts++; return Task.CompletedTask; },
            (_, _) => { Delays++; return Task.CompletedTask; })
        { MaxPolls = 3, Progress = Said.Add };
    }

    [Fact]
    public async Task Given_a_service_and_an_idle_gateway_When_restarted_Then_it_restarts_at_once()
    {
        // Given
        var machine = new Machine { Last = new GatewayFacts { Supervision = GatewaySupervision.Installed } };
        // When
        var outcome = await machine.Restart().RunAsync();
        // Then
        Assert.Equal(RestartOutcome.Restarted, outcome);
        Assert.Equal(1, machine.Restarts);
        Assert.Equal(0, machine.Delays);
    }

    [Fact]
    public async Task Given_no_service_When_restarted_Then_nothing_restarts()
    {
        // Given
        var machine = new Machine { Last = new GatewayFacts { Supervision = GatewaySupervision.None } };
        // When
        var outcome = await machine.Restart().RunAsync();
        // Then
        Assert.Equal(RestartOutcome.NoService, outcome);
        Assert.Equal(0, machine.Restarts);
    }

    [Fact]
    public async Task Given_an_unreadable_supervisor_When_restarted_Then_nothing_restarts()
    {
        // Given
        var machine = new Machine { Last = new GatewayFacts { Supervision = GatewaySupervision.Unknown } };
        // When
        var outcome = await machine.Restart().RunAsync();
        // Then
        Assert.Equal(RestartOutcome.ServiceUnknown, outcome);
        Assert.Equal(0, machine.Restarts);
    }

    [Fact]
    public async Task Given_a_running_turn_that_ends_When_restarted_Then_it_waits_and_restarts_after_it_ended()
    {
        // Given
        var machine = new Machine();
        machine.Reads.Enqueue(new GatewayFacts { Busy = true, ActiveAgents = 1 });
        machine.Reads.Enqueue(new GatewayFacts { Busy = true, ActiveAgents = 1 });
        machine.Reads.Enqueue(new GatewayFacts());
        // When
        var outcome = await machine.Restart().RunAsync();
        // Then
        Assert.Equal(RestartOutcome.Restarted, outcome);
        Assert.Equal(2, machine.Delays);
        Assert.Equal(1, machine.Restarts);
    }

    [Fact]
    public async Task Given_a_gateway_that_stays_busy_When_restarted_Then_it_gives_up_without_restarting()
    {
        // Given
        var machine = new Machine { Last = new GatewayFacts { Busy = true, ActiveAgents = 2 } };
        // When
        var outcome = await machine.Restart().RunAsync();
        // Then
        Assert.Equal(RestartOutcome.StillBusy, outcome);
        Assert.Equal(0, machine.Restarts);
        Assert.Equal(3, machine.Delays);
    }

    [Fact]
    public async Task Given_a_service_that_goes_away_while_waiting_When_restarted_Then_nothing_restarts()
    {
        // Given
        var machine = new Machine();
        machine.Reads.Enqueue(new GatewayFacts { Busy = true });
        machine.Reads.Enqueue(new GatewayFacts { Supervision = GatewaySupervision.None });
        // When
        var outcome = await machine.Restart().RunAsync();
        // Then
        Assert.Equal(RestartOutcome.NoService, outcome);
        Assert.Equal(0, machine.Restarts);
    }

    [Fact]
    public async Task Given_a_busy_gateway_When_waiting_Then_the_progress_says_how_many_chats_run()
    {
        // Given
        var machine = new Machine();
        machine.Reads.Enqueue(new GatewayFacts { Busy = true, ActiveAgents = 2 });
        machine.Reads.Enqueue(new GatewayFacts { Busy = true, ActiveAgents = 1 });
        machine.Reads.Enqueue(new GatewayFacts());
        // When
        await machine.Restart().RunAsync();
        // Then
        Assert.Equal(["Waiting for 2 running chats to finish…", "Waiting for 1 running chat to finish…"], machine.Said);
    }

    [Fact]
    public async Task Given_a_busy_gateway_that_counts_no_agents_When_waiting_Then_the_progress_still_names_a_chat()
    {
        // Given
        var machine = new Machine();
        machine.Reads.Enqueue(new GatewayFacts { Busy = true, ActiveAgents = 0 });
        machine.Reads.Enqueue(new GatewayFacts());
        // When
        await machine.Restart().RunAsync();
        // Then
        Assert.Equal(["Waiting for 1 running chat to finish…"], machine.Said);
    }

    [Fact]
    public async Task Given_a_busy_gateway_When_the_wait_is_cancelled_Then_the_cancel_reaches_the_caller_and_nothing_restarts()
    {
        // Given
        using var cts = new CancellationTokenSource();
        var restarts = 0;
        var restart = new SafeGatewayRestart(
            _ => Task.FromResult(new GatewayFacts { Busy = true }),
            _ => { restarts++; return Task.CompletedTask; },
            (_, _) => { cts.Cancel(); cts.Token.ThrowIfCancellationRequested(); return Task.CompletedTask; });
        // When / Then
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => restart.RunAsync(cts.Token));
        Assert.Equal(0, restarts);
    }
}
