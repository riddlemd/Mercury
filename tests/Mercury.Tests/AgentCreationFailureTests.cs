using System.Text.Json;
using System.Text.Json.Nodes;
using Mercury.Core.Agents;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

/// <summary>A create must end Done, Failed or Stopped whatever the gateway or the refresh throws; a state stuck on Running makes
/// the page refuse the same name as "already running".</summary>
public class AgentCreationFailureTests
{
    private sealed class Rest(Func<CancellationToken, Task<JsonNode?>> answer) : IRestClient
    {
        public Task<RestResponse> GetAsync(string path, string? profileHome, string? etag = null, CancellationToken ct = default) =>
            Task.FromResult(new RestResponse(new JsonObject(), null, false));

        public Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, string? profileHome, CancellationToken ct = default) => answer(ct);

        public void Dispose() { }
    }

    private sealed class NoRpc : IGatewayRpc
    {
        public Task<JsonNode?> RequestAsync(string method, JsonObject? parameters = null, TimeSpan? timeout = null, CancellationToken ct = default) => Task.FromResult<JsonNode?>(null);
    }

    private static AgentsClient Client(Func<CancellationToken, Task<JsonNode?>> answer) => new(new Rest(answer), new NoRpc(), local: false);

    private static AgentCreation Create() => new("remote", "Gpubox", "coder", "default", "Main agent", null);

    [Fact]
    public async Task Given_the_gateway_answers_with_unreadable_json_When_the_create_runs_Then_it_failed_with_the_reason_and_the_list_is_refreshed()
    {
        // Given
        var client = Client(_ => throw new JsonException("'<' is an invalid start of a value"));
        var creation = Create();
        var refreshed = 0;

        // When
        await creation.RunAsync(client, () => { refreshed++; return Task.CompletedTask; });

        // Then
        Assert.Equal(CreationState.Failed, creation.State);
        Assert.Contains("invalid start of a value", creation.Error);
        Assert.Equal(1, refreshed);
    }

    [Fact]
    public async Task Given_a_failed_create_When_the_same_name_is_started_again_Then_the_page_accepts_it()
    {
        // Given
        var client = Client(_ => throw new JsonException("not json"));
        var page = new AgentsPageState();
        var first = page.StartCreate(Create(), client, () => Task.CompletedTask)!;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (first.State == CreationState.Running && DateTime.UtcNow < deadline) await Task.Delay(10);

        // When
        var again = page.StartCreate(Create(), client, () => Task.CompletedTask);

        // Then
        Assert.NotNull(again);
    }

    [Fact]
    public async Task Given_the_gateway_times_out_When_the_create_runs_Then_it_failed_saying_the_machine_did_not_answer()
    {
        // Given
        var client = Client(_ => throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 300 seconds elapsing."));
        var creation = Create();

        // When
        await creation.RunAsync(client, () => Task.CompletedTask);

        // Then
        Assert.Equal(CreationState.Failed, creation.State);
        Assert.Contains("didn't answer in time", creation.Error);
    }

    [Fact]
    public async Task Given_a_cancellation_that_was_not_a_stop_When_the_create_runs_Then_it_failed_instead_of_staying_running()
    {
        // Given
        var client = Client(_ => throw new OperationCanceledException("a linked timeout"));
        var creation = Create();

        // When
        await creation.RunAsync(client, () => Task.CompletedTask);

        // Then
        Assert.Equal(CreationState.Failed, creation.State);
        Assert.Contains("didn't answer in time", creation.Error);
    }
}
