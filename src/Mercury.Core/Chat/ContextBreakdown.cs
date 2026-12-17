using System.Text.Json.Nodes;

namespace Mercury.Core.Chat;

/// <summary>One slice of the context window: what kind of content, how many tokens, its colour in the bar.</summary>
public sealed record ContextCategory(string Id, string Label, string Color, long Tokens);

/// <summary>
/// The context window split by what fills it (<c>session.context_breakdown</c>): system prompt, tool definitions,
/// rules, skills, MCP tools, memory, the conversation. Header figures are the measured occupancy once a turn ran, the
/// estimate before; the categories are always estimates.
/// </summary>
public sealed record ContextBreakdown(IReadOnlyList<ContextCategory> Categories, long Used, long Max, int Percent, bool Estimated, long EstimatedTotal)
{
    /// <summary>The gateway's reply; null for anything that isn't one.</summary>
    public static ContextBreakdown? Parse(JsonObject? result)
    {
        if (result?["categories"] is not JsonArray rows) return null;
        var categories = new List<ContextCategory>();
        foreach (var row in rows.OfType<JsonObject>())
        {
            var id = Str(row, "id");
            if (id is null) continue;
            categories.Add(new ContextCategory(id, Str(row, "label") ?? id, Str(row, "color") ?? "", JsonNumber.Long(row["tokens"]) ?? 0));
        }
        var used = JsonNumber.Long(result["context_used"]) ?? 0;
        var max = JsonNumber.Long(result["context_max"]) ?? 0;
        var percent = JsonNumber.Int(result["context_percent"]) ?? (max > 0 ? (int)Math.Round(100.0 * used / max) : 0);
        var estimated = result["context_estimated"] is JsonValue e && e.TryGetValue<bool>(out var est) && est;
        return new ContextBreakdown(categories, used, max, percent, estimated, JsonNumber.Long(result["estimated_total"]) ?? categories.Sum(c => c.Tokens));
    }

    /// <summary>A category's share of the bar: its tokens over all the categories' (they are the bar's whole).</summary>
    public double Share(ContextCategory category)
    {
        var total = Categories.Sum(c => c.Tokens);
        return total > 0 ? 100.0 * category.Tokens / total : 0;
    }

    private static string? Str(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
}
