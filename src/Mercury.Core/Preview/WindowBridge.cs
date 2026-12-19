using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Mercury.Core.Gateway;

namespace Mercury.Core.Preview;

/// <summary>
/// One chat's end of the gateway's window-owned requests (<c>preview.act</c>, <c>preview.read</c>): it runs the window's handler
/// for a frame, answers the frame with the handler's result, and drops the work when the gateway withdraws the request
/// (<c>request.cancel</c>, sent on a tool timeout or an interrupt). With no handler set the frame isn't claimed, so the channel
/// declines it and the gateway can tell the agent that no window shows the chat.
/// </summary>
public sealed class WindowBridge
{
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _running = new();

    /// <summary>What answers a frame: the result object (<c>{value: "…"}</c>), or null to decline.</summary>
    public Func<GatewayServerRequest, CancellationToken, Task<JsonObject?>>? Handler { get; set; }

    public bool Claim(GatewayServerRequest request, IGatewayRpc rpc)
    {
        if (Handler is not { } handler) return false;
        var id = request.Id.ToString();
        var cts = new CancellationTokenSource();
        // A replay of a request already running supersedes it: the first must not go on acting.
        if (_running.TryGetValue(id, out var earlier)) earlier.Cancel();
        _running[id] = cts;
        _ = Task.Run(() => AnswerAsync(request, id, cts, handler, rpc));
        return true;
    }

    private async Task AnswerAsync(GatewayServerRequest request, string id, CancellationTokenSource cts, Func<GatewayServerRequest, CancellationToken, Task<JsonObject?>> handler, IGatewayRpc rpc)
    {
        try
        {
            JsonObject? result;
            try { result = await handler(request, cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; } // withdrawn: nobody waits for an answer
            catch (Exception e)
            {
                result = PreviewDriveReply.Value(PreviewDriveReply.Fail(e.Message));
            }
            if (cts.IsCancellationRequested) return;
            if (result is null)
                await rpc.DeclineServerRequestAsync(request.Id, GatewayServerRequest.NotShownCode, "not_shown").ConfigureAwait(false);
            else
                await rpc.AnswerServerRequestAsync(request.Id, result).ConfigureAwait(false);
        }
        catch (Exception e) when (e is GatewayDisconnectedException or GatewayRpcException) { /* the socket closed: the gateway cancels it itself */ }
        finally
        {
            // Only drop our own entry: a replay may have installed its own.
            if (_running.TryGetValue(id, out var current) && ReferenceEquals(current, cts)) _running.TryRemove(id, out _);
            cts.Dispose();
        }
    }

    /// <summary>The gateway withdrew a request: stop what it started.</summary>
    public void Cancel(string requestId)
    {
        if (_running.TryGetValue(requestId, out var cts))
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }
    }
}
