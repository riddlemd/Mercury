using System.Text.Json.Serialization;

namespace Mercury.Core.Gateway;

/// <summary>A local gateway owner as <c>hermes gateway ensure --json</c> reports it.</summary>
public sealed record GatewayEndpoint
{
    [JsonPropertyName("api_origin")] public required string ApiOrigin { get; init; }
    [JsonPropertyName("instance_id")] public required string InstanceId { get; init; }
    [JsonPropertyName("profile_id")] public required string ProfileId { get; init; }
    [JsonPropertyName("control_home")] public string? ControlHome { get; init; }
    [JsonPropertyName("runtime_protocol")] public int RuntimeProtocol { get; init; }
    [JsonPropertyName("capabilities")] public IReadOnlyList<string> Capabilities { get; init; } = [];
    [JsonPropertyName("code_sha")] public string? CodeSha { get; init; }

    /// <summary>
    /// Throws unless this is a loopback, bare-origin, session-authority endpoint: the ticket a socket
    /// mints for it is a credential, so it must only ever be presented to this machine.
    /// </summary>
    public void AssertLocal()
    {
        if (!Uri.TryCreate(ApiOrigin, UriKind.Absolute, out var origin)
            || origin.Scheme is not ("http" or "https")
            || origin.Host is not ("127.0.0.1" or "[::1]")
            || !ApiOrigin.Contains($"//{origin.Host}:{origin.Port}", StringComparison.Ordinal)
            || origin.AbsolutePath != "/" || origin.Query.Length > 0 || origin.UserInfo.Length > 0
            || RuntimeProtocol != 1 || string.IsNullOrEmpty(InstanceId) || string.IsNullOrEmpty(ProfileId)
            || !Capabilities.Contains("session-authority-v1"))
            throw new GatewayConnectException("Invalid local gateway endpoint");
    }

    /// <summary>The owner's WebSocket URL.</summary>
    public Uri WebSocketUri => new(ApiOrigin.Replace("https:", "wss:", StringComparison.Ordinal)
        .Replace("http:", "ws:", StringComparison.Ordinal).TrimEnd('/') + "/api/ws");
}

/// <summary>The whole <c>gateway ensure --json</c> answer.</summary>
public sealed record GatewayEnsureResult
{
    [JsonPropertyName("state")] public string? State { get; init; }
    [JsonPropertyName("reason_code")] public string? ReasonCode { get; init; }
    [JsonPropertyName("detail")] public string? Detail { get; init; }
    [JsonPropertyName("endpoint")] public GatewayEndpoint? Endpoint { get; init; }

    /// <summary>A restart's after-turn wait still hands out its endpoint and is attachable.</summary>
    public bool Attachable => Endpoint is not null
        && (State == "ready" || State == "draining" && ReasonCode == "restart_wait");
}
