using System.Net.WebSockets;
using System.Text;

namespace Mercury.Core.Gateway;

/// <summary>A text-message pipe; the WebSocket in the app, a fake in tests.</summary>
public interface IMessageTransport : IAsyncDisposable
{
    Task SendAsync(string message, CancellationToken ct);

    /// <summary>The next whole message, or null once the peer has closed.</summary>
    Task<string?> ReceiveAsync(CancellationToken ct);
}

public sealed class WebSocketTransport(ClientWebSocket socket) : IMessageTransport
{
    // Responses carry whole transcripts; cap what one message may grow to.
    private const int MaxMessageBytes = 8 * 1024 * 1024;
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    public string? SubProtocol => socket.SubProtocol;

    public static async Task<WebSocketTransport> ConnectAsync(Uri uri, IEnumerable<string> subProtocols, CancellationToken ct,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        var socket = new ClientWebSocket();
        foreach (var p in subProtocols) socket.Options.AddSubProtocol(p);
        foreach (var (name, value) in headers ?? new Dictionary<string, string>()) socket.Options.SetRequestHeader(name, value);
        // The gateway is loopback or explicitly named; a system proxy must never sit in between.
        socket.Options.Proxy = null;
        socket.Options.KeepAliveInterval = TimeSpan.Zero;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            await socket.ConnectAsync(uri, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is WebSocketException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            socket.Dispose();
            throw new GatewayConnectException($"Gateway connection failed: {e.Message}", e);
        }
        return new WebSocketTransport(socket);
    }

    public async Task SendAsync(string message, CancellationToken ct)
    {
        await _sendLock.WaitAsync(ct).ConfigureAwait(false);
        try { await socket.SendAsync(Encoding.UTF8.GetBytes(message), WebSocketMessageType.Text, true, ct).ConfigureAwait(false); }
        finally { _sendLock.Release(); }
    }

    public async Task<string?> ReceiveAsync(CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        while (true)
        {
            WebSocketReceiveResult result;
            try { result = await socket.ReceiveAsync(buffer, ct).ConfigureAwait(false); }
            catch (WebSocketException) { return null; }
            if (result.MessageType == WebSocketMessageType.Close) return null;
            message.Write(buffer, 0, result.Count);
            if (message.Length > MaxMessageBytes) throw new GatewayDisconnectedException("Gateway frame too large");
            if (result.EndOfMessage) return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (socket.State == WebSocketState.Open)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, timeout.Token).ConfigureAwait(false); }
            catch (Exception e) when (e is WebSocketException or OperationCanceledException) { }
        }
        socket.Dispose();
        _sendLock.Dispose();
    }
}
