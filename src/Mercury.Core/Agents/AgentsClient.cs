using System.Text.Json.Nodes;
using Mercury.Core.Gateway;

namespace Mercury.Core.Agents;

/// <summary>
/// One machine's agent management: the dashboard REST routes the reference client's agent pages use, plus the two
/// socket methods with no REST twin (<c>plugins.manage</c>, <c>profiles.configure</c> for appearance). Every per-agent
/// route names the agent in <c>?profile=</c>; on this device the request's ticket is also minted for that agent's home.
/// </summary>
public sealed class AgentsClient(IRestClient http, IGatewayRpc rpc, bool local)
{
    private readonly Dictionary<string, string> _homes = new(StringComparer.Ordinal);

    // A remote has one credential for every agent; here each agent's routes need a ticket for its own home.
    private string? Home(string profile) => local && _homes.TryGetValue(profile, out var home) ? home : null;

    private static string Q(string profile) => $"profile={Uri.EscapeDataString(profile)}";

    private static string P(string name) => Uri.EscapeDataString(name);

    public async Task<AgentDirectory> ListAsync(CancellationToken ct = default)
    {
        var directory = AgentParse.Directory((await http.GetAsync("/api/profiles", null, ct: ct).ConfigureAwait(false)).Body);
        lock (_homes)
            foreach (var agent in directory.Agents) _homes[agent.Name] = agent.Path;
        return directory;
    }

    /// <summary>Creates (or, with <paramref name="cloneFrom"/>, duplicates) an agent. Slow: the gateway seeds skills.</summary>
    public async Task<string?> CreateAsync(string name, string? cloneFrom, string? soul, CancellationToken ct = default)
    {
        var body = new JsonObject { ["name"] = name, ["clone_from"] = cloneFrom };
        if (!string.IsNullOrWhiteSpace(soul)) body["soul"] = soul;
        var result = await http.SendAsync(HttpMethod.Post, "/api/profiles", body, null, ct).ConfigureAwait(false);
        // An older gateway ignores "soul" on create (and doesn't report soul_set); the reference client then writes it separately.
        var soulSet = result?["soul_set"] is JsonValue set && set.GetValueKind() == System.Text.Json.JsonValueKind.True;
        if (!string.IsNullOrWhiteSpace(soul) && !soulSet) await SaveSoulAsync(name, soul, ct).ConfigureAwait(false);
        return AgentParse.Str(result as JsonObject, "path");
    }

    /// <summary>Renames an agent's id; for the default agent <paramref name="newName"/> is its display name (its id stays).
    /// On this device the request rides a registry ticket minted for that agent's home.</summary>
    public Task RenameAsync(string name, string newName, CancellationToken ct = default) =>
        http.SendAsync(HttpMethod.Patch, $"/api/profiles/{P(name)}", new JsonObject { ["new_name"] = newName }, Home(name), ct);

    public Task DeleteAsync(string name, CancellationToken ct = default) =>
        name == "default" ? throw new InvalidOperationException("The default agent cannot be deleted.")
            : http.SendAsync(HttpMethod.Delete, $"/api/profiles/{P(name)}", null, Home(name), ct);

    public async Task<(string Content, bool Exists)> GetSoulAsync(string name, CancellationToken ct = default)
    {
        var body = (await http.GetAsync($"/api/profiles/{P(name)}/soul", Home(name), ct: ct).ConfigureAwait(false)).Body;
        return (body?["content"]?.ToString() ?? "", body?["exists"] is JsonValue e && e.GetValueKind() == System.Text.Json.JsonValueKind.True);
    }

    public Task SaveSoulAsync(string name, string content, CancellationToken ct = default) =>
        http.SendAsync(HttpMethod.Put, $"/api/profiles/{P(name)}/soul", new JsonObject { ["content"] = content }, Home(name), ct);

    public async Task<AgentSettings> GetSettingsAsync(string profile, CancellationToken ct = default) =>
        AgentParse.Settings((await http.GetAsync($"/api/config?{Q(profile)}", Home(profile), ct: ct).ConfigureAwait(false)).Body);

