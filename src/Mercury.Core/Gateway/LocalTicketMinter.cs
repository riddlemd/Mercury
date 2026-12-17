using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mercury.Core.Gateway;

/// <summary>
/// Mints one-use WebSocket tickets over the owner's private control socket (<c>gateway.sock</c>).
/// The socket authenticates by OS user, so only this account can mint.
/// </summary>
public static class LocalTicketMinter
{
    public static async Task<string> MintAsync(GatewayEndpoint endpoint, string purpose = "interactive", CancellationToken ct = default)
    {
        endpoint.AssertLocal();
        if (OperatingSystem.IsWindows())
            throw new GatewayConnectException("Local gateway tickets on Windows (named pipe) are not implemented yet");

        var socketPath = ResolveControlSocket(endpoint.ControlHome ?? endpoint.ProfileId);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), timeout.Token).ConfigureAwait(false);
            await socket.SendAsync(Encoding.UTF8.GetBytes(BuildRequest(endpoint, purpose) + "\n"), timeout.Token).ConfigureAwait(false);
            var buffer = new List<byte>();
            var chunk = new byte[4096];
            while (!buffer.Contains((byte)'\n'))
            {
                var n = await socket.ReceiveAsync(chunk, timeout.Token).ConfigureAwait(false);
                if (n == 0 || buffer.Count + n > 65536) throw new GatewayConnectException("Invalid gateway ticket response");
                buffer.AddRange(chunk.AsSpan(0, n));
            }
            var line = Encoding.UTF8.GetString([.. buffer]).Split('\n')[0];
            return ParseReply(line, endpoint);
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new GatewayConnectException("Gateway ticket bootstrap failed", e);
        }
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
