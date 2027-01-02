using System.Text.Json.Nodes;
using Mercury.Core.Agents;

namespace Mercury.Core.Skills;

/// <summary>One agent that has a skill, on one machine, and whether it is on there.</summary>
public sealed record SkillHolder(string HostId, string HostLabel, AgentRow Agent, SkillRow Skill)
{
    public bool Enabled => Skill.Enabled;

    /// <summary>The agent, as <c>machine/profile</c>.</summary>
    public string AgentKey => $"{HostId}/{Agent.Name}";

    /// <summary>This copy: an agent can hold the same name in two skill folders.</summary>
    public string Key => $"{HostId}/{Agent.Name}/{Skill.Path}";
}

/// <summary>A skill as the Skills page lists it: one row per name across every agent on every machine, with who has it.</summary>
public sealed record SkillSummary(string Name, string Description, string Category, string Provenance, IReadOnlyList<SkillHolder> Holders)
{
    public int On => Holders.Count(h => h.Enabled);

    /// <summary>Some copy was delisted as malicious (Hermes keeps it off).</summary>
    public bool AnyRevoked => Holders.Any(h => h.Skill.IsRevoked);

    /// <summary>The copy whose details stand for the skill: an enabled one first, then the most used.</summary>
    public SkillHolder Primary => Holders.OrderBy(h => h.Skill.IsRevoked).ThenByDescending(h => h.Enabled).ThenByDescending(h => h.Skill.Usage).First();
}

/// <summary>Where a skill came from, as the page names it (Hermes' provenance: hub, bundled, external, agent).</summary>
public enum SkillSource { All, Learned, Hub, BuiltIn, External }

/// <summary>
/// The Skills page's rules: every agent's skills folded into one list by name (a skill two agents share is one row with both
/// holders), filtered by source and search text. Pure: the reading is the page's.
/// </summary>
public static class SkillsCatalog
{
    public static IReadOnlyList<SkillSummary> Build(IEnumerable<(string HostId, string HostLabel, AgentRow Agent, IReadOnlyList<SkillRow> Skills)> agents)
    {
        var holders = agents.SelectMany(a => a.Skills.Select(s => new SkillHolder(a.HostId, a.HostLabel, a.Agent, s)));
        return
        [
            .. holders.GroupBy(h => h.Skill.Name, StringComparer.OrdinalIgnoreCase).Select(g =>
            {
                var list = g.OrderBy(h => h.HostLabel, StringComparer.OrdinalIgnoreCase).ThenBy(h => h.Agent.Label, StringComparer.OrdinalIgnoreCase).ToList();
                // The words come from a copy that isn't revoked (a revoked copy's description is the reason it was delisted).
                var primary = list.OrderBy(h => h.Skill.IsRevoked).ThenByDescending(h => h.Enabled).ThenByDescending(h => h.Skill.Usage).First().Skill;
                // A skill some agent learned itself is "learned" even where another copy came from the hub: it is theirs to edit.
                var provenance = list.Select(h => h.Skill.Provenance).OrderBy(Rank).First();
                return new SkillSummary(primary.Name, primary.Description, primary.Category, provenance, list);
            }).OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase),
        ];
    }

    private static int Rank(string provenance) => provenance switch { "agent" => 0, "hub" => 1, "external" => 2, "bundled" => 3, _ => 4 };

    public static SkillSource SourceOf(string provenance) => provenance switch
    {
        "hub" => SkillSource.Hub,
        "bundled" => SkillSource.BuiltIn,
        "external" => SkillSource.External,
        _ => SkillSource.Learned,
    };

    public static string Label(SkillSource source) => source switch
    {
        SkillSource.Learned => "Learned",
        SkillSource.Hub => "From the hub",
        SkillSource.BuiltIn => "Built in",
        SkillSource.External => "External",
        _ => "All",
    };

    /// <summary>The skills the page shows for a source and search (name, description, category or a holder's name).</summary>
    public static IReadOnlyList<SkillSummary> Filter(IReadOnlyList<SkillSummary> skills, SkillSource source, string query)
    {
        var q = query.Trim();
        return
        [
            .. skills.Where(s => source == SkillSource.All || SourceOf(s.Provenance) == source)
                .Where(s => q.Length == 0 || Has(s.Name, q) || Has(s.Description, q) || Has(s.Category, q) || s.Holders.Any(h => Has(h.Agent.Label, q))),
        ];
    }

    private static bool Has(string text, string q) => text.Contains(q, StringComparison.CurrentCultureIgnoreCase);

    /// <summary>A SKILL.md without its front matter (the page shows the name and description from the list already).</summary>
    public static string Body(string markdown)
    {
        var text = markdown.Replace("\r\n", "\n");
        if (!text.StartsWith("---\n", StringComparison.Ordinal)) return text;
        var end = text.IndexOf("\n---", 4, StringComparison.Ordinal);
        return end < 0 ? text : text[(end + 4)..].TrimStart('\n');
    }
}

/// <summary>A skill in the hub. <paramref name="Identifier"/> is what installs it (falls back to the name).</summary>
public sealed record HubSkill(string Name, string Description, string? Source = null, string? Trust = null, string? Identifier = null)
{
    public string InstallId => Identifier is { Length: > 0 } id ? id : Name;
}

public sealed record HubPage(IReadOnlyList<HubSkill> Items, int Page, int TotalPages, int Total);

public sealed record HubDetail(string Name, string? Description, string? Source, string? Identifier, IReadOnlyList<string> Tags, string? Preview);

/// <summary>Readers for <c>skills.manage</c>'s answers.</summary>
public static class HubParse
{
    private static string? S(JsonNode? o, string key) => o?[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;

    private static int I(JsonNode? o, string key, int fallback) => o?[key] is JsonValue v && v.TryGetValue<int>(out var n) ? n : fallback;

    public static HubPage Page(JsonNode? body) => new(
        [.. (body?["items"] as JsonArray ?? []).Select(i => new HubSkill(S(i, "name") ?? "", S(i, "description") ?? "", S(i, "source"), S(i, "trust"), S(i, "identifier")))
            .Where(i => i.Name.Length > 0)],
        I(body, "page", 1), Math.Max(1, I(body, "total_pages", 1)), I(body, "total", 0));

    public static IReadOnlyList<HubSkill> Search(JsonNode? body) =>
        [.. (body?["results"] as JsonArray ?? []).Select(r => new HubSkill(S(r, "name") ?? "", S(r, "description") ?? "")).Where(r => r.Name.Length > 0)];

    public static HubDetail? Detail(JsonNode? body) =>
        body?["info"] is JsonObject info && S(info, "name") is { } name
            ? new HubDetail(name, S(info, "description"), S(info, "source"), S(info, "identifier"),
                [.. (info["tags"] as JsonArray ?? []).Select(t => t?.ToString() ?? "").Where(t => t.Length > 0)], S(info, "skill_md_preview"))
            : null;
}
