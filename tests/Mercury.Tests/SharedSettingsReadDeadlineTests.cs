using System.Text.Json.Nodes;
using Mercury.Core.Gateway;
using Mercury.Core.Groups;
using Mercury.Core.Groups.Store;

namespace Mercury.Tests;

public class SharedSettingsReadDeadlineTests
{
    private sealed class DownRest : IRestClient
    {
        public Task<RestResponse> GetAsync(string path, string? profileHome, string? etag = null, CancellationToken ct = default) =>
            Task.FromException<RestResponse>(new HttpRequestException("connection refused"));

        public Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, string? profileHome, CancellationToken ct = default) =>
            Task.FromException<JsonNode?>(new HttpRequestException("connection refused"));

        public void Dispose() { }
    }

    private static async Task<StoreWorld> SavedAsync()
    {
        var w = new StoreWorld();
        await w.SeededAsync();
        Assert.Null(await SharedSettings.SaveAsync(w.Machines, new CollabDefaults { MaxExchanges = "6" }, 0, new("i-a", "Mercury on mac"), w.Now));
        return w;
    }

    /// <summary>A machine whose answer to one call never comes (a dropped request) until the caller's token is cancelled.</summary>
    private sealed class HangingFiles(IMachineFiles inner, string hangOn) : IMachineFiles
    {
        public Task<string> HomeAsync(CancellationToken ct = default) => hangOn == "home" ? Hang<string>(ct) : inner.HomeAsync(ct);

        public Task<FileStat?> StatAsync(string path, CancellationToken ct = default) => inner.StatAsync(path, ct);

        public Task<string?> ReadTextAsync(string path, CancellationToken ct = default) => hangOn == "read" ? Hang<string?>(ct) : inner.ReadTextAsync(path, ct);

        public Task WriteTextAsync(string path, string content, CancellationToken ct = default) => inner.WriteTextAsync(path, content, ct);

        public Task MkdirAsync(string path, CancellationToken ct = default) => inner.MkdirAsync(path, ct);

        public Task DeleteAsync(string path, bool recursive, CancellationToken ct = default) => inner.DeleteAsync(path, recursive, ct);

        public Task<IReadOnlyList<FileEntry>?> ListAsync(string path, CancellationToken ct = default) => hangOn == "list" ? Hang<IReadOnlyList<FileEntry>?>(ct) : inner.ListAsync(path, ct);

        private static async Task<T> Hang<T>(CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct).ConfigureAwait(false);
            return default!;
        }
    }

    [Theory]
    [InlineData("home")]
    [InlineData("list")]
    [InlineData("read")]
    public async Task Given_a_machine_that_never_answers_a_call_When_the_read_deadline_expires_Then_the_settings_read_stops_with_a_cancellation(string hangOn)
    {
        // Given
        var w = await SavedAsync();
        IReadOnlyList<StoreMachine> machines = [new("local", "This device", "mac", true, true, new HangingFiles(w.Mac, hangOn), ["mac.local"])];
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        // When
        var read = SharedSettings.LoadAsync(machines, deadline.Token);

        // Then
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task Given_one_machine_refuses_and_another_has_the_settings_When_read_Then_the_other_machines_copy_is_found()
    {
        // Given
        var w = await SavedAsync();
        w.Mac.Fail = (_, _) => "disk full";

        // When
        var read = await SharedSettings.LoadAsync(w.Machines);

        // Then
        Assert.Equal("6", read.Best!.Collab.MaxExchanges);
        Assert.DoesNotContain("local", read.StoreMachines);
    }

    [Fact]
    public async Task Given_one_machines_connection_fails_with_a_network_error_When_read_Then_the_other_machines_copy_is_found()
    {
        // Given
        var w = await SavedAsync();
        IReadOnlyList<StoreMachine> machines =
        [
            new("down", "down", "win", false, true, new RestMachineFiles(new DownRest())),
            new("local", "This device", "mac", true, true, w.Mac, ["mac.local"]),
        ];

        // When
        var read = await SharedSettings.LoadAsync(machines);

        // Then
        Assert.Equal("6", read.Best!.Collab.MaxExchanges);
    }
}
