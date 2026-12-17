using System.Text.Json.Nodes;
using Mercury.Core.Gateway;

namespace Mercury.Core.Sessions;

/// <summary>An exported chat: the gateway's rendering and the file name it suggests.</summary>
public sealed record SessionExport(string FileName, string Content);

/// <summary>
/// The chat actions menu's gateway half, for any listed chat whether or not it is open: pin, unread, rename,
/// archive, delete and branch as fenced <c>session.mutate</c> operations, and export as <c>session.export</c>.
/// A chat that is not open has no fences in hand, so each mutation first reads them from the owner's
/// <c>mutation-snapshot</c> route, as the reference client does.
/// </summary>
public sealed class SessionActions(IGatewayRpc rpc, Func<string, string, CancellationToken, Task<JsonNode?>> getJson)
{
    /// <summary>The profile the gateway ticket was minted for: requests for it carry no profile selector.</summary>
    public const string LaunchProfile = "default";

    public Task SetPinnedAsync(string profile, string id, bool pinned) =>
        MutateAsync(profile, id, "sidebar", new JsonObject { ["pinned"] = pinned });

    public Task SetUnreadAsync(string profile, string id, bool unread) =>
        MutateAsync(profile, id, "sidebar", new JsonObject { ["unread"] = unread });

    /// <summary>An archived chat is unpinned with it, so it leaves the pinned group too.</summary>
    public Task SetArchivedAsync(string profile, string id, bool archived) =>
        MutateAsync(profile, id, "sidebar", archived
            ? new JsonObject { ["archived"] = true, ["pinned"] = false }
            : new JsonObject { ["archived"] = false });

    /// <summary>An empty title clears the user's title, so the gateway's own name comes back.</summary>
    public Task RenameAsync(string profile, string id, string title) =>
        MutateAsync(profile, id, "rename", new JsonObject { ["title"] = title.Trim() });

    public Task DeleteAsync(string profile, string id) => MutateAsync(profile, id, "delete", []);

    /// <summary>Copies the whole chat into a new one and returns the new chat's id.</summary>
    public async Task<string> BranchAsync(string profile, string id)
    {
        var receipt = await MutateAsync(profile, id, "branch", []).ConfigureAwait(false);
        return receipt?["branched_session_id"] is JsonValue v && v.TryGetValue<string>(out var branched) && branched.Length > 0
            ? branched
            : throw new GatewayRpcException("session.mutate", null, "branch_without_session");
    }

    /// <summary>The chat rendered as markdown, ready to save; nothing is written on the gateway's host.</summary>
    public async Task<SessionExport> ExportAsync(string profile, string id)
    {
        var result = await rpc.RequestAsync("session.export", Scoped(profile, new JsonObject
        {
            ["session_id"] = id, ["format"] = "md",
        })).ConfigureAwait(false);
        var name = Str(result, "filename") ?? $"hermes-{id}.md";
        return new SessionExport(Path.GetFileName(name), Str(result, "content") ?? "");
    }

    private async Task<JsonNode?> MutateAsync(string profile, string id, string operation, JsonObject payload)
    {
        var snapshot = await getJson(profile, $"/api/sessions/{Uri.EscapeDataString(id)}/mutation-snapshot", CancellationToken.None).ConfigureAwait(false);
        var request = new JsonObject
        {
            ["session_id"] = id, ["request_id"] = Guid.NewGuid().ToString(), ["operation"] = operation,
            ["expected_revision"] = JsonNumber.Long(snapshot?["runtime_revision"]) ?? 0, ["payload"] = payload,
        };
        // Metadata needs only the revision; a generation in hand still fences the rest against a turn moving on.
        if (JsonNumber.Long(snapshot?["runtime_generation"]) is { } generation) request["expected_generation"] = generation;
        return await rpc.RequestAsync("session.mutate", Scoped(profile, request), TimeSpan.FromMinutes(1)).ConfigureAwait(false);
    }

    private static JsonObject Scoped(string profile, JsonObject p)
    {
        if (profile != LaunchProfile) p["profile"] = profile;
        return p;
    }

    private static string? Str(JsonNode? o, string key) =>
        o?[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
}
