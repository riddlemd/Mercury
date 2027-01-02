using System.Text.Json.Nodes;

namespace Mercury.Core.Gateway;

/// <summary>
/// HttpClient lifetime for the dashboard REST clients, per Microsoft's guidance
/// (learn.microsoft.com/dotnet/fundamentals/networking/http/httpclient-guidelines, "Pooled connections" and
/// "Recommended use"): a connection pool lives in the handler, disposing a client disposes the handler only when the
/// client owns it, and a long-lived handler should set <see cref="SocketsHttpHandler.PooledConnectionLifetime"/> so
/// connections are re-made (and DNS or route changes seen) on a schedule. So each machine keeps ONE handler for as
/// long as Mercury runs, and every client made for it on a reconnect shares that handler without owning it.
/// </summary>
public static class RestHandlers
{
    /// <summary>How long a pooled connection is reused (the guidance's example, and IHttpClientFactory's default handler lifetime).</summary>
    public static readonly TimeSpan PooledConnectionLifetime = TimeSpan.FromMinutes(2);
}

/// <summary>
/// A machine's dashboard REST client that outlives its connections. Each reconnect builds a new inner client (the
/// address or credential may have changed: a gateway restarted on a new port) and <see cref="Swap"/>s it in;
/// services that took this object earlier keep using it and reach the current connection. The replaced client is
/// not disposed, so a request still in flight on it finishes; it shares the machine's handler without owning it.
/// </summary>
public sealed class CurrentRestClient(IRestClient first) : IRestClient
{
    private readonly Lock _lock = new();
    private IRestClient _current = first;
    private bool _closed;

    /// <summary>The connection was replaced: requests from now on go through <paramref name="next"/>.</summary>
    public void Swap(IRestClient next)
    {
        lock (_lock) _current = next;
    }

    public Task<RestResponse> GetAsync(string path, string? profileHome, string? etag = null, CancellationToken ct = default) =>
        RunAsync(c => c.GetAsync(path, profileHome, etag, ct), retry: true);

    /// <summary>A write that meets a disposed client is not sent again on its own: it may already have reached the machine.</summary>
    public Task<JsonNode?> SendAsync(HttpMethod method, string path, JsonNode? body, string? profileHome, CancellationToken ct = default) =>
        RunAsync(c => c.SendAsync(method, path, body, profileHome, ct), retry: false);

    /// <summary>Not sent again on its own either: the destination may already hold part of the file.</summary>
    public Task DownloadAsync(string path, string? profileHome, Stream destination, CancellationToken ct = default) =>
        RunAsync(async c => { await c.DownloadAsync(path, profileHome, destination, ct).ConfigureAwait(false); return (JsonNode?)null; }, retry: false);

    private IRestClient? Current()
    {
        lock (_lock) return _closed ? null : _current;
    }

    // A disposed client is a connection that is gone: a read moves once to the current one, anything else reads as not
    // connected (which every caller already handles), never as ObjectDisposedException.
    private async Task<T> RunAsync<T>(Func<IRestClient, Task<T>> call, bool retry)
    {
        var used = Current() ?? throw NotConnected(null);
        try
        {
            return await call(used).ConfigureAwait(false);
        }
        catch (ObjectDisposedException e)
        {
            if (!retry || Current() is not { } now || ReferenceEquals(now, used)) throw NotConnected(e);
            try { return await call(now).ConfigureAwait(false); }
            catch (ObjectDisposedException again) { throw NotConnected(again); }
        }
    }

    private static GatewayDisconnectedException NotConnected(Exception? inner) => new("Not connected to this machine", inner);

    /// <summary>The machine's list is closing: later requests read as not connected.</summary>
    public void Dispose()
    {
        IRestClient current;
        lock (_lock)
        {
            if (_closed) return;
            _closed = true;
            current = _current;
        }
        current.Dispose();
    }
}
