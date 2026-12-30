using System.Net;
using System.Text.Json.Nodes;
using Mercury.Core.Gateway;
using Mercury.Core.Sessions;
using Mercury.Core.Tabs;

namespace Mercury.Tests;

/// <summary>A REST client that records its reads and refuses them once disposed, as an <see cref="HttpClient"/> does.</summary>
internal sealed class RecordingRest(string name) : IRestClient
{
    public string Name { get; } = name;
    public List<string> Reads { get; } = [];
    public List<string> Writes { get; } = [];
    public bool Disposed { get; private set; }
    public TaskCompletionSource? Gate { get; set; }
    public Exception? Throw { get; set; }
    public int Attempts;

    public async Task<RestResponse> GetAsync(string path, string? profileHome, string? etag = null, CancellationToken ct = default)
    {
        Interlocked.Increment(ref Attempts);
        if (Gate is { } gate) await gate.Task;
        if (Throw is { } e) throw e;
        ObjectDisposedException.ThrowIf(Disposed, typeof(HttpClient));
        lock (Reads) Reads.Add(path);
        return new RestResponse(new JsonObject { ["from"] = Name }, null, false);
    }

    public async Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, string? profileHome, CancellationToken ct = default)
    {
        if (Gate is { } gate) await gate.Task;
        if (Throw is { } e) throw e;
        ObjectDisposedException.ThrowIf(Disposed, typeof(HttpClient));
        lock (Writes) Writes.Add(path);
        return new JsonObject { ["from"] = Name };
    }

    public void Dispose() => Disposed = true;
}

public class RestLifetimeTests
{
    [Fact]
    public async Task Given_a_service_holding_the_machines_rest_client_When_the_gateway_reconnects_Then_its_reads_reach_the_new_connection_and_never_hit_a_disposed_client()
    {
        // Given
        var gateway = new ScriptedGateway();
        await using var service = gateway.Service();
        await service.ConnectAsync();
        List<RecordingRest> made = [];
        await using var chats = new ChatsService(service, new TabStore(), makeRest: _ => { var r = new RecordingRest($"c{made.Count + 1}"); made.Add(r); return r; });
        var held = chats.Rest!;
        gateway.PausesBlock = true;

        // When
        gateway.Peers[0].CloseFromPeer();
        service.KeepConnected();
        Assert.True(await ScriptedGateway.UntilAsync(() => service.State == GatewayState.Connected && made.Count == 2));
        var answer = await held.GetAsync("/api/status", null);

        // Then
        Assert.Equal("c2", answer.Body?["from"]?.ToString());
        Assert.Same(held, chats.Rest);
        Assert.False(made[0].Disposed);
    }

    [Fact]
    public async Task Given_a_read_in_flight_on_the_old_connection_When_the_gateway_reconnects_Then_the_read_still_finishes()
    {
        // Given
        var gateway = new ScriptedGateway();
        await using var service = gateway.Service();
        await service.ConnectAsync();
        List<RecordingRest> made = [];
        await using var chats = new ChatsService(service, new TabStore(), makeRest: _ => { var r = new RecordingRest($"c{made.Count + 1}"); made.Add(r); return r; });
        var gate = made[0].Gate = new TaskCompletionSource();
        var read = chats.Rest!.GetAsync("/api/files", null);
        gateway.PausesBlock = true;

        // When
        gateway.Peers[0].CloseFromPeer();
        service.KeepConnected();
        Assert.True(await ScriptedGateway.UntilAsync(() => service.State == GatewayState.Connected && made.Count == 2));
        gate.SetResult();

        // Then
        Assert.Equal("c1", (await read).Body?["from"]?.ToString());
    }

    [Fact]
    public async Task Given_a_chats_list_When_it_is_disposed_Then_its_rest_client_is_closed_and_a_late_read_says_not_connected()
    {
        // Given
        var gateway = new ScriptedGateway();
        await using var service = gateway.Service();
        await service.ConnectAsync();
        List<RecordingRest> made = [];
        var chats = new ChatsService(service, new TabStore(), makeRest: _ => { var r = new RecordingRest("c1"); made.Add(r); return r; });
        var held = chats.Rest!;

        // When
        await chats.DisposeAsync();

        // Then
        Assert.True(made[0].Disposed);
        await Assert.ThrowsAsync<GatewayDisconnectedException>(() => held.GetAsync("/api/status", null));
    }

