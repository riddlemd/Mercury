using System.Text.Json.Nodes;

namespace Mercury.Core.Gateway;

/// <summary>A request the gateway sent this client (JSON-RPC with an id): it waits for one answer or a decline.</summary>
public sealed record GatewayServerRequest(JsonNode Id, string Method, JsonObject Params)
{
    /// <summary>"No window here shows this session": a decline, so another attached window gets to answer.</summary>
    public const int NotShownCode = 4404;

    /// <summary>The methods a person answers; anything else this client has no handler for.</summary>
    public static bool AsksAPerson(string method) => method is "approval" or "clarify" or "sudo" or "secret"
        or "vault.unlock_prompt" or "vault.save_login" or "vault.code";

    /// <summary>The window-owned bridges the agent's preview tools use (<c>drive_preview</c>/<c>annotate_preview</c> act, <c>desktop_preview</c> read):
    /// only the window showing the chat answers; any other declines with <see cref="NotShownCode"/> so the gateway can tell
    /// the agent that no window shows the chat instead of waiting out its deadline.</summary>
    public static bool IsWindowBridge(string method) => method is "preview.act" or "preview.read";

    public string? SessionId => Params["session_id"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
