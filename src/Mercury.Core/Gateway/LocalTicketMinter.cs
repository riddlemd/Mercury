using System.IO.Pipes;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mercury.Core.Gateway;

/// <summary>
/// Mints one-use WebSocket tickets over the owner's private control channel: <c>gateway.sock</c> on POSIX, the
/// <c>hermes-gateway-&lt;hash&gt;</c> named pipe on Windows. Both authenticate by OS user, so only this account can mint.
/// </summary>
public static class LocalTicketMinter
{
    public static async Task<string> MintAsync(GatewayEndpoint endpoint, string purpose = "interactive", CancellationToken ct = default)
    {
        endpoint.AssertLocal();
        var home = endpoint.ControlHome ?? endpoint.ProfileId;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await using var channel = await ConnectAsync(home, timeout.Token).ConfigureAwait(false);
            var line = await ExchangeAsync(channel, BuildRequest(endpoint, purpose), timeout.Token).ConfigureAwait(false);
            return ParseReply(line, endpoint);
        }
        catch (Exception e) when (e is SocketException or IOException or TimeoutException or UnauthorizedAccessException
                                      or OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new GatewayConnectException("Gateway ticket bootstrap failed", e);
        }
    }

    private static async Task<Stream> ConnectAsync(string home, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows())
        {
            // CurrentUserOnly refuses a pipe another account created (a squatter on the name); Identification lets
            // the owner read our token to check the caller, as Hermes's own client does with SECURITY_IDENTIFICATION.
            var pipe = new NamedPipeClientStream(".", WindowsPipeName(home), PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Identification);
            try { await pipe.ConnectAsync(ct).ConfigureAwait(false); }
            catch { await pipe.DisposeAsync().ConfigureAwait(false); throw; }
            return pipe;
        }
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try { await socket.ConnectAsync(new UnixDomainSocketEndPoint(ResolveControlSocket(home)), ct).ConfigureAwait(false); }
        catch { socket.Dispose(); throw; }
        return new NetworkStream(socket, ownsSocket: true);
    }

    /// <summary>Writes one request line and reads one reply line: the control protocol on either transport.</summary>
    internal static async Task<string> ExchangeAsync(Stream channel, string request, CancellationToken ct)
    {
        await channel.WriteAsync(Encoding.UTF8.GetBytes(request + "\n"), ct).ConfigureAwait(false);
        await channel.FlushAsync(ct).ConfigureAwait(false);
        var buffer = new List<byte>();
        var chunk = new byte[4096];
        while (!buffer.Contains((byte)'\n'))
        {
            var n = await channel.ReadAsync(chunk, ct).ConfigureAwait(false);
            if (n == 0 || buffer.Count + n > 65536) throw new GatewayConnectException("Invalid gateway ticket response");
            buffer.AddRange(chunk.AsSpan(0, n));
        }
        return Encoding.UTF8.GetString([.. buffer]).Split('\n')[0];
    }

    /// <summary>
    /// The owner's pipe for a home: Hermes names it <c>hermes-gateway-</c> plus the first 16 hex of the SHA-256 of
    /// <c>os.path.normcase(Path(home).resolve())</c>, i.e. the full path lowercased, without a trailing separator.
    /// </summary>
    internal static string WindowsPipeName(string home)
    {
        var full = (OperatingSystem.IsWindows() ? Path.GetFullPath(home) : home).Replace('/', '\\');
        if (full.Length > 3) full = full.TrimEnd('\\');
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(full.ToLowerInvariant())))[..16];
        return "hermes-gateway-" + hash;
    }

    internal static string BuildRequest(GatewayEndpoint endpoint, string purpose)
    {
        var p = new JsonObject { ["profile_id"] = endpoint.ProfileId, ["instance_id"] = endpoint.InstanceId, ["purpose"] = purpose };
        // The interactive socket selects sibling profiles with a `profile` param, so it asks for a host grant.
        if (purpose == "interactive") p["scope"] = "host";
        return new JsonObject { ["protocol"] = 1, ["id"] = 1, ["verb"] = "session-ticket", ["params"] = p }.ToJsonString();
    }

    /// <summary>The ticket, only when the grant names the instance and profile asked for.</summary>
    internal static string ParseReply(string line, GatewayEndpoint endpoint)
    {
        try
        {
            var reply = JsonNode.Parse(line);
            var grant = reply?["result"];
            if (reply?["ok"]?.GetValue<bool>() == true && reply["protocol"]?.GetValue<int>() == 1 && reply["id"]?.GetValue<int>() == 1
                && grant?["instance_id"]?.GetValue<string>() == endpoint.InstanceId
                && grant["profile_id"]?.GetValue<string>() == endpoint.ProfileId
                && grant["ticket"]?.GetValue<string>() is { Length: > 0 } ticket)
                return ticket;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { }
        throw new GatewayConnectException("Invalid gateway ticket response");
    }

    /// <summary><c>gateway.sock</c> in the home, or the short path its pointer names (a long home overflows sun_path).</summary>
    internal static string ResolveControlSocket(string home)
    {
        var direct = Path.Combine(home, "gateway.sock");
        // File.Exists is true for a socket: it only rules out directories.
        if (File.Exists(direct)) return direct;
        var pointer = direct + ".path";
        if (!File.Exists(pointer)) throw new GatewayConnectException("Gateway ticket control socket missing");
        var target = File.ReadAllText(pointer).Trim();
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(home)))[..16];
        if (!Path.IsPathRooted(target) || Path.GetFileName(Path.GetDirectoryName(target)) != $"hermes-gw-{hash}" || Path.GetFileName(target) != "control.sock")
            throw new GatewayConnectException("Invalid gateway control pointer");
        return target;
    }
}
