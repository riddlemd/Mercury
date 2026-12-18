using System.Text.Json.Nodes;
using Mercury.Core.Agents;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

public class AgentCreationTests
{
    private sealed class Rest : IRestClient
    {
        public readonly List<(string Method, string Path, JsonNode? Body)> Calls = [];
        public Func<HttpMethod, string, CancellationToken, Task<JsonNode?>> Answer = (_, _, _) => Task.FromResult<JsonNode?>(new JsonObject { ["path"] = "/h/x", ["soul_set"] = true });

        public Task<RestResponse> GetAsync(string path, string? profileHome, string? etag = null, CancellationToken ct = default) =>
            Task.FromResult(new RestResponse(new JsonObject(), null, false));

        public Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, string? profileHome, CancellationToken ct = default)
        {
            Calls.Add((method.Method, path, body?.DeepClone()));
            return Answer(method, path, ct);
        }

        public void Dispose() { }
    }

    private sealed class NoRpc : IGatewayRpc
    {
        public Task<JsonNode?> RequestAsync(string method, JsonObject? parameters = null, TimeSpan? timeout = null, CancellationToken ct = default) => Task.FromResult<JsonNode?>(null);
    }

    private static (AgentsClient Client, Rest Http) Make() { var rest = new Rest(); return (new AgentsClient(rest, new NoRpc(), local: false), rest); }

    private static AgentCreation Clone(string? source = "default", string? soul = null) => new("remote", "Gpubox", "coder", source, "Main agent", soul);

    [Fact]
    public void Given_a_clone_and_a_blank_create_When_made_Then_the_first_step_is_creating_and_the_detail_says_what_the_machine_does()
    {
        // Given / When
        var clone = Clone("default");
        var blank = Clone(null);

        // Then
        Assert.Equal("Creating profile…", clone.Step);
        Assert.Contains("Copying settings, skills and instructions from Main agent", clone.Detail);
        Assert.Contains("starter skills", blank.Detail);
        Assert.Equal(CreationState.Running, clone.State);
    }

    [Fact]
    public void Given_a_clone_without_a_label_When_made_Then_the_detail_names_the_source_by_id()
    {
        // Given / When
        var c = new AgentCreation("remote", "Gpubox", "coder", "writer", null, null);

        // Then
        Assert.Contains("from writer", c.Detail);
    }

    [Fact]
    public async Task Given_a_create_When_it_runs_Then_the_request_goes_first_then_the_refresh_and_it_ends_done()
    {
        // Given
        var (client, rest) = Make();
        var order = new List<string>();
        var c = Clone("default", "Be brief.");
        var (refreshStep, refreshDetail) = ("", "");

        // When
        await c.RunAsync(client, () => { order.Add($"refresh after {rest.Calls.Count} calls"); (refreshStep, refreshDetail) = (c.Step, c.Detail); return Task.CompletedTask; });

        // Then
        Assert.Equal(["refresh after 1 calls"], order);
        Assert.Equal("Refreshing agents…", refreshStep);
        Assert.Contains("Copying settings", refreshDetail);
        Assert.Equal(CreationState.Done, c.State);
        var body = rest.Calls[0].Body!;
        Assert.Equal(("POST", "/api/profiles"), (rest.Calls[0].Method, rest.Calls[0].Path));
        Assert.Equal(("coder", "default", "Be brief."), (body["name"]!.GetValue<string>(), body["clone_from"]!.GetValue<string>(), body["soul"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Given_an_older_gateway_that_ignores_the_soul_When_created_Then_saving_instructions_is_a_step_of_its_own()
    {
        // Given
        var (client, rest) = Make();
        rest.Answer = (_, _, _) => Task.FromResult<JsonNode?>(new JsonObject { ["path"] = "/h/x" });
        var c = Clone("default", "Be brief.");
        var steps = new List<string>();
        c.Changed += () => steps.Add(c.Step);

        // When
        await c.RunAsync(client, () => Task.CompletedTask);

        // Then
        Assert.Contains("Saving instructions…", steps);
        Assert.True(steps.IndexOf("Saving instructions…") < steps.IndexOf("Refreshing agents…"));
        Assert.Equal(["POST", "PUT"], rest.Calls.Select(x => x.Method));
    }

    [Fact]
    public async Task Given_the_machine_refuses_with_a_reason_When_created_Then_it_fails_with_that_reason_and_the_list_is_still_read()
    {
        // Given
        var (client, rest) = Make();
        rest.Answer = (_, _, _) => throw new GatewayRpcException("POST /api/profiles", 400, "Profile 'coder' already exists.");
        var c = Clone();
        var refreshed = false;

        // When
        await c.RunAsync(client, () => { refreshed = true; return Task.CompletedTask; });

        // Then
        Assert.Equal((CreationState.Failed, "Profile 'coder' already exists."), (c.State, c.Error));
        Assert.True(refreshed);
    }

    [Fact]
    public async Task Given_the_machine_cannot_be_reached_When_created_Then_it_fails_in_plain_words()
    {
        // Given
        var (client, rest) = Make();
        rest.Answer = (_, _, _) => throw new HttpRequestException("down");
        var c = Clone();

        // When
        await c.RunAsync(client, () => Task.CompletedTask);

        // Then
        Assert.Equal((CreationState.Failed, "Failed to create agent"), (c.State, c.Error));
    }

    [Fact]
    public async Task Given_the_machine_never_answers_When_the_request_times_out_Then_it_says_so_and_that_the_agent_may_still_appear()
    {
        // Given
        var (client, rest) = Make();
        rest.Answer = (_, _, _) => throw new TaskCanceledException("timeout");
        var c = Clone();

        // When
        await c.RunAsync(client, () => Task.CompletedTask);

        // Then
        Assert.Equal(CreationState.Failed, c.State);
        Assert.Contains("Gpubox didn't answer in time", c.Error);
        Assert.Contains("may still appear", c.Error);
    }

    [Fact]
    public async Task Given_a_create_waiting_on_the_machine_When_stopped_Then_the_wait_ends_stopped_and_the_list_is_read_in_case_it_finished()
    {
        // Given
        var (client, rest) = Make();
        rest.Answer = async (_, _, ct) => { await Task.Delay(Timeout.Infinite, ct); return null; };
        var c = Clone();
        var refreshed = false;
        var run = c.RunAsync(client, () => { refreshed = true; return Task.CompletedTask; });

        // When
        c.Stop();
        await run;

        // Then
        Assert.Equal(CreationState.Stopped, c.State);
        Assert.Contains("may still finish on Gpubox", c.Error);
        Assert.True(refreshed);
    }

    [Fact]
    public async Task Given_a_finished_create_When_stopped_Then_it_stays_done()
    {
        // Given
        var (client, _) = Make();
        var c = Clone();
        await c.RunAsync(client, () => Task.CompletedTask);

        // When
        c.Stop();

        // Then
        Assert.Equal(CreationState.Done, c.State);
        Assert.Null(c.Error);
    }

    [Fact]
    public async Task Given_a_created_agent_When_the_list_cannot_be_read_Then_the_create_is_still_done()
    {
        // Given
        var (client, _) = Make();
        var c = Clone();

        // When
        await c.RunAsync(client, () => throw new HttpRequestException("list down"));

        // Then
        Assert.Equal(CreationState.Done, c.State);
    }

    // --- the page state's list of creations ---

    [Fact]
    public async Task Given_a_started_create_When_it_finishes_Then_it_is_listed_while_running_then_removed_and_announced()
    {
        // Given
        var (client, rest) = Make();
        var gate = new TaskCompletionSource<JsonNode?>();
        rest.Answer = (_, _, _) => gate.Task;
        var page = new AgentsPageState();
        var created = new TaskCompletionSource<AgentCreation>();
        page.Created += created.SetResult;
        var changes = 0;
        page.Changed += () => changes++;
        var c = Clone();

        // When
        var started = page.StartCreate(c, client, () => Task.CompletedTask);
        var whileRunning = page.Creations.ToList();
        gate.SetResult(new JsonObject { ["soul_set"] = true });
        var announced = await created.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Then
        Assert.Same(c, started);
        Assert.Equal([c], whileRunning);
        Assert.Same(c, announced);
        Assert.Empty(page.Creations);
        Assert.True(changes >= 2);
    }

    [Fact]
    public async Task Given_a_running_create_When_its_step_changes_Then_the_page_state_announces_it()
    {
        // Given
        var (client, rest) = Make();
        rest.Answer = (_, _, _) => Task.FromResult<JsonNode?>(new JsonObject { ["path"] = "/h/x" });
        var gate = new TaskCompletionSource();
        var page = new AgentsPageState();
        var seen = new List<string>();
        page.Changed += () => seen.Add(page.Creations.FirstOrDefault()?.Step ?? "gone");

        // When
        page.StartCreate(Clone("default", "Be brief."), client, () => gate.Task);
        await WaitUntil(() => seen.Contains("Refreshing agents…"));
        gate.SetResult();
        await WaitUntil(() => page.Creations.Count == 0);

        // Then
        Assert.Contains("Saving instructions…", seen);
    }

    [Fact]
    public async Task Given_a_create_already_running_When_the_same_name_is_started_on_that_machine_Then_it_is_refused()
    {
        // Given
        var (client, rest) = Make();
        rest.Answer = async (_, _, ct) => { await Task.Delay(Timeout.Infinite, ct); return null; };
        var page = new AgentsPageState();
        var first = page.StartCreate(Clone(), client, () => Task.CompletedTask)!;

        // When
        var again = page.StartCreate(Clone(), client, () => Task.CompletedTask);
        var other = page.StartCreate(new AgentCreation("elsewhere", "Other", "coder", null, null, null), client, () => Task.CompletedTask);

        // Then
        Assert.Null(again);
        Assert.NotNull(other);
        Assert.Equal(2, page.Creations.Count);
        first.Stop();
        other!.Stop();
        await Task.Delay(50);
    }

    [Fact]
    public async Task Given_a_failed_create_When_it_ends_Then_it_stays_listed_until_dismissed_and_a_retry_replaces_it()
    {
        // Given
        var (client, rest) = Make();
        rest.Answer = (_, _, _) => throw new HttpRequestException("down");
        var page = new AgentsPageState();
        var failed = page.StartCreate(Clone(), client, () => Task.CompletedTask)!;
        await WaitUntil(() => failed.State == CreationState.Failed);

        // When
        var kept = page.Creations.ToList();
        var retry = page.StartCreate(Clone(), client, () => Task.CompletedTask)!;
        await WaitUntil(() => retry.State == CreationState.Failed);
        var afterRetry = page.Creations.ToList();
        page.DismissCreation(retry);

        // Then
        Assert.Equal([failed], kept);
        Assert.Equal([retry], afterRetry);
        Assert.Empty(page.Creations);
    }

    private static async Task WaitUntil(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++) await Task.Delay(10);
        Assert.True(done());
    }
}