    /// <summary>Saves config fields. The gateway deep-merges the body over the file, so only the changed keys are sent
    /// (dotted <paramref name="path"/>, e.g. <c>approvals.mode</c>).</summary>
    public Task SetConfigAsync(string profile, string path, JsonNode? value, CancellationToken ct = default) =>
        http.SendAsync(HttpMethod.Put, $"/api/config?{Q(profile)}", new JsonObject { ["config"] = Nest(path, value) }, Home(profile), ct);

    /// <summary>Saves several config fields in one write (<see cref="Settings.ConfigPatch"/>), e.g. both auto-archive keys.</summary>
    public Task PatchConfigAsync(string profile, JsonObject patch, CancellationToken ct = default) =>
        http.SendAsync(HttpMethod.Put, $"/api/config?{Q(profile)}", new JsonObject { ["config"] = patch }, Home(profile), ct);

    /// <summary>The Settings page's Hermes-owned fields of one agent (the record itself is dropped after parsing).</summary>
    public async Task<Settings.HermesSettings> GetHermesSettingsAsync(string profile, CancellationToken ct = default) =>
        Settings.HermesSettings.Parse((await http.GetAsync($"/api/config?{Q(profile)}", Home(profile), ct: ct).ConfigureAwait(false)).Body);

    /// <summary>The auxiliary model one task uses (<c>GET /api/model/auxiliary</c>): "Auto" while it follows the main
    /// route, else the model and provider.</summary>
    public async Task<string> AuxiliaryModelAsync(string profile, string task, CancellationToken ct = default)
    {
        var body = (await http.GetAsync($"/api/model/auxiliary?{Q(profile)}", Home(profile), ct: ct).ConfigureAwait(false)).Body;
        var row = (body?["tasks"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(t => AgentParse.Str(t, "task") == task);
        var provider = AgentParse.Str(row, "provider")?.Trim() ?? "";
        var model = AgentParse.Str(row, "model")?.Trim() ?? "";
        return provider is "" or "auto" or "main" || model.Length == 0 ? "Auto" : $"{model} · {provider}";
    }

    /// <summary>The Hermes version the machine runs (<c>GET /api/status</c>, its public liveness probe).</summary>
    public async Task<string?> VersionAsync(CancellationToken ct = default) =>
        AgentParse.Str((await http.GetAsync("/api/status", null, ct: ct).ConfigureAwait(false)).Body as JsonObject, "version");

    internal static JsonObject Nest(string path, JsonNode? value)
    {
        var keys = path.Split('.');
        JsonNode? node = value;
        for (var i = keys.Length - 1; i >= 0; i--) node = new JsonObject { [keys[i]] = node };
        return (JsonObject)node!;
    }

    public async Task<IReadOnlyList<ModelProvider>> ModelOptionsAsync(string profile, CancellationToken ct = default) =>
        AgentParse.ModelOptions((await http.GetAsync($"/api/model/options?explicit_only=1&{Q(profile)}", Home(profile), ct: ct).ConfigureAwait(false)).Body);

    public async Task<ModelChange> SetModelAsync(string profile, string provider, string model, bool confirmed = false, CancellationToken ct = default)
    {
        var body = new JsonObject { ["scope"] = "main", ["provider"] = provider, ["model"] = model };
        if (confirmed) body["confirm_expensive_model"] = true;
        var result = await http.SendAsync(HttpMethod.Post, $"/api/model/set?{Q(profile)}", body, Home(profile), ct).ConfigureAwait(false) as JsonObject;
        var confirm = result?["confirm_required"] is JsonValue c && c.GetValueKind() == System.Text.Json.JsonValueKind.True;
        return new ModelChange(!confirm, confirm, AgentParse.Str(result, "confirm_message"));
    }

    public async Task<IReadOnlyList<SkillRow>> SkillsAsync(string profile, CancellationToken ct = default) =>
        AgentParse.Skills((await http.GetAsync($"/api/skills?{Q(profile)}", Home(profile), ct: ct).ConfigureAwait(false)).Body);

    public Task SetSkillAsync(string profile, string skill, bool enabled, CancellationToken ct = default) =>
        http.SendAsync(HttpMethod.Put, $"/api/skills/toggle?{Q(profile)}", new JsonObject { ["name"] = skill, ["enabled"] = enabled, ["profile"] = profile }, Home(profile), ct);

    public async Task<IReadOnlyList<ToolsetRow>> ToolsetsAsync(string profile, CancellationToken ct = default) =>
        AgentParse.Toolsets((await http.GetAsync($"/api/tools/toolsets?{Q(profile)}", Home(profile), ct: ct).ConfigureAwait(false)).Body);

    public Task SetToolsetAsync(string profile, string toolset, bool enabled, CancellationToken ct = default) =>
        http.SendAsync(HttpMethod.Put, $"/api/tools/toolsets/{P(toolset)}?{Q(profile)}", new JsonObject { ["enabled"] = enabled, ["profile"] = profile }, Home(profile), ct);

    public async Task<IReadOnlyList<RoutineRow>> RoutinesAsync(string profile, CancellationToken ct = default) =>
        AgentParse.Routines((await http.GetAsync($"/api/cron/jobs?{Q(profile)}", Home(profile), ct: ct).ConfigureAwait(false)).Body);

    /// <summary>Pauses, resumes or runs a routine now (<c>pause</c>, <c>resume</c>, <c>trigger</c>).</summary>
    public Task RoutineActionAsync(string profile, string id, string action, CancellationToken ct = default) =>
        action is "pause" or "resume" or "trigger"
            ? http.SendAsync(HttpMethod.Post, $"/api/cron/jobs/{P(id)}/{action}?{Q(profile)}", new JsonObject(), Home(profile), ct)
            : throw new ArgumentOutOfRangeException(nameof(action));

    public Task DeleteRoutineAsync(string profile, string id, CancellationToken ct = default) =>
        http.SendAsync(HttpMethod.Delete, $"/api/cron/jobs/{P(id)}?{Q(profile)}", null, Home(profile), ct);

    public async Task<IReadOnlyList<ChatAppRow>> ChatAppsAsync(string profile, CancellationToken ct = default) =>
        AgentParse.ChatApps((await http.GetAsync($"/api/messaging/platforms?{Q(profile)}", Home(profile), ct: ct).ConfigureAwait(false)).Body);

    public async Task<IReadOnlyList<PluginRow>> PluginsAsync(string profile, CancellationToken ct = default) =>
        AgentParse.Plugins(await rpc.RequestAsync("plugins.manage", new JsonObject { ["action"] = "list", ["profile"] = profile }, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false));

    /// <summary>Turns a plugin on or off; true when the agent's gateway must restart for it to take effect.</summary>
    public async Task<bool> SetPluginAsync(string profile, string key, bool enabled, CancellationToken ct = default)
    {
        var result = await rpc.RequestAsync("plugins.manage", new JsonObject { ["action"] = "toggle", ["key"] = key, ["enable"] = enabled, ["profile"] = profile },
            TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
        return result?["restart_required"] is JsonValue r && r.GetValueKind() == System.Text.Json.JsonValueKind.True;
    }

    /// <summary>Sets the agent's color in its shared appearance (<c>ui_meta['hermes-bots']</c>), as the reference client
    /// does: read the current block and its revision, merge, write with that revision, retry on a conflict.</summary>
    public async Task SetColorAsync(string name, string color, CancellationToken ct = default)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var list = await rpc.RequestAsync("profiles.list", new JsonObject { ["include_sessions"] = false }, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
            var row = (list?["profiles"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(p => AgentParse.Str(p, "name") == name)
                ?? throw new GatewayRpcException("profiles.list", null, "agent_not_found");
            var meta = (row["ui_meta"]?["hermes-bots"] as JsonObject)?.DeepClone() as JsonObject ?? [];
            // Chat, image and pet ride their own assets and are never written back through the metadata.
            foreach (var key in new[] { "chat", "image", "pet" }) meta.Remove(key);
            meta["color"] = color;
            meta["custom"] = true;
            var revision = JsonNumber.Long(row["ui_meta_revisions"]?["hermes-bots"]) ?? 0;
            var result = await rpc.RequestAsync("profiles.configure", new JsonObject
            {
                ["name"] = name,
                ["ui_meta"] = new JsonObject { ["hermes-bots"] = meta },
                ["ui_meta_expected_revisions"] = new JsonObject { ["hermes-bots"] = revision },
            }, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            if (result?["applied"]?["ui_meta_conflicts"] is not JsonArray { Count: > 0 } and not JsonObject { Count: > 0 }) return;
        }
        throw new GatewayRpcException("profiles.configure", null, "The agent appearance could not be saved.");
    }
}
