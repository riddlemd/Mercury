using System.Text.Json.Nodes;

namespace Mercury.Core.Gateway;

/// <summary>No connection could be made; nothing was sent.</summary>
public class GatewayConnectException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>A remote gateway refused the credentials (a 401/403, a 4401 close, or an access proxy's sign-in page).
/// Never retried: the person has to fix the token or headers.</summary>
public sealed class GatewayAuthException(string message, Exception? inner = null) : GatewayConnectException(message, inner);

/// <summary>The connection dropped; a request in flight has an unknown outcome.</summary>
public sealed class GatewayDisconnectedException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The gateway answered a request with a JSON-RPC error.</summary>
public sealed class GatewayRpcException(string method, int? code, string reason, JsonNode? data = null)
    : Exception($"{method}: {reason}" + (data?["fields"] is { } fields ? $" {fields.ToJsonString()}" : ""))
{
    /// <summary>The error's <c>data</c> member: <c>reason</c>, and <c>fields</c> on <c>invalid_params</c>.</summary>
    public JsonNode? ErrorData { get; } = data;

    public string Method { get; } = method;
    public int? Code { get; } = code;
    public string Reason { get; } = reason;

    /// <summary>The gateway predates this method.</summary>
    public bool UnknownMethod => Code == -32601 || Reason == "unknown_method";
}
