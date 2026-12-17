using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mercury.Core.Gateway;

/// <summary>
/// A gateway notification: <c>{"method":"event","params":{"type":...,"session_id":...,"payload":...,"seq":...}}</c>.
/// Session-scoped events carry replay stamps beside the payload; <see cref="Params"/> keeps the whole object.
/// </summary>
public sealed record GatewayEvent(string Type, string? SessionId, JsonNode? Payload, JsonObject? Params = null)
{
    /// <summary>Per-session monotonic sequence; events at or below a snapshot's <c>last_sequence</c> are already in it.</summary>
    public long? Seq => Long("seq");

    public long? ExecutionGeneration => Long("execution_generation");

    public long? AuthorityEpoch => Long("authority_epoch");

    public string? ReplayEpoch => Params?["replay_epoch"] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    private long? Long(string key) => JsonNumber.Long(Params?[key]);
}
