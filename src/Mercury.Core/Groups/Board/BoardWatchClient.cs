using System.Text.Json.Nodes;
using Mercury.Core.Agents;
using Mercury.Core.Gateway;
using Mercury.Core.Groups.Store;

namespace Mercury.Core.Groups.Board;

/// <summary>
/// One machine's routes a board watch uses, through the REST client Mercury already holds for it (a remote's token client,
/// or this device's ticket client). Every per-agent route names the agent in <c>?profile=</c> (the cron routes refuse a
/// ticket caller without it), and on this device each request's ticket is minted for that agent's home (read from
/// <c>GET /api/profiles</c> first), as <see cref="AgentsClient"/> does. Routes and file:line in
/// <c>docs/board-watch-protocol.md</c>.
/// </summary>
public sealed class BoardWatchClient(IRestClient http, bool local)
{
    private readonly Dictionary<string, string> _homes = new(StringComparer.Ordinal);

    public IRestClient Rest => http;

    public bool Local => local;

    private static string Q(string profile) => $"profile={Uri.EscapeDataString(profile)}";

    private static string P(string path) => Uri.EscapeDataString(path);

    /// <summary>The agent's home folder on its machine (its <c>/api/profiles</c> path).</summary>
    public async Task<string> HomeAsync(string profile, CancellationToken ct = default)
    {
        lock (_homes) if (_homes.TryGetValue(profile, out var known)) return known;
        var directory = AgentParse.Directory((await http.GetAsync("/api/profiles", null, ct: ct).ConfigureAwait(false)).Body);
        lock (_homes)
        {
            foreach (var agent in directory.Agents) if (agent.Path is { Length: > 0 } p) _homes[agent.Name] = p;
            return _homes.TryGetValue(profile, out var home) ? home : throw new MachineFilesException($"no agent '{profile}' on that machine");
        }
    }

    // The ticket's home: the agent's own on this device; a remote's token covers every agent.
    private async Task<string?> TicketAsync(string profile, CancellationToken ct) => local ? await HomeAsync(profile, ct).ConfigureAwait(false) : null;

    public async Task<string> ScriptsDirAsync(string profile, CancellationToken ct = default) => StorePaths.Join(await HomeAsync(profile, ct).ConfigureAwait(false), "scripts");

    public async Task<string> ScriptPathAsync(string profile, CancellationToken ct = default) =>
        StorePaths.Join(await ScriptsDirAsync(profile, ct).ConfigureAwait(false), BoardNames.AgentScriptFile);

    public async Task<string> LegacyScriptPathAsync(string profile, string groupId, CancellationToken ct = default) =>
        StorePaths.Join(await ScriptsDirAsync(profile, ct).ConfigureAwait(false), BoardNames.LegacyScriptFile(groupId));

    // ---- files ----

    public async Task<bool> FolderExistsAsync(string profile, string path, CancellationToken ct = default)
    {
        var body = (await http.GetAsync($"/api/fs/list?path={P(path)}", await TicketAsync(profile, ct).ConfigureAwait(false), ct: ct).ConfigureAwait(false)).Body;
        var error = body?["error"]?.ToString();
        if (error is "ENOENT" or "ENOTDIR") return false;
        if (error is { Length: > 0 }) throw new MachineFilesException($"couldn't list the scripts folder: {error}");
        return true;
    }

    /// <summary>The file's text, or null when there is none.</summary>
    public async Task<string?> ReadTextAsync(string profile, string path, CancellationToken ct = default)
    {
        try
        {
            var body = (await http.GetAsync($"/api/fs/read-text?path={P(path)}", await TicketAsync(profile, ct).ConfigureAwait(false), ct: ct).ConfigureAwait(false)).Body;
            return body?["text"]?.ToString() ?? "";
        }
        catch (GatewayRpcException e) when (e.Code == 404) { return null; }
    }

