using System.Text.Json;
using System.Text.Json.Nodes;
using Mercury.Core.Gateway;
using Mercury.Core.Groups.Store;

namespace Mercury.Tests;

public class MachineFilesFailureTests
{
    private sealed class ThrowingRest(Func<CancellationToken, Exception> make) : IRestClient
    {
        public Task<RestResponse> GetAsync(string path, string? profileHome, string? etag = null, CancellationToken ct = default) =>
            Task.FromException<RestResponse>(make(ct));

        public Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, string? profileHome, CancellationToken ct = default) =>
            Task.FromException<JsonNode?>(make(ct));

        public void Dispose() { }
    }

    public static TheoryData<Exception> Failures() => new()
    {
        new HttpRequestException("connection refused"),
        new TaskCanceledException("the request timed out"),
        new GatewayAuthException("token refused"),
        new GatewayConnectException("can't connect"),
        new GatewayDisconnectedException("socket closed"),
        new JsonException("not json"),
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task Given_the_rest_client_fails_When_reading_a_file_Then_it_is_a_machine_files_failure_with_the_cause_kept(Exception failure)
    {
        // Given
        var files = new RestMachineFiles(new ThrowingRest(_ => failure));

        // When
        var thrown = await Assert.ThrowsAsync<MachineFilesException>(() => files.ReadTextAsync("/h/a.md"));

        // Then
        Assert.Same(failure, thrown.InnerException);
    }

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task Given_the_rest_client_fails_When_writing_a_file_Then_it_is_a_machine_files_failure(Exception failure)
    {
        // Given
        var files = new RestMachineFiles(new ThrowingRest(_ => failure));

        // When / Then
        await Assert.ThrowsAsync<MachineFilesException>(() => files.WriteTextAsync("/h/a.md", "x"));
    }

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task Given_the_rest_client_fails_When_asking_for_the_home_Then_it_is_a_machine_files_failure(Exception failure)
    {
        // Given
        var files = new RestMachineFiles(new ThrowingRest(_ => failure));

        // When / Then
        await Assert.ThrowsAsync<MachineFilesException>(() => files.HomeAsync());
    }

    [Fact]
    public async Task Given_the_caller_cancels_When_reading_a_file_Then_the_cancellation_propagates()
    {
        // Given
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var files = new RestMachineFiles(new ThrowingRest(ct => new OperationCanceledException(ct)));

        // When / Then
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => files.ReadTextAsync("/h/a.md", cts.Token));
    }

    [Fact]
    public async Task Given_the_caller_cancels_When_writing_a_file_Then_the_cancellation_propagates()
    {
        // Given
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var files = new RestMachineFiles(new ThrowingRest(ct => new TaskCanceledException("cancelled", null, ct)));

        // When / Then
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => files.WriteTextAsync("/h/a.md", "x", cts.Token));
    }

    [Fact]
    public async Task Given_one_machine_fails_with_a_network_error_When_the_store_reads_Then_the_other_machines_groups_still_load()
    {
        // Given: Studio exists on the Mac and is mirrored; the Windows machine's connection is down
        var w = new StoreWorld();
        await w.SeededAsync();
        var broken = new RestMachineFiles(new ThrowingRest(_ => new HttpRequestException("connection refused")));
        IReadOnlyList<StoreMachine> machines =
        [
            new("local", "This device", "mac", true, true, w.Mac, ["mac.local"]),
            new("win", "win", "win", false, true, broken),
        ];
        var store = new HermesGroupStore(() => machines, () => new InstanceIdentity("i-a", "Mercury on mac"), () => w.Now);

        // When
        await store.RefreshAsync();

        // Then
        Assert.Contains(store.Groups, g => g.Id == StoreWorld.Id);
        Assert.Equal(StoreState.Error, store.Machines.Single(m => m.MachineId == "win").State);
        Assert.Equal(StoreState.Ok, store.Machines.Single(m => m.MachineId == "local").State);
    }
}
