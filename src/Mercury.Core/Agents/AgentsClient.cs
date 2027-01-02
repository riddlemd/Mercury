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

    // Callers outside the agent pages (group rules push, add member) reach a soul before anything listed the agents,
    // and a default-home ticket for another profile is refused with profile_scope_mismatch.
    private async Task<string?> HomeAsync(string profile, CancellationToken ct)
    {
        if (!local) return null;
        bool known;
        lock (_homes) known = _homes.ContainsKey(profile);
        if (!known) await ListAsync(ct).ConfigureAwait(false);
        lock (_homes) return Home(profile);
    }

    private static string Q(string profile) => $"profile={Uri.EscapeDataString(profile)}";

    private static string P(string name) => Uri.EscapeDataString(name);

    public async Task<AgentDirectory> ListAsync(CancellationToken ct = default)
    {
        var directory = AgentParse.Directory((await http.GetAsync("/api/profiles", null, ct: ct).ConfigureAwait(false)).Body);
        lock (_homes)
            foreach (var agent in directory.Agents) _homes[agent.Name] = agent.Path;
        return directory;
    }

    /// <summary>The body of <c>POST /api/profiles</c> for a create: the name, the agent to copy (null = blank) and the instructions when given.</summary>
    public static JsonObject CreateBody(string name, string? cloneFrom, string? soul)
    {
        var body = new JsonObject { ["name"] = name, ["clone_from"] = cloneFrom };
        if (!string.IsNullOrWhiteSpace(soul)) body["soul"] = soul;
        return body;
    }

    /// <summary>Creates (or, with <paramref name="cloneFrom"/>, duplicates) an agent. Slow: the gateway seeds skills.</summary>
    public async Task<string?> CreateAsync(string name, string? cloneFrom, string? soul, CancellationToken ct = default, Action<string>? step = null)
    {
        var result = await http.SendAsync(HttpMethod.Post, "/api/profiles", CreateBody(name, cloneFrom, soul), null, ct).ConfigureAwait(false);
        // An older gateway ignores "soul" on create (and doesn't report soul_set); the reference client then writes it separately.
        var soulSet = result?["soul_set"] is JsonValue set && set.GetValueKind() == System.Text.Json.JsonValueKind.True;
        if (!string.IsNullOrWhiteSpace(soul) && !soulSet)
        {
            step?.Invoke("Saving instructions…");
            await SaveSoulAsync(name, soul, ct).ConfigureAwait(false);
        }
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
        var body = (await http.GetAsync($"/api/profiles/{P(name)}/soul", await HomeAsync(name, ct).ConfigureAwait(false), ct: ct).ConfigureAwait(false)).Body;
        return (body?["content"]?.ToString() ?? "", body?["exists"] is JsonValue e && e.GetValueKind() == System.Text.Json.JsonValueKind.True);
    }

    public async Task SaveSoulAsync(string name, string content, CancellationToken ct = default) =>
        await http.SendAsync(HttpMethod.Put, $"/api/profiles/{P(name)}/soul", new JsonObject { ["content"] = content }, await HomeAsync(name, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    /// <summary>The agent page's fields from one read of the agent's config (the record itself, which holds secrets, is
    /// dropped after parsing).</summary>
    public async Task<AgentConfig> GetConfigAsync(string profile, CancellationToken ct = default)
    {
        var body = (await http.GetAsync($"/api/config?{Q(profile)}", Home(profile), ct: ct).ConfigureAwait(false)).Body;
        return new AgentConfig(AgentParse.Settings(body), Settings.HermesSettings.Parse(body));
    }

    /// <summary>Hermes' cap on bot-to-bot messages per exchange for this agent (<see cref="Groups.BotLoopLimit.MaxHops"/>); null when
    /// its Hermes has none or the guard is off. The config record holds secrets: only the one key is kept.</summary>
    public async Task<int?> GetBotLoopMaxHopsAsync(string profile, CancellationToken ct = default) =>
        Groups.BotLoopLimit.MaxHops((await http.GetAsync($"/api/config?{Q(profile)}", Home(profile), ct: ct).ConfigureAwait(false)).Body);

    /// <summary>Saves config fields. The gateway deep-merges the body over the file, so only the changed keys are sent
    /// (dotted <paramref name="path"/>, e.g. <c>approvals.mode</c>).</summary>
    public Task SetConfigAsync(string profile, string path, JsonNode? value, CancellationToken ct = default) =>
        http.SendAsync(HttpMethod.Put, $"/api/config?{Q(profile)}", new JsonObject { ["config"] = Nest(path, value) }, Home(profile), ct);

    /// <summary>Saves several config fields in one write (<see cref="Settings.ConfigPatch"/>), e.g. both auto-archive keys.</summary>
    public Task PatchConfigAsync(string profile, JsonObject patch, CancellationToken ct = default) =>
        http.SendAsync(HttpMethod.Put, $"/api/config?{Q(profile)}", new JsonObject { ["config"] = patch }, Home(profile), ct);


    /// <summary>How the agent's subagents are routed and its model routes (<c>GET /api/delegation/routing</c>). Route keys
    /// arrive as «redacted» previews only.</summary>
    public async Task<RoutingState> RoutingAsync(string profile, CancellationToken ct = default) =>
        ModelRoutes.Parse((await http.GetAsync($"/api/delegation/routing?{Q(profile)}", Home(profile), ct: ct).ConfigureAwait(false)).Body);

    /// <summary>Picks the backend that runs subagents: <c>model_map</c> (Model routes) or <c>default</c>
    /// (<c>PUT /api/delegation/backend</c>; the gateway refuses one that can't run).</summary>
    public Task SetDelegationBackendAsync(string profile, string backend, CancellationToken ct = default) =>
        http.SendAsync(HttpMethod.Put, $"/api/delegation/backend?{Q(profile)}", new JsonObject { ["backend"] = backend }, Home(profile), ct);

    /// <summary>Replaces the whole model routes block at once (<c>PUT /api/delegation/backends/model_map</c>: validated, a
    /// route without a changed key keeps its stored one) and returns what the gateway stored.</summary>
    public async Task<(IReadOnlyList<ModelRoute> Routes, string? Default)> SaveModelRoutesAsync(string profile, IReadOnlyList<ModelRoute> routes, string? def,
        CancellationToken ct = default)
    {
        var answer = await http.SendAsync(HttpMethod.Put, $"/api/delegation/backends/model_map?{Q(profile)}", ModelRoutes.Body(routes, def), Home(profile), ct).ConfigureAwait(false);
        return ModelRoutes.ParseBlock(answer?[RoutingState.Mode]);
    }

    /// <summary>The model route one auxiliary task uses (<c>GET /api/model/auxiliary</c>).</summary>
    public async Task<AuxRoute> AuxiliaryModelAsync(string profile, string task, CancellationToken ct = default)
    {
        var body = (await http.GetAsync($"/api/model/auxiliary?{Q(profile)}", Home(profile), ct: ct).ConfigureAwait(false)).Body;
        var row = (body?["tasks"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(t => AgentParse.Str(t, "task") == task);
        return new AuxRoute(AgentParse.Str(row, "provider")?.Trim() ?? "", AgentParse.Str(row, "model")?.Trim() ?? "");
    }

    /// <summary>Pins one auxiliary task to a provider and model, or back to Auto (<c>provider:"auto"</c>, no model), as
    /// the reference client's Change / Set to main do (<c>POST /api/model/set {scope:"auxiliary", task}</c>). A provider
    /// with its own endpoint sends it as <c>base_url</c>, or the route would bind to the main model's endpoint.</summary>
    public async Task<ModelChange> SetAuxiliaryModelAsync(string profile, string task, string provider, string model, string? baseUrl,
        bool confirmed = false, CancellationToken ct = default)
    {
        var body = new JsonObject { ["scope"] = "auxiliary", ["task"] = task, ["provider"] = provider, ["model"] = model };
        if (!string.IsNullOrWhiteSpace(baseUrl)) body["base_url"] = baseUrl;
        if (confirmed) body["confirm_expensive_model"] = true;
        var result = await http.SendAsync(HttpMethod.Post, $"/api/model/set?{Q(profile)}", body, Home(profile), ct).ConfigureAwait(false) as JsonObject;
        var confirm = result?["confirm_required"] is JsonValue c && c.GetValueKind() == System.Text.Json.JsonValueKind.True;
        return new ModelChange(!confirm, confirm, AgentParse.Str(result, "confirm_message"));
    }

    /// <summary>The agent's archived chats, newest first, read a page at a time (at most <paramref name="max"/>).</summary>
    public async Task<IReadOnlyList<ArchivedChat>> ArchivedChatsAsync(string profile, int max = 500, CancellationToken ct = default)
    {
        const int page = 100;
        var all = new List<ArchivedChat>();
        for (var offset = 0; offset < max; offset += page)
        {
            var body = (await http.GetAsync($"/api/sessions?limit={page}&offset={offset}&archived=only&order=recent&{Q(profile)}", Home(profile), ct: ct).ConfigureAwait(false)).Body;
            var rows = AgentParse.Archived(body);
            all.AddRange(rows.Where(r => all.All(a => a.Id != r.Id)));
            if (rows.Count < page) break;
        }
        return all;
    }

    /// <summary>The agent's newest chats that hold messages, as the Library lists them (at most <paramref name="limit"/>, which the route caps at 100).</summary>
    public async Task<IReadOnlyList<Library.LibrarySession>> RecentChatsAsync(string profile, int limit, CancellationToken ct = default) =>
        Library.LibrarySessions.Parse((await http.GetAsync($"/api/sessions?limit={limit}&offset=0&min_messages=1&archived=exclude&order=recent&{Q(profile)}",
            await HomeAsync(profile, ct).ConfigureAwait(false), ct: ct).ConfigureAwait(false)).Body);

    /// <summary>Pages of stored rows read per chat at most (500 rows each): a chat longer than this is read up to its first 10,000 rows.</summary>
    public const int MaxMessagePages = 20;

    /// <summary>One chat's stored messages, oldest first, compacted rows included (<c>GET /api/sessions/{id}/messages</c>), read a page at a time.</summary>
    public async Task<IReadOnlyList<Chat.ChatMessage>> ChatMessagesAsync(string profile, string sessionId, CancellationToken ct = default)
    {
        const int page = 500;
        var home = await HomeAsync(profile, ct).ConfigureAwait(false);
        var rows = new List<JsonNode?>();
        for (var number = 0; number < MaxMessagePages; number++)
        {
            var body = (await http.GetAsync($"/api/sessions/{P(sessionId)}/messages?limit={page}&offset={number * page}&order=oldest&include_compacted=true&{Q(profile)}", home, ct: ct).ConfigureAwait(false)).Body;
            var got = body?["messages"] as JsonArray ?? [];
            rows.AddRange(got);
            if (got.Count < page) break;
        }
        return Library.RestTranscript.Build(rows);
    }

    public async Task<IReadOnlyList<EnvKey>> EnvKeysAsync(string profile, CancellationToken ct = default) =>
        AgentParse.EnvKeys((await http.GetAsync($"/api/env?{Q(profile)}", Home(profile), ct: ct).ConfigureAwait(false)).Body);

    /// <summary>Saves one key to the agent's <c>.env</c> (<c>PUT /api/env</c>); the gateway also updates any config copy
    /// of the old value.</summary>
    public Task SetEnvAsync(string profile, string key, string value, CancellationToken ct = default) =>
        http.SendAsync(HttpMethod.Put, $"/api/env?{Q(profile)}", new JsonObject { ["key"] = key, ["value"] = value, ["profile"] = profile }, Home(profile), ct);

    public Task RemoveEnvAsync(string profile, string key, CancellationToken ct = default) =>
        http.SendAsync(HttpMethod.Delete, $"/api/env?{Q(profile)}", new JsonObject { ["key"] = key, ["profile"] = profile }, Home(profile), ct);

    public async Task<IReadOnlyList<OAuthProvider>> OAuthProvidersAsync(string profile, CancellationToken ct = default) =>
        AgentParse.OAuthProviders((await http.GetAsync($"/api/providers/oauth?{Q(profile)}", Home(profile), ct: ct).ConfigureAwait(false)).Body);

    public async Task<OAuthStart> StartOAuthAsync(string profile, string provider, CancellationToken ct = default) =>
        AgentParse.OAuthStarted(await http.SendAsync(HttpMethod.Post, $"/api/providers/oauth/{P(provider)}/start?{Q(profile)}", new JsonObject(), Home(profile), ct).ConfigureAwait(false));

    /// <summary>A pasted code (or callback address) for a sign-in that asks for one (<c>pkce</c>).</summary>
    public Task SubmitOAuthAsync(string profile, string provider, string session, string code, CancellationToken ct = default) =>
        http.SendAsync(HttpMethod.Post, $"/api/providers/oauth/{P(provider)}/submit?{Q(profile)}", new JsonObject { ["session_id"] = session, ["code"] = code.Trim() }, Home(profile), ct);

    public async Task<OAuthPoll> PollOAuthAsync(string profile, string provider, string session, CancellationToken ct = default) =>
        AgentParse.OAuthPolled((await http.GetAsync($"/api/providers/oauth/{P(provider)}/poll/{P(session)}?{Q(profile)}", Home(profile), ct: ct).ConfigureAwait(false)).Body);

    public Task CancelOAuthAsync(string profile, string session, CancellationToken ct = default) =>
        http.SendAsync(HttpMethod.Delete, $"/api/providers/oauth/sessions/{P(session)}?{Q(profile)}", null, Home(profile), ct);

    /// <summary>The agent's own credential pool (<c>GET /api/credentials/pool</c>): every provider's sign-ins and keys, one row each.</summary>
    public async Task<JsonNode?> CredentialPoolAsync(string profile, CancellationToken ct = default) =>
        (await http.GetAsync($"/api/credentials/pool?{Q(profile)}", await HomeAsync(profile, ct).ConfigureAwait(false), ct: ct).ConfigureAwait(false)).Body;

    /// <summary>Removes one pool row by its 1-based index (<c>DELETE /api/credentials/pool/{provider}/{index}</c>). Indexes shift after a removal: list again before the next one.</summary>
    public async Task RemoveCredentialAsync(string profile, string provider, int index, CancellationToken ct = default) =>
        await http.SendAsync(HttpMethod.Delete, $"/api/credentials/pool/{P(provider)}/{index}?{Q(profile)}", null, await HomeAsync(profile, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    public Task SignOutAsync(string profile, string provider, CancellationToken ct = default) =>
        http.SendAsync(HttpMethod.Delete, $"/api/providers/oauth/{P(provider)}?{Q(profile)}", null, Home(profile), ct);

    public async Task<IReadOnlyList<McpServer>> McpServersAsync(string profile, CancellationToken ct = default) =>
        AgentParse.McpServers((await http.GetAsync($"/api/mcp/servers?{Q(profile)}", Home(profile), ct: ct).ConfigureAwait(false)).Body);

    public Task SetMcpEnabledAsync(string profile, string name, bool enabled, CancellationToken ct = default) =>
        http.SendAsync(HttpMethod.Put, $"/api/mcp/servers/{P(name)}/enabled?{Q(profile)}", new JsonObject { ["enabled"] = enabled, ["profile"] = profile }, Home(profile), ct);

    public Task RemoveMcpAsync(string profile, string name, CancellationToken ct = default) =>
        http.SendAsync(HttpMethod.Delete, $"/api/mcp/servers/{P(name)}?{Q(profile)}", null, Home(profile), ct);

    /// <summary>Adds an MCP server: an address (http) or a command line (stdio, split on spaces into command + args).</summary>
    public Task AddMcpAsync(string profile, string name, string target, CancellationToken ct = default)
    {
        var body = new JsonObject { ["name"] = name.Trim(), ["profile"] = profile };
        var text = target.Trim();
        if (Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https") body["url"] = text;
        else
        {
            var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) throw new Settings.SettingInputException("Enter an address (https://…) or a command.");
            body["command"] = parts[0];
            body["args"] = new JsonArray([.. parts.Skip(1).Select(a => (JsonNode)JsonValue.Create(a)!)]);
        }
        return http.SendAsync(HttpMethod.Post, $"/api/mcp/servers?{Q(profile)}", body, Home(profile), ct);
    }

    public async Task<IReadOnlyList<ToolProviderSetup>> ToolsetSetupAsync(string profile, string toolset, CancellationToken ct = default) =>
        AgentParse.ToolsetSetup((await http.GetAsync($"/api/tools/toolsets/{P(toolset)}/config?{Q(profile)}", Home(profile), ct: ct).ConfigureAwait(false)).Body);

    public Task SetToolsetProviderAsync(string profile, string toolset, string provider, CancellationToken ct = default) =>
        http.SendAsync(HttpMethod.Put, $"/api/tools/toolsets/{P(toolset)}/provider?{Q(profile)}", new JsonObject { ["provider"] = provider, ["profile"] = profile }, Home(profile), ct);

    /// <summary>Saves a toolset's keys; a blank value leaves that key as it was (the route's own rule).</summary>
    public Task SetToolsetEnvAsync(string profile, string toolset, IReadOnlyDictionary<string, string> env, CancellationToken ct = default) =>
        http.SendAsync(HttpMethod.Put, $"/api/tools/toolsets/{P(toolset)}/env?{Q(profile)}",
            new JsonObject { ["env"] = new JsonObject([.. env.Select(kv => new KeyValuePair<string, JsonNode?>(kv.Key, kv.Value))]), ["profile"] = profile }, Home(profile), ct);

    /// <summary>Turns a chat app on or off and/or saves or clears its keys (<c>PUT /api/messaging/platforms/&lt;id&gt;</c>).</summary>
    public Task SetChatAppAsync(string profile, string app, bool? enabled, IReadOnlyDictionary<string, string>? env = null, IReadOnlyList<string>? clear = null, CancellationToken ct = default)
    {
        var body = new JsonObject { ["profile"] = profile };
        if (enabled is { } on) body["enabled"] = on;
        if (env is { Count: > 0 }) body["env"] = new JsonObject([.. env.Select(kv => new KeyValuePair<string, JsonNode?>(kv.Key, kv.Value))]);
        if (clear is { Count: > 0 }) body["clear_env"] = new JsonArray([.. clear.Select(k => (JsonNode)JsonValue.Create(k)!)]);
        return http.SendAsync(HttpMethod.Put, $"/api/messaging/platforms/{P(app)}?{Q(profile)}", body, Home(profile), ct);
    }

    private Task<JsonNode?> Vault(string method, string profile, JsonObject? extra = null, CancellationToken ct = default)
    {
        var p = extra ?? [];
        p["profile"] = profile;
        return rpc.RequestAsync(method, p, TimeSpan.FromSeconds(30), ct);
    }

    public async Task<IReadOnlyList<VaultSource>> VaultSourcesAsync(string profile, CancellationToken ct = default) =>
        AgentParse.VaultSources(await Vault("vault.sources", profile, ct: ct).ConfigureAwait(false));

    public async Task<IReadOnlyList<VaultItem>> VaultItemsAsync(string profile, CancellationToken ct = default) =>
        AgentParse.VaultItems(await Vault("vault.list", profile, ct: ct).ConfigureAwait(false));

    public Task SetVaultSourceAsync(string profile, string name, bool enabled, CancellationToken ct = default) =>
        Vault("vault.source.set", profile, new JsonObject { ["name"] = name, ["enabled"] = enabled }, ct);

    /// <summary>Unlocks a password manager with its master password; the password goes to the gateway only, never kept.</summary>
    public Task UnlockVaultAsync(string profile, string name, string password, CancellationToken ct = default) =>
        Vault("vault.unlock", profile, new JsonObject { ["name"] = name, ["password"] = password }, ct);

    public Task LockVaultAsync(string profile, string name, CancellationToken ct = default) =>
        Vault("vault.lock", profile, new JsonObject { ["name"] = name }, ct);

    /// <summary>Saves a login to the agent's own vault; the password rides only in <c>secret</c>.</summary>
    public Task AddVaultLoginAsync(string profile, string label, string site, string identifier, string password, CancellationToken ct = default) =>
        Vault("vault.add", profile, new JsonObject
        {
            ["kind"] = "login", ["label"] = label.Trim(), ["origin"] = VaultLogins.Origin(site),
            ["secret"] = new JsonObject
            {
                ["identifier_type"] = identifier.Contains('@') ? "email" : "username", ["identifier"] = identifier.Trim(), ["password"] = password,
            },
        }, ct);

    public Task RemoveVaultItemAsync(string profile, string id, CancellationToken ct = default) =>
        Vault("vault.remove", profile, new JsonObject { ["id"] = id }, ct);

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

    /// <summary>Turns a skill on or off. <paramref name="path"/> (its folder, from the list) says which one when the same name is in
    /// several skill folders; older Hermes ignores it and goes by name.</summary>
    public Task SetSkillAsync(string profile, string skill, bool enabled, string? path = null, CancellationToken ct = default)
    {
        var body = new JsonObject { ["name"] = skill, ["enabled"] = enabled, ["profile"] = profile };
        if (path is { Length: > 0 }) body["path"] = path;
        return http.SendAsync(HttpMethod.Put, $"/api/skills/toggle?{Q(profile)}", body, Home(profile), ct);
    }

    /// <summary>Locks a skill against the agent's own edits (the curator's lock; your edits stay allowed), or unlocks it.</summary>
    public Task SetSkillLockAsync(string profile, string skill, bool locked, string? path = null, CancellationToken ct = default)
    {
        var body = new JsonObject { ["name"] = skill, ["locked"] = locked, ["profile"] = profile };
        if (path is { Length: > 0 }) body["path"] = path;
        return http.SendAsync(HttpMethod.Put, $"/api/skills/lock?{Q(profile)}", body, Home(profile), ct);
    }

    /// <summary>A skill's SKILL.md as written (the dashboard editor's read).</summary>
    public async Task<string?> SkillContentAsync(string profile, string skill, string? path = null, CancellationToken ct = default) =>
        AgentParse.Str((await http.GetAsync($"/api/skills/content?name={P(skill)}&{Q(profile)}" + (path is null ? "" : $"&path={P(path)}"), Home(profile), ct: ct).ConfigureAwait(false)).Body as JsonObject, "content");

    /// <summary>A page of the skills hub (the shared catalogue every machine reads), newest first as the hub orders it.</summary>
    public async Task<Skills.HubPage> BrowseHubAsync(string profile, int page, int pageSize = 24, CancellationToken ct = default) =>
        Skills.HubParse.Page(await rpc.RequestAsync("skills.manage", new JsonObject { ["action"] = "browse", ["page"] = page, ["page_size"] = pageSize, ["profile"] = profile },
            TimeSpan.FromSeconds(60), ct).ConfigureAwait(false));

    /// <summary>Hub skills matching <paramref name="query"/> (name and a one-line description each).</summary>
    public async Task<IReadOnlyList<Skills.HubSkill>> SearchHubAsync(string profile, string query, CancellationToken ct = default) =>
        Skills.HubParse.Search(await rpc.RequestAsync("skills.manage", new JsonObject { ["action"] = "search", ["query"] = query, ["profile"] = profile },
            TimeSpan.FromSeconds(60), ct).ConfigureAwait(false));

    /// <summary>One hub skill's details and the start of its SKILL.md; null when the identifier resolves nowhere.</summary>
    public async Task<Skills.HubDetail?> InspectHubAsync(string profile, string identifier, CancellationToken ct = default) =>
        Skills.HubParse.Detail(await rpc.RequestAsync("skills.manage", new JsonObject { ["action"] = "inspect", ["query"] = identifier, ["profile"] = profile },
            TimeSpan.FromSeconds(60), ct).ConfigureAwait(false));

    /// <summary>Installs a hub skill for the agent. Hermes scans it first: a blocked or failed install throws with the scan's
    /// last line as the reason; a good one returns the scan report.</summary>
    public async Task<string?> InstallHubSkillAsync(string profile, string identifier, CancellationToken ct = default) =>
        AgentParse.Str(await rpc.RequestAsync("skills.manage", new JsonObject { ["action"] = "install", ["query"] = identifier, ["profile"] = profile },
            TimeSpan.FromSeconds(180), ct).ConfigureAwait(false) as JsonObject, "log");

    public async Task<IReadOnlyList<ToolsetRow>> ToolsetsAsync(string profile, CancellationToken ct = default) =>
        AgentParse.Toolsets((await http.GetAsync($"/api/tools/toolsets?{Q(profile)}", Home(profile), ct: ct).ConfigureAwait(false)).Body);

    public Task SetToolsetAsync(string profile, string toolset, bool enabled, CancellationToken ct = default) =>
        http.SendAsync(HttpMethod.Put, $"/api/tools/toolsets/{P(toolset)}?{Q(profile)}", new JsonObject { ["enabled"] = enabled, ["profile"] = profile }, Home(profile), ct);

    public async Task<IReadOnlyList<RoutineRow>> RoutinesAsync(string profile, CancellationToken ct = default) =>
        AgentParse.Routines((await http.GetAsync($"/api/cron/jobs?{Q(profile)}", await HomeAsync(profile, ct).ConfigureAwait(false), ct: ct).ConfigureAwait(false)).Body);

    // A routine read from one agent's list is acted on in that agent's store only: a copied agent keeps its routine ids, and without
    // exact_profile Hermes falls back to any agent holding the id, so a delete or retry could reach the copy. Older Hermes ignores it.
    private static string QJob(string profile) => $"{Q(profile)}&exact_profile=true";

    /// <summary>Pauses, resumes, runs a routine now, or stops its run in progress (<c>pause</c>, <c>resume</c>, <c>trigger</c>, <c>cancel</c>).</summary>
    public async Task RoutineActionAsync(string profile, string id, string action, CancellationToken ct = default)
    {
        if (action is not ("pause" or "resume" or "trigger" or "cancel")) throw new ArgumentOutOfRangeException(nameof(action));
        await http.SendAsync(HttpMethod.Post, $"/api/cron/jobs/{P(id)}/{action}?{QJob(profile)}", new JsonObject(), await HomeAsync(profile, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
    }

    public async Task DeleteRoutineAsync(string profile, string id, CancellationToken ct = default) =>
        await http.SendAsync(HttpMethod.Delete, $"/api/cron/jobs/{P(id)}?{QJob(profile)}", null, await HomeAsync(profile, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    /// <summary>Creates a routine from a <c>CronJobCreate</c> body (see <c>ScheduleDraft.CreateBody</c>).</summary>
    public async Task CreateRoutineAsync(string profile, JsonObject body, CancellationToken ct = default) =>
        await http.SendAsync(HttpMethod.Post, $"/api/cron/jobs?{Q(profile)}", body, await HomeAsync(profile, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    /// <summary>Changes only the given fields of a routine (<c>PUT</c> with <c>{"updates": …}</c>).</summary>
    public async Task UpdateRoutineAsync(string profile, string id, JsonObject updates, CancellationToken ct = default) =>
        await http.SendAsync(HttpMethod.Put, $"/api/cron/jobs/{P(id)}?{QJob(profile)}", new JsonObject { ["updates"] = updates }, await HomeAsync(profile, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

    public async Task<IReadOnlyList<DeliveryTarget>> DeliveryTargetsAsync(string profile, CancellationToken ct = default) =>
        AgentParse.DeliveryTargets((await http.GetAsync($"/api/cron/delivery-targets?{Q(profile)}", await HomeAsync(profile, ct).ConfigureAwait(false), ct: ct).ConfigureAwait(false)).Body);

    public async Task<IReadOnlyList<ChatAppRow>> ChatAppsAsync(string profile, CancellationToken ct = default) =>
        AgentParse.ChatApps((await http.GetAsync($"/api/messaging/platforms?{Q(profile)}", Home(profile), ct: ct).ConfigureAwait(false)).Body);

    public async Task<IReadOnlyList<PluginRow>> PluginsAsync(string profile, CancellationToken ct = default) =>
        AgentParse.Plugins(await rpc.RequestAsync("plugins.manage", new JsonObject { ["action"] = "list", ["profile"] = profile }, TimeSpan.FromSeconds(75), ct).ConfigureAwait(false));

    /// <summary>Turns a plugin on or off; true when the agent's gateway must restart for it to take effect.</summary>
    public async Task<bool> SetPluginAsync(string profile, string key, bool enabled, CancellationToken ct = default)
    {
        var result = await rpc.RequestAsync("plugins.manage", new JsonObject { ["action"] = "toggle", ["key"] = key, ["enable"] = enabled, ["profile"] = profile },
            TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
        return result?["restart_required"] is JsonValue r && r.GetValueKind() == System.Text.Json.JsonValueKind.True;
    }

    /// <summary>Sets the agent's color in its shared appearance (<c>ui_meta['hermes-bots']</c>), as the reference client
    /// does: read the current block and its revision, merge, write with that revision, retry on a conflict.</summary>
    public Task SetColorAsync(string name, string color, CancellationToken ct = default) =>
        SetAppearanceAsync(name, meta => { meta["color"] = color; meta["custom"] = true; }, ct);

    /// <summary>Sets the agent's display name (the appearance's <c>title</c>, any text), leaving its profile id alone; blank
    /// removes it, so the id shows again.</summary>
    public Task SetTitleAsync(string name, string title, CancellationToken ct = default) =>
        SetAppearanceAsync(name, meta =>
        {
            if (string.IsNullOrWhiteSpace(title)) meta.Remove("title");
            else meta["title"] = title.Trim();
        }, ct);

    /// <summary>Sets the letter or emoji on the agent's orb (the appearance's <c>glyph</c>), exactly as typed once trimmed;
    /// blank removes it, so the first letter of its name shows again. Other appearance keys are kept.</summary>
    public Task SetGlyphAsync(string name, string? glyph, CancellationToken ct = default) =>
        SetAppearanceAsync(name, meta =>
        {
            if (string.IsNullOrWhiteSpace(glyph)) meta.Remove("glyph");
            else meta["glyph"] = glyph.Trim();
        }, ct);

    /// <summary>The folders the agent's machine offers for its Project folder (<see cref="FolderChoices"/>). Null when its Hermes has no
    /// <c>/api/chat/workspaces</c> (404, older than the route): then there is no picker, only the typed path. <paramref name="scan"/>
    /// (<c>scan=1</c>) has the machine walk its repo-scan folders first, as Hermes Desktop does on a refresh: slow, so only when asked for.</summary>
    public async Task<FolderOffer?> FolderChoicesAsync(string profile, bool scan = false, CancellationToken ct = default)
    {
        var path = $"/api/chat/workspaces?{Q(profile)}" + (scan ? "&scan=1" : "");
        try { return FolderChoices.Offer((await http.GetAsync(path, Home(profile), ct: ct).ConfigureAwait(false)).Body, profile); }
        catch (GatewayRpcException e) when (e.Code == 404) { return null; }
    }

    /// <summary>Sets the agent's project folder (the appearance's <c>project</c>, a path on its machine, already resolved by
    /// <see cref="ProjectFolders"/>): the checkout its specs are read from. Blank removes it.</summary>
    public Task SetProjectAsync(string name, string? folder, CancellationToken ct = default) =>
        SetAppearanceAsync(name, meta =>
        {
            if (string.IsNullOrWhiteSpace(folder)) meta.Remove("project");
            else meta["project"] = folder.Trim();
        }, ct);

    // One write at a time: two edits made in quick succession (a letter typed and cleared) apply in the order made, not
    // whichever one retries last after a revision conflict.
    private readonly SemaphoreSlim _appearance = new(1, 1);

    private async Task SetAppearanceAsync(string name, Action<JsonObject> apply, CancellationToken ct)
    {
        await _appearance.WaitAsync(ct).ConfigureAwait(false);
        try { await WriteAppearanceAsync(name, apply, ct).ConfigureAwait(false); }
        finally { _appearance.Release(); }
    }

    private async Task WriteAppearanceAsync(string name, Action<JsonObject> apply, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var list = await rpc.RequestAsync("profiles.list", new JsonObject { ["include_sessions"] = false }, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
            var row = (list?["profiles"] as JsonArray ?? []).OfType<JsonObject>().FirstOrDefault(p => AgentParse.Str(p, "name") == name)
                ?? throw new GatewayRpcException("profiles.list", null, "agent_not_found");
            var meta = (row["ui_meta"]?["hermes-bots"] as JsonObject)?.DeepClone() as JsonObject ?? [];
            // Chat, image and pet ride their own assets and are never written back through the metadata.
            foreach (var key in new[] { "chat", "image", "pet" }) meta.Remove(key);
            apply(meta);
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