    public async Task MkdirAsync(string profile, string path, CancellationToken ct = default) =>
        await http.SendAsync(HttpMethod.Post, "/api/files/mkdir", new JsonObject { ["path"] = path }, await TicketAsync(profile, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    public async Task WriteTextAsync(string profile, string path, string content, CancellationToken ct = default) =>
        await http.SendAsync(HttpMethod.Post, "/api/fs/write-text", new JsonObject { ["path"] = path, ["content"] = content }, await TicketAsync(profile, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    public async Task DeleteFileAsync(string profile, string path, CancellationToken ct = default)
    {
        try { await http.SendAsync(HttpMethod.Delete, "/api/files", new JsonObject { ["path"] = path, ["recursive"] = false }, await TicketAsync(profile, ct).ConfigureAwait(false), ct).ConfigureAwait(false); }
        catch (GatewayRpcException e) when (e.Code == 404) { }
    }

    // ---- env (.env of the agent) ----

    /// <summary>Which of <paramref name="names"/> are set in the agent's <c>.env</c> (values are never read).</summary>
    public async Task<IReadOnlySet<string>> EnvSetAsync(string profile, IEnumerable<string> names, CancellationToken ct = default)
    {
        var body = (await http.GetAsync($"/api/env?{Q(profile)}", await TicketAsync(profile, ct).ConfigureAwait(false), ct: ct).ConfigureAwait(false)).Body as JsonObject;
        return names.Where(n => body?[n]?["is_set"] is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.True).ToHashSet(StringComparer.Ordinal);
    }

    public async Task SetEnvAsync(string profile, string key, string value, CancellationToken ct = default) =>
        await http.SendAsync(HttpMethod.Put, $"/api/env?{Q(profile)}", new JsonObject { ["key"] = key, ["value"] = value, ["profile"] = profile }, await TicketAsync(profile, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    public async Task RemoveEnvAsync(string profile, string key, CancellationToken ct = default)
    {
        try { await http.SendAsync(HttpMethod.Delete, $"/api/env?{Q(profile)}", new JsonObject { ["key"] = key, ["profile"] = profile }, await TicketAsync(profile, ct).ConfigureAwait(false), ct).ConfigureAwait(false); }
        catch (GatewayRpcException e) when (e.Code == 404) { }
    }

    // ---- config: terminal.env_passthrough ----

    /// <summary>The agent's <c>terminal.env_passthrough</c> list as it is now.</summary>
    public async Task<IReadOnlyList<string>> PassthroughAsync(string profile, CancellationToken ct = default)
    {
        var body = (await http.GetAsync($"/api/config?{Q(profile)}", await TicketAsync(profile, ct).ConfigureAwait(false), ct: ct).ConfigureAwait(false)).Body;
        return body?["terminal"]?["env_passthrough"] switch
        {
            JsonArray items => [.. items.Select(i => i?.ToString() ?? "").Where(i => i.Length > 0)],
            JsonValue one when one.ToString() is { Length: > 0 } s => [.. s.Split(',').Select(p => p.Trim()).Where(p => p.Length > 0)],
            _ => [],
        };
    }

    /// <summary>Writes the whole list (the config route deep-merges maps but replaces a list, so the full list is sent).</summary>
    public async Task SetPassthroughAsync(string profile, IReadOnlyList<string> names, CancellationToken ct = default) =>
        await http.SendAsync(HttpMethod.Put, $"/api/config?{Q(profile)}",
            new JsonObject { ["config"] = new JsonObject { ["terminal"] = new JsonObject { ["env_passthrough"] = new JsonArray([.. names.Select(n => (JsonNode)JsonValue.Create(n)!)]) } } },
            await TicketAsync(profile, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    // ---- cron ----

    /// <summary>The agent's job named <paramref name="name"/>, or null.</summary>
    public async Task<JsonObject?> FindJobAsync(string profile, string name, CancellationToken ct = default)
    {
        var body = (await http.GetAsync($"/api/cron/jobs?{Q(profile)}", await TicketAsync(profile, ct).ConfigureAwait(false), ct: ct).ConfigureAwait(false)).Body;
        var jobs = body as JsonArray ?? body?["jobs"] as JsonArray ?? [];
        return jobs.OfType<JsonObject>().FirstOrDefault(j => j["name"]?.ToString() == name);
    }

    /// <summary>Creates the job and returns its id.</summary>
    public async Task<string> CreateJobAsync(string profile, JsonObject body, CancellationToken ct = default)
    {
        var made = await http.SendAsync(HttpMethod.Post, $"/api/cron/jobs?{Q(profile)}", body, await TicketAsync(profile, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        return (made?["id"] ?? made?["job"]?["id"])?.ToString() is { Length: > 0 } id ? id : throw new MachineFilesException("the machine created the job but didn't say its id");
    }

    public async Task UpdateJobAsync(string profile, string id, JsonObject updates, CancellationToken ct = default) =>
        await http.SendAsync(HttpMethod.Put, $"/api/cron/jobs/{P(id)}?{Q(profile)}", new JsonObject { ["updates"] = updates }, await TicketAsync(profile, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    public async Task DeleteJobAsync(string profile, string id, CancellationToken ct = default)
    {
        try { await http.SendAsync(HttpMethod.Delete, $"/api/cron/jobs/{P(id)}?{Q(profile)}", null, await TicketAsync(profile, ct).ConfigureAwait(false), ct).ConfigureAwait(false); }
        catch (GatewayRpcException e) when (e.Code == 404) { }
    }
}
