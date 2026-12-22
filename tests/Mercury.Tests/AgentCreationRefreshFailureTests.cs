using System.Text.Json.Nodes;
using Mercury.Core.Agents;
using Mercury.Core.Gateway;

namespace Mercury.Tests;

/// <summary>The create succeeded and only the list refresh broke: the agent exists, so the run ends Done with a note, never stuck on Running.</summary>
public class AgentCreationRefreshFailureTests
{
    private sealed class Rest : IRestClient
    {
        public Task<RestResponse> GetAsync(string path, string? profileHome, string? etag = null, CancellationToken ct = default) =>
            Task.FromResult(new RestResponse(new JsonObject(), null, false));

        public Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, string? profileHome, CancellationToken ct = default) =>
            Task.FromResult<JsonNode?>(new JsonObject { ["path"] = "/h/x", ["soul_set"] = true });

        public void Dispose() { }
    }

    private sealed class NoRpc : IGatewayRpc
    {
        public Task<JsonNode?> RequestAsync(string method, JsonObject? parameters = null, TimeSpan? timeout = null, CancellationToken ct = default) => Task.FromResult<JsonNode?>(null);
    }

    private static AgentsClient Client() => new(new Rest(), new NoRpc(), local: false);

    private static AgentCreation Create() => new("remote", "Gpubox", "coder", "default", "Main agent", null);

    [Fact]
    public async Task Given_a_created_agent_When_the_refresh_breaks_unexpectedly_Then_the_create_is_done_with_a_note_that_the_list_did_not_refresh()
    {
        // Given
        var creation = Create();

        // When
        await Record.ExceptionAsync(() => creation.RunAsync(Client(), () => throw new InvalidOperationException("boom")));

        // Then
        Assert.Equal(CreationState.Done, creation.State);
        Assert.Contains("didn't refresh", creation.Error);
    }

    [Fact]
    public async Task Given_a_created_agent_When_the_refresh_breaks_unexpectedly_Then_the_failure_still_reaches_the_caller()
    {
        // Given
        var creation = Create();

        // When
        var error = await Record.ExceptionAsync(() => creation.RunAsync(Client(), () => throw new InvalidOperationException("boom")));

        // Then
        Assert.Equal("boom", error?.Message);
    }

    [Fact]
    public async Task Given_a_page_create_When_the_refresh_breaks_unexpectedly_Then_the_create_is_still_announced_and_leaves_the_list()
    {
        // Given
        var page = new AgentsPageState();
        var created = new TaskCompletionSource<AgentCreation>();
        page.Created += created.SetResult;

        // When
        var started = page.StartCreate(Create(), Client(), () => throw new InvalidOperationException("boom"))!;
        var announced = await created.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Then
        Assert.Same(started, announced);
        Assert.Equal(CreationState.Done, announced.State);
        Assert.Empty(page.Creations);
    }
}