    [Fact]
    public async Task Given_a_read_that_meets_a_disposed_client_When_a_newer_client_is_current_Then_it_is_retried_once_on_the_current_one()
    {
        // Given
        var old = new RecordingRest("old") { Gate = new TaskCompletionSource(), Throw = new ObjectDisposedException(nameof(HttpClient)) };
        var current = new RecordingRest("new");
        var rest = new CurrentRestClient(old);
        var read = rest.GetAsync("/api/status", null);

        // When
        rest.Swap(current);
        old.Gate.SetResult();

        // Then
        Assert.Equal("new", (await read).Body?["from"]?.ToString());
        Assert.Equal(["/api/status"], current.Reads);
    }

    [Fact]
    public async Task Given_a_write_that_meets_a_disposed_client_When_a_newer_client_is_current_Then_it_is_not_sent_again_and_reads_as_not_connected()
    {
        // Given: the write may already have reached the machine, so it is never repeated on its own.
        var old = new RecordingRest("old") { Gate = new TaskCompletionSource(), Throw = new ObjectDisposedException(nameof(HttpClient)) };
        var current = new RecordingRest("new");
        var rest = new CurrentRestClient(old);
        var write = rest.SendAsync(HttpMethod.Post, "/api/files/write", new JsonObject(), null);

        // When
        rest.Swap(current);
        old.Gate.SetResult();

        // Then
        await Assert.ThrowsAsync<GatewayDisconnectedException>(() => write);
        Assert.Empty(current.Writes);
    }

    [Fact]
    public async Task Given_the_current_client_is_disposed_and_nothing_newer_When_a_read_runs_Then_it_reads_as_not_connected_not_as_disposed()
    {
        // Given
        var only = new RecordingRest("only");
        var rest = new CurrentRestClient(only);
        only.Dispose();

        // When
        var error = await Assert.ThrowsAsync<GatewayDisconnectedException>(() => rest.GetAsync("/api/status", null));

        // Then
        Assert.IsType<ObjectDisposedException>(error.InnerException);
        Assert.Equal(1, only.Attempts);
    }

    [Fact]
    public async Task Given_the_machines_client_is_closed_When_a_late_read_runs_Then_no_connection_is_asked()
    {
        // Given
        var inner = new RecordingRest("inner");
        var rest = new CurrentRestClient(inner);
        rest.Dispose();

        // When
        var error = await Assert.ThrowsAsync<GatewayDisconnectedException>(() => rest.GetAsync("/api/status", null));

        // Then
        Assert.Equal((0, true, null), (inner.Attempts, inner.Disposed, error.InnerException));
    }

    [Fact]
    public async Task Given_two_clients_on_one_machines_shared_handler_When_one_is_disposed_Then_the_other_still_works_and_the_handler_lives()
    {
        // Given
        var handler = new AnsweringHandler();
        var target = new GatewayTarget.Remote(new Uri("https://studio.example:9119/"), "t0ken");
        var first = new RemoteHttpClient(target, handler, disposeHandler: false);
        var second = new RemoteHttpClient(target, handler, disposeHandler: false);

        // When
        first.Dispose();
        var answer = await second.GetAsync("/api/status", null);

        // Then
        Assert.Equal("ok", answer.Body?["state"]?.ToString());
        Assert.False(handler.Disposed);
    }

    [Fact]
    public void Given_a_machines_shared_handler_When_it_is_made_Then_pooled_connections_are_renewed_so_address_changes_are_seen()
    {
        // When
        using var remote = RemoteHttpClient.CreateHandler();
        using var local = NativeHttpClient.CreateHandler();

        // Then
        Assert.Equal((RestHandlers.PooledConnectionLifetime, false), (remote.PooledConnectionLifetime, remote.AllowAutoRedirect));
        Assert.Equal((RestHandlers.PooledConnectionLifetime, false), (local.PooledConnectionLifetime, local.UseProxy));
        Assert.Equal(TimeSpan.FromMinutes(2), RestHandlers.PooledConnectionLifetime);
    }

    private sealed class AnsweringHandler : HttpMessageHandler
    {
        public bool Disposed { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"state":"ok"}""") });

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }
}
