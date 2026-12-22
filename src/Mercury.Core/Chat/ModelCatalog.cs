using System.Text.Json.Nodes;

namespace Mercury.Core.Chat;

/// <summary>One model a provider offers; <see cref="Reasoning"/> says whether an effort level means anything for it.</summary>
public sealed record ModelChoice(string Provider, string Id, bool Reasoning)
{
    /// <summary>The model as people say it ("Claude Opus 5.5"); a local path shows its last segment.</summary>
    public string Label => ActivityWording.ModelName(Id);
}

/// <summary>A model switch the gateway wants confirmed before it applies (cost, data policy, a larger context).</summary>
public sealed record ModelConfirmation(ModelChoice Model, string Title, string Message)
{
    /// <summary>Built from a <c>confirmation_required</c> refusal: the owner's own <c>confirm_message</c> first (what
    /// every Hermes client shows), else the warnings' messages.</summary>
    public static ModelConfirmation From(ModelChoice model, JsonObject refusal)
    {
        var warnings = (refusal["warnings"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        var warned = string.Join("\n", warnings.Select(w => Text(w, "message") ?? Text(w, "kind")).OfType<string>());
        var message = Text(refusal, "confirm_message")
            ?? (warned.Length > 0 ? warned : "This switch needs confirmation before it applies.");
        return new ModelConfirmation(model, $"Switch to {model.Label}?", message);
    }

    private static string? Text(JsonObject? o, string key) =>
        o?[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;
}

/// <summary>A provider's models, as <c>model.options</c> lists them.</summary>
public sealed record ProviderModels(string Slug, string Name, IReadOnlyList<ModelChoice> Models);

/// <summary>One vendor in the model picker; a closed one shows its header and model count only.</summary>
public sealed record ModelMenuGroup(ProviderModels Provider, bool Open);

/// <summary>What a chat can switch to: the gateway's <c>model.options</c> for the session, the current pick first.</summary>
public sealed record ModelCatalog(IReadOnlyList<ProviderModels> Providers, string? CurrentProvider, string? CurrentModel)
{
    /// <summary>Hermes' effort levels in ascending order (the backend's VALID_REASONING_EFFORTS), after "none" (off).</summary>
    public static readonly IReadOnlyList<string> Efforts = ["none", "minimal", "low", "medium", "high", "xhigh", "max", "ultra"];

    public static string EffortLabel(string? effort) => effort switch
    {
        null or "" => "Default",
        "none" => "Off",
        "xhigh" => "XHigh",
        _ => char.ToUpperInvariant(effort[0]) + effort[1..],
    };

    /// <summary>The <c>model.options</c> result; providers with no models (and unsigned-in ones) are left out.</summary>
    public static ModelCatalog Parse(JsonObject? options)
    {
        var providers = new List<ProviderModels>();
        foreach (var p in (options?["providers"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (Str(p, "slug") is not { } slug) continue;
            if (p["authenticated"] is JsonValue a && a.TryGetValue<bool>(out var signedIn) && !signedIn) continue;
            var caps = p["capabilities"] as JsonObject;
            var models = (p["models"] as JsonArray ?? []).OfType<JsonValue>()
                .Select(v => v.TryGetValue<string>(out var id) ? id : null).OfType<string>()
                // Unknown capability is offered an effort: the gateway clamps a level a model cannot use.
                .Select(id => new ModelChoice(slug, id, caps?[id]?["reasoning"] is not JsonValue r || !r.TryGetValue<bool>(out var reasons) || reasons))
                .ToList();
            if (models.Count > 0) providers.Add(new ProviderModels(slug, Str(p, "name") ?? slug, models));
        }
        // The current provider leads, as in the reference picker.
        var current = Str(options, "provider");
        providers = [.. providers.OrderBy(p => p.Slug == current ? 0 : 1)];
        return new ModelCatalog(providers, current, Str(options, "model"));
    }

    public ModelChoice? Find(string? provider, string? model) =>
        Providers.SelectMany(p => p.Models).FirstOrDefault(m => m.Id == model && (provider is null || m.Provider == provider));

    /// <summary>An agent's own model list (<c>/api/model/options</c>, what its Settings page offers) as a picker catalog.</summary>
    public static ModelCatalog From(IReadOnlyList<Agents.ModelProvider> options, string? currentModel) =>
        new([.. options.Select(p => new ProviderModels(p.Slug, p.Name, [.. p.Models.Select(m => new ModelChoice(p.Slug, m, Reasoning: true))]))],
            options.FirstOrDefault(p => p.IsCurrent)?.Slug, currentModel);

    /// <summary>The picker's groups for a search: a folded vendor shows only its header, unless a search is typed.</summary>
    public IReadOnlyList<ModelMenuGroup> Menu(string? filter, IReadOnlySet<string> collapsed)
    {
        // A typed search shows every match: hiding a hit inside a folded vendor would read as "no such model".
        var searching = !string.IsNullOrWhiteSpace(filter);
        return [.. Filter(filter).Select(p => new ModelMenuGroup(p, searching || !collapsed.Contains(p.Slug)))];
    }

    /// <summary>The model Enter takes: the first one the menu shows, skipping folded vendors.</summary>
    public ModelChoice? FirstShown(string? filter, IReadOnlySet<string> collapsed) =>
        Menu(filter, collapsed).Where(g => g.Open).SelectMany(g => g.Provider.Models).FirstOrDefault();

    /// <summary>Models whose name or id contains <paramref name="text"/> (any case); everything for blank text.</summary>
    public IReadOnlyList<ProviderModels> Filter(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Providers;
        var t = text.Trim();
        return [.. Providers
            .Select(p => p with { Models = [.. p.Models.Where(m => m.Id.Contains(t, StringComparison.OrdinalIgnoreCase) || m.Label.Contains(t, StringComparison.OrdinalIgnoreCase) || p.Name.Contains(t, StringComparison.OrdinalIgnoreCase))] })
            .Where(p => p.Models.Count > 0)];
    }

    private static string? Str(JsonObject? o, string key) =>
        o?[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
}
