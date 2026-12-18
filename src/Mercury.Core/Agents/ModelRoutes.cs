using System.Text.Json;
using System.Text.Json.Nodes;
using Mercury.Core.Settings;

namespace Mercury.Core.Agents;

/// <summary>
/// One entry of <c>delegation.backends.model_map.options</c> (the Advanced Delegation plugin's "Model routes"): a name the
/// agent picks by, a description it reads to choose, and the model the subagent then runs on. Every key the page doesn't
/// edit (service tier, fallback providers, an opt-in a backend declares) rides along in <see cref="Rest"/> and goes back
/// untouched. The gateway never sends a key, only a «redacted» preview in <c>api_key</c>; sending that preview back keeps
/// the stored key, so a key is never shown, read or rewritten here.
/// </summary>
public sealed record ModelRoute(string Name, string Description, string Provider, string Model, string Effort, string BaseUrl,
    bool KeySet, JsonObject Rest, string? OriginalName = null)
{
    /// <summary>A blank route to fill in.</summary>
    public static ModelRoute Blank(string name) => new(name, "", "", "", "", "", false, []);

    /// <summary>Reads one stored option; null for an entry that isn't an object.</summary>
    public static ModelRoute? From(JsonNode? node)
    {
        if (node is not JsonObject o) return null;
        var name = Text(o, "name");
        return new ModelRoute(name, Text(o, "description"), Text(o, "provider"), Text(o, "model"), Text(o, "reasoning_effort"), Text(o, "base_url"),
            Text(o, "api_key").Length > 0, (JsonObject)o.DeepClone(), name);
    }

    private static string Text(JsonObject o, string key) =>
        o[key] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>().Trim() : "";

    /// <summary>The option as the save route takes it: the edited fields over everything else the route had. A renamed
    /// route names its old self (<c>original_name</c>) so the gateway keeps its stored key through the rename.</summary>
    public JsonObject ToJson()
    {
        var o = (JsonObject)Rest.DeepClone();
        o["name"] = Name.Trim();
        o["description"] = Description.Trim();
        o["model"] = Model.Trim();
        Set(o, "provider", Provider);
        Set(o, "reasoning_effort", Effort);
        Set(o, "base_url", BaseUrl);
        o.Remove("original_name");
        if (OriginalName is not null) o["original_name"] = OriginalName;
        return o;
    }

    private static void Set(JsonObject o, string key, string value)
    {
        if (value.Trim().Length == 0) o.Remove(key);
        else o[key] = value.Trim();
    }
}

/// <summary>The agent's subagent routing: which backend runs subagents and its model routes, in the order the agent is told
/// of them (cheapest first by convention).</summary>
public sealed record RoutingState(string Backend, string? BlockedReason, bool ModelRoutesAvailable, string? UnavailableReason,
    IReadOnlyList<ModelRoute> Routes, string? Default)
{
    public const string Mode = "model_map";

    public const string Standard = "default";

    /// <summary>Subagents pick among the routes (<c>delegation.backend: model_map</c>); otherwise one model serves them all.</summary>
    public bool IsOn => Backend == Mode;
}

/// <summary>Reading and editing a routing state: pure functions, each returning the next state.</summary>
public static class ModelRoutes
{
    /// <summary>Reads <c>GET /api/delegation/routing</c>.</summary>
    public static RoutingState Parse(JsonNode? body)
    {
        var backends = (body?["backends"] as JsonArray ?? []).OfType<JsonObject>();
        var plugin = backends.FirstOrDefault(b => AgentParse.Str(b, "name") == RoutingState.Mode);
        var available = plugin is not null && plugin["available"] is JsonValue a && a.GetValueKind() == JsonValueKind.True;
        var (routes, def) = ParseBlock(body?[RoutingState.Mode]);
        return new RoutingState(
            AgentParse.Str(body as JsonObject, "configured")?.Trim() is { Length: > 0 } configured ? configured : RoutingState.Standard,
            Blank(AgentParse.Str(body as JsonObject, "blocked_reason")),
            available, available ? null : Blank(AgentParse.Str(plugin, "reason")) ?? "Model routes need the Advanced Delegation plugin. It isn't installed or turned on for this agent (see Plugins under What it can use).",
            routes, def);
    }

    /// <summary>Reads one <c>{options, default}</c> block (the routing read's and the save's answer share it).</summary>
    public static (IReadOnlyList<ModelRoute> Routes, string? Default) ParseBlock(JsonNode? block) =>
        ([.. (block?["options"] as JsonArray ?? []).Select(ModelRoute.From).OfType<ModelRoute>()], Blank(AgentParse.Str(block as JsonObject, "default")));

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>The save route's body: the whole list and its default, written at once.</summary>
    public static JsonObject Body(IReadOnlyList<ModelRoute> routes, string? def)
    {
        var body = new JsonObject { ["options"] = new JsonArray([.. routes.Select(r => (JsonNode)r.ToJson())]) };
        if (def is not null) body["default"] = def;
        return body;
    }

    /// <summary>The first thing wrong with the list, in the gateway's terms (a name, a description, a model and a provider for
    /// each route, names unique), or null. Checked here so a bad edit is refused on its row without a round trip.</summary>
    public static string? Problem(RoutingState state)
    {
        foreach (var route in state.Routes)
            if (Problem(route, state.Routes.Where(r => !ReferenceEquals(r, route)).Select(r => r.Name)) is { } problem) return problem;
        return null;
    }

