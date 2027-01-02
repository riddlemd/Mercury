using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mercury.Core.Groups;

/// <summary>Members whose Hermes ends an exchange sooner than the group's <c>max_exchanges</c>: <see cref="Members"/> (their labels) on
/// <see cref="Machine"/> all have <see cref="MaxHops"/>.</summary>
public sealed record BotLoopWarning(string Machine, IReadOnlyList<string> Members, int MaxHops, int MaxExchanges)
{
    public string Text =>
        $"Hermes on {Machine} ends an exchange after {MaxHops} agent-to-agent {(MaxHops == 1 ? "message" : "messages")} "
        + $"(gateway.bot_loop_guard.max_hops), fewer than this group's {MaxExchanges}: "
        + $"{string.Join(", ", Members)} {(Members.Count == 1 ? "is" : "are")} cut off first, and a thread may wait on a reply Hermes already refused. "
        + "Raise max_hops in that agent's config.yaml, or lower the limit here.";
}

/// <summary>
/// Hermes' own cap on bot-to-bot exchanges (<c>gateway/bot_loop_guard.py</c>, <c>agent/bot_chain.py</c>): past
/// <c>gateway.bot_loop_guard.max_hops</c> bot messages since the last human message (default 4), a further <c>message_agent</c>
/// is refused and nothing is sent. It is read from the sending agent's config, so it can differ per agent, and is not per group.
/// A group's <c>max_exchanges</c> above it asks for something Hermes will not allow. Rules: <c>docs/collab-groups.md</c> § Group settings.
/// </summary>
public static class BotLoopLimit
{
    /// <summary>Hermes' default when the key is there but unusable (<c>BotLoopGuardSettings.max_hops</c>).</summary>
    public const int DefaultMaxHops = 4;

    /// <summary>
    /// The cap from a config record (<c>GET /api/config</c>, which merges Hermes' defaults); null when there is none to warn about:
    /// the key is absent (a Hermes that predates the cap, whose guard never ends an exchange this way) or the guard is turned off
    /// (<c>enabled: false</c>). Values Hermes can't use keep its default, as <c>settings_from_config</c> does.
    /// </summary>
    public static int? MaxHops(JsonNode? config)
    {
        if (config?["gateway"] is not JsonObject gateway || gateway["bot_loop_guard"] is not JsonObject block || !block.ContainsKey("max_hops")) return null;
        if (!Enabled(block["enabled"])) return null;
        return PositiveInt(block["max_hops"]) ?? DefaultMaxHops;
    }

    // utils.booleans.parse_bool over str(value): true/yes/1/on and false/no/0/off; anything else keeps the default (on).
    private static bool Enabled(JsonNode? node)
    {
        if (node is not JsonValue v) return true;
        if (v.GetValueKind() == JsonValueKind.False) return false;
        if (v.GetValueKind() == JsonValueKind.True) return true;
        var text = v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : v.ToJsonString();
        return text.Trim().ToLowerInvariant() is not ("false" or "no" or "0" or "off");
    }

    // _as_positive_int: a whole number of at least 1 (a float like 5.0 counts, a bool doesn't).
    private static int? PositiveInt(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        double value;
        if (v.GetValueKind() == JsonValueKind.Number && v.TryGetValue(out double d)) value = d;
        else if (v.GetValueKind() == JsonValueKind.String && double.TryParse(v.GetValue<string>(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var s)) value = s;
        else return null;
        return value >= 1 && value == Math.Floor(value) && value <= int.MaxValue ? (int)value : null;
    }

    /// <summary>
    /// The warnings for a group whose limit is <paramref name="maxExchanges"/>: one per machine and cap, for the members whose cap is
    /// below it. <paramref name="hops"/> holds each member read so far (label, machine, cap; a null cap warns about nothing). No limit,
    /// no warning.
    /// </summary>
    public static IReadOnlyList<BotLoopWarning> Warnings(int? maxExchanges, IEnumerable<(string Member, string Machine, int? MaxHops)> hops)
    {
        if (maxExchanges is not { } max) return [];
        return
        [
            .. hops.Where(h => h.MaxHops is { } cap && cap < max)
                .GroupBy(h => (Machine: h.Machine, Hops: h.MaxHops!.Value))
                .OrderBy(g => g.Key.Hops).ThenBy(g => g.Key.Machine, StringComparer.OrdinalIgnoreCase)
                .Select(g => new BotLoopWarning(g.Key.Machine, [.. g.Select(h => h.Member)], g.Key.Hops, max)),
        ];
    }
}
