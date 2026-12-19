using System.Text.Json.Nodes;

namespace Mercury.Core.Gateway;

/// <summary>The request half of a gateway connection; what chat sessions need, so tests can script it.</summary>
public interface IGatewayRpc
{
    Task<JsonNode?> RequestAsync(string method, JsonObject? parameters = null, TimeSpan? timeout = null, CancellationToken ct = default);

    /// <summary>Answers a request the gateway sent this client (an approval or clarify frame) with its result.</summary>
    Task AnswerServerRequestAsync(JsonNode id, JsonObject result) => Task.CompletedTask;

    /// <summary>Declines a request the gateway sent this client (a window that doesn't show the chat answers 4404).</summary>
    Task DeclineServerRequestAsync(JsonNode id, int code, string message) => Task.CompletedTask;
}