    /// <summary>What is wrong with one route, given the names the others hold.</summary>
    public static string? Problem(ModelRoute route, IEnumerable<string> otherNames)
    {
        var name = route.Name.Trim();
        if (name.Length == 0) return "A route needs a name.";
        if (name.Any(char.IsWhiteSpace)) return $"“{name}”: a route name can't have spaces.";
        if (otherNames.Any(n => n.Trim() == name)) return $"Two routes are named “{name}”; names must be unique.";
        if (route.Description.Trim().Length == 0) return $"“{name}” needs a description: it is what the agent reads to choose it.";
        if (route.Model.Trim().Length == 0) return $"“{name}” needs a model.";
        if (route.Provider.Trim().Length == 0 && route.BaseUrl.Trim().Length == 0) return $"“{name}” needs a provider.";
        return null;
    }

    /// <summary>Appends a route (the end is the strongest); the first route of a list becomes its default.</summary>
    public static RoutingState Add(RoutingState state, ModelRoute route) => Normalize(state with { Routes = [.. state.Routes, route] });

    /// <summary>Drops a route; removing the default makes the first remaining route the default.</summary>
    public static RoutingState Remove(RoutingState state, string name) =>
        Normalize(state with { Routes = [.. state.Routes.Where(r => r.Name != name)] });

    /// <summary>Moves a route one place up (<c>-1</c>) or down (<c>+1</c>); at either end nothing moves.</summary>
    public static RoutingState Move(RoutingState state, string name, int by)
    {
        var list = state.Routes.ToList();
        var from = list.FindIndex(r => r.Name == name);
        var to = from + by;
        if (from < 0 || to < 0 || to >= list.Count) return state;
        (list[from], list[to]) = (list[to], list[from]);
        return state with { Routes = list };
    }

    public static RoutingState MakeDefault(RoutingState state, string name) =>
        state.Routes.Any(r => r.Name == name) ? state with { Default = name } : state;

    /// <summary>Replaces the route called <paramref name="name"/>; a rename carries the default along.</summary>
    public static RoutingState Replace(RoutingState state, string name, Func<ModelRoute, ModelRoute> change)
    {
        var next = state.Routes.Select(r => r.Name == name ? change(r) : r).ToList();
        var renamed = next.FirstOrDefault(r => r.OriginalName == name)?.Name;
        return state with { Routes = next, Default = state.Default == name && renamed is not null ? renamed : state.Default };
    }

    // A default always exists while routes do; a default no route has any more falls to the first.
    private static RoutingState Normalize(RoutingState state) =>
        state.Default is { } d && state.Routes.Any(r => r.Name == d) ? state : state with { Default = state.Routes.Count > 0 ? state.Routes[0].Name : null };

    /// <summary>A name for a new route that no route holds yet ("route-2").</summary>
    public static string NextName(IEnumerable<string> taken)
    {
        var set = taken.ToHashSet();
        for (var i = set.Count + 1; ; i++)
            if (!set.Contains($"route-{i}")) return $"route-{i}";
    }
}

/// <summary>
/// The Model routes editor's state for one agent: the routing as last known, edits applied on screen at once and written
/// whole to the agent's machine one after another in the order made, so a quick second edit can't land first. A refused
/// write reads the agent's routing again rather than restoring a snapshot, which would also undo edits saved since.
/// </summary>
public sealed class ModelRoutesModel(AgentsClient client, string profile)
{
    private readonly object _gate = new();
    private Task _chain = Task.CompletedTask;
    private int _generation;

    public RoutingState? State { get; private set; }

    public event Action? Changed;

    public async Task LoadAsync(CancellationToken ct = default)
    {
        var read = await client.RoutingAsync(profile, ct).ConfigureAwait(false);
        lock (_gate) State = read;
        Changed?.Invoke();
    }

    /// <summary>Applies <paramref name="edit"/> to the routes at once and writes the result. A list the gateway would refuse
    /// fails with a <see cref="SettingInputException"/> before anything changes.</summary>
    public async Task EditAsync(Func<RoutingState, RoutingState> edit)
    {
        Task write;
        lock (_gate)
        {
            var next = edit(State ?? throw new SettingInputException("The model routes haven't loaded yet."));
            if (ModelRoutes.Problem(next) is { } problem) throw new SettingInputException(problem);
            State = next;
            var generation = ++_generation;
            write = _chain = Queue(_chain, async () =>
            {
                var saved = await client.SaveModelRoutesAsync(profile, next.Routes, next.Default).ConfigureAwait(false);
                lock (_gate)
                    if (generation == _generation && State is { } now) State = now with { Routes = saved.Routes, Default = saved.Default };
            });
        }
        Changed?.Invoke();
        await Finished(write).ConfigureAwait(false);
    }

    /// <summary>Turns Model routes mode on or off (<c>delegation.backend</c>).</summary>
    public async Task SetModeAsync(bool on)
    {
        Task write;
        lock (_gate)
        {
            var before = State ?? throw new SettingInputException("The model routes haven't loaded yet.");
            if (on && !before.ModelRoutesAvailable) throw new SettingInputException(before.UnavailableReason ?? "Model routes aren't available on this machine.");
            var name = on ? RoutingState.Mode : RoutingState.Standard;
            State = before with { Backend = name, BlockedReason = null };
            write = _chain = Queue(_chain, async () => await client.SetDelegationBackendAsync(profile, name).ConfigureAwait(false));
        }
        Changed?.Invoke();
        await Finished(write).ConfigureAwait(false);
    }

    private static async Task Queue(Task previous, Func<Task> write)
    {
        try { await previous.ConfigureAwait(false); } catch (Exception) { /* its own caller was told */ }
        await write().ConfigureAwait(false);
    }

    // A failed write puts back what the machine holds now, then reports the failure to whoever asked.
    private async Task Finished(Task write)
    {
        try { await write.ConfigureAwait(false); }
        catch (Exception)
        {
            try { await LoadAsync().ConfigureAwait(false); } catch (Exception) { /* keep the screen as it is */ }
            throw;
        }
    }
}
