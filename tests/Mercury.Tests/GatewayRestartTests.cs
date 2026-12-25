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

    [Theory]
    [InlineData("""{"gateway_running":true,"gateway_pid":4321}""", 4321)]
    [InlineData("""{"gateway_running":true,"gateway_pid":null}""", null)]
    [InlineData("""{"gateway_running":true}""", null)]
    [InlineData("""{"gateway_running":true,"gateway_pid":"x"}""", null)]
    public void Given_a_status_answer_When_parsed_Then_the_gateway_pid_is_the_number_it_gave_or_unknown(string status, int? pid)
    {
        // Given / When
        var facts = GatewayFactsReader.Parse(JsonNode.Parse(status), null);
        // Then
        Assert.Equal(pid, facts.GatewayPid);
    }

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
            // Only the waits before the restart count; the wait for the new gateway has its own tests.
            (_, _) => { if (Restarts == 0) Delays++; return Task.CompletedTask; })
        { MaxPolls = 3, MaxBackPolls = 3, Progress = Said.Add };
    }

    private static GatewayFacts Up(int? pid) => new() { GatewayPid = pid };

    private static SafeGatewayRestart Scripted(Func<int, GatewayFacts?> afterRestart, out Func<int> reads, Action<string>? said = null)
    {
        var restarted = false;
        var n = 0;
        reads = () => n;
        return new SafeGatewayRestart(
            _ =>
            {
                if (!restarted) return Task.FromResult(Up(10));
                n++;
                return afterRestart(n) is { } facts ? Task.FromResult(facts) : throw new HttpRequestException("no answer");
            },
            _ => { restarted = true; return Task.CompletedTask; },
            (_, _) => Task.CompletedTask) { MaxBackPolls = 4, Progress = said };
    }

    [Fact]
    public async Task Given_a_new_pid_answers_after_the_restart_When_restarted_Then_it_is_restarted()
    {
        // Given
        var restart = Scripted(n => n == 1 ? Up(10) : Up(11), out var reads);
        // When
        var outcome = await restart.RunAsync();
        // Then
        Assert.Equal(RestartOutcome.Restarted, outcome);
        Assert.Equal(2, reads());
    }

    [Fact]
    public async Task Given_the_same_pid_the_whole_wait_When_restarted_Then_no_new_gateway_came_back()
    {
        // Given
        var restart = Scripted(_ => Up(10), out var reads);
        // When
        var outcome = await restart.RunAsync();
        // Then
        Assert.Equal(RestartOutcome.NotBack, outcome);
        Assert.Equal(4, reads());
    }

    [Fact]
    public async Task Given_reads_that_fail_and_then_a_new_pid_When_restarted_Then_it_keeps_waiting_and_is_restarted()
    {
        // Given
        var restart = Scripted(n => n <= 2 ? null : Up(11), out _);
        // When
        var outcome = await restart.RunAsync();
        // Then
        Assert.Equal(RestartOutcome.Restarted, outcome);
    }

    [Fact]
    public async Task Given_reads_that_never_answer_When_restarted_Then_no_new_gateway_came_back()
    {
        // Given
        var restart = Scripted(_ => null, out _);
        // When
        var outcome = await restart.RunAsync();
        // Then
        Assert.Equal(RestartOutcome.NotBack, outcome);
    }

    [Fact]
    public async Task Given_a_gateway_reported_stopped_and_then_running_with_the_old_pid_When_restarted_Then_it_is_not_back()
    {
        // Given
        var restart = Scripted(n => n == 1 ? new GatewayFacts { Running = false } : Up(10), out _);
        // When
        var outcome = await restart.RunAsync();
        // Then
        Assert.Equal(RestartOutcome.NotBack, outcome);
    }

    [Fact]
    public async Task Given_a_stopped_gateway_between_answers_with_no_new_pid_When_restarted_Then_the_stopped_look_does_not_count_and_the_next_running_one_does()
    {
        // Given
        var restart = Scripted(n => n == 1 ? Up(10) : n == 2 ? new GatewayFacts { Running = false } : Up(null), out var reads);
        // When
        var outcome = await restart.RunAsync();
        // Then
        Assert.Equal(RestartOutcome.Restarted, outcome);
        Assert.Equal(3, reads());
    }

    [Fact]
    public async Task Given_a_failed_read_between_answers_with_no_new_pid_When_restarted_Then_the_failed_look_does_not_count_and_the_next_running_one_does()
    {
        // Given
        var restart = Scripted(n => n == 1 ? Up(10) : n == 2 ? null : Up(null), out var reads);
        // When
        var outcome = await restart.RunAsync();
        // Then
        Assert.Equal(RestartOutcome.Restarted, outcome);
        Assert.Equal(3, reads());
    }

    [Fact]
    public async Task Given_no_pid_on_record_and_an_answer_at_once_When_restarted_Then_the_first_look_is_not_enough_but_the_second_is()
    {
        // Given
        var restarted = false;
        var looks = 0;
        var restart = new SafeGatewayRestart(
            _ => { if (restarted) looks++; return Task.FromResult(Up(null)); },
            _ => { restarted = true; return Task.CompletedTask; },
            (_, _) => Task.CompletedTask) { MaxBackPolls = 4 };
        // When
        var outcome = await restart.RunAsync();
        // Then
        Assert.Equal(RestartOutcome.Restarted, outcome);
        Assert.Equal(2, looks);
    }

    [Fact]
    public async Task Given_a_restart_wait_When_it_runs_Then_the_progress_says_it_waits_for_the_gateway_to_come_back()
    {
        // Given
        var said = new List<string>();
        var restart = Scripted(n => Up(11), out _, said.Add);
        // When
        await restart.RunAsync();
        // Then
        Assert.Equal(["Waiting for the gateway to come back…"], said);
    }

    [Fact]
    public async Task Given_a_restart_wait_that_is_cancelled_When_it_runs_Then_the_cancel_reaches_the_caller()
    {
        // Given
        using var cts = new CancellationTokenSource();
        var restarted = false;
        var restart = new SafeGatewayRestart(
            _ => restarted ? throw new OperationCanceledException(cts.Token) : Task.FromResult(Up(10)),
            _ => { restarted = true; return Task.CompletedTask; },
            (_, _) => { cts.Cancel(); return Task.CompletedTask; });
        // When / Then
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => restart.RunAsync(cts.Token));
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
        Assert.Equal(["Waiting for 2 running chats to finish…", "Waiting for 1 running chat to finish…"], machine.Said.Take(2));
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
        Assert.Equal(["Waiting for 1 running chat to finish…"], machine.Said.Take(1));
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
