using System.Text.Json.Nodes;

namespace Mercury.Core.Gateway;

/// <summary>
/// What a machine's backend measured about the hardware it runs on: the <c>machine.facts</c> socket method (Hermes
/// <c>tui_gateway/contracts/machine.py</c>, <c>hermes_platform/host/summary.py</c>). Host-level, the same for every profile.
/// <see cref="OsFamily"/> is Python's <c>sys.platform</c> (<c>win32</c>, <c>darwin</c>, <c>linux</c>), <see cref="NativeArch"/> the
/// normalized architecture (<c>amd64</c>, <c>arm64</c>), <see cref="GpuClass"/> one of <c>nvidia</c>, <c>amd</c>, <c>intel</c>,
/// <c>apple_silicon</c>, <c>none</c>. A key the machine didn't measure is null. No hostname: that still comes from <c>/api/system/stats</c>.
/// </summary>
public sealed record MachineFacts(string? OsFamily, string? NativeArch, string? GpuClass, bool Wsl, bool Container, bool HasNvidiaGpu, string? MachineKind = null)
{
    public static MachineFacts? Parse(JsonNode? result)
    {
        if (result is not JsonObject o || o["machine"] is not JsonObject m) return null;
        return new MachineFacts(Text(m, "os_family"), Text(m, "native_arch"), Text(m, "gpu_class"), Bool(m, "wsl"), Bool(m, "container"),
            Bool(o, "has_nvidia_gpu"), Text(o, "machine_kind"));
    }

    /// <summary>Asks the machine over its socket. Null when it can't say: a Hermes from before <c>machine.facts</c> answers -32601,
    /// and a dropped or slow connection is no reason to fail whatever asked (tags are only suggested, health only worded).</summary>
    public static async Task<MachineFacts?> ReadAsync(IGatewayRpc rpc, CancellationToken ct = default) => (await AskAsync(rpc, ct).ConfigureAwait(false)).Facts;

    /// <summary><see cref="ReadAsync"/>, also saying whether the machine's Hermes has no such method (so a caller that asks again and
    /// again can stop asking that connection).</summary>
    public static async Task<(MachineFacts? Facts, bool Unsupported)> AskAsync(IGatewayRpc rpc, CancellationToken ct = default)
    {
        try { return (Parse(await rpc.RequestAsync("machine.facts", new JsonObject(), TimeSpan.FromSeconds(15), ct).ConfigureAwait(false)), false); }
        catch (GatewayRpcException e) when (e.UnknownMethod) { return (null, true); }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { return (null, false); }
    }

    private static string? Text(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Trim() is { Length: > 0 } t ? t : null;

    private static bool Bool(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
}
