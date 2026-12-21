using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mercury.Core.Agents;

/// <summary>The personality names an agent can pick, as Hermes resolves them (<c>hermes_cli/personality.py</c>
/// <c>available_personalities</c>): the built-ins, then the config's root <c>personalities</c> and <c>agent.personalities</c>
/// blocks, each name trimmed and lowercased, the neutral spellings dropped. Hermes desktop keeps the same list.</summary>
public static class Personalities
{
    /// <summary>Hermes's built-in names, in its order. Hermes serves no list of them, so this mirrors
    /// <c>BUILTIN_PERSONALITIES</c>; keep in step when Hermes adds one.</summary>
    public static readonly IReadOnlyList<string> BuiltIn =
        ["helpful", "concise", "technical", "creative", "teacher", "kawaii", "catgirl", "pirate", "shakespeare", "surfer", "noir", "uwu", "philosopher", "hype"];

    private static readonly HashSet<string> s_neutral = ["", "none", "default", "neutral"];

    /// <summary>The runtime's form of a name: trimmed, lowercased, a neutral spelling read as "no personality" ("").</summary>
    public static string Fold(string? name)
    {
        var key = (name ?? "").Trim().ToLowerInvariant();
        return s_neutral.Contains(key) ? "" : key;
    }

    /// <summary>Built-ins first, then custom names not already listed, each once.</summary>
    public static IReadOnlyList<string> Available(JsonNode? config)
    {
        var names = new List<string>(BuiltIn);
        foreach (var block in new[] { config?["personalities"], config?["agent"]?["personalities"] })
            if (block is JsonObject o)
                foreach (var (key, _) in o)
                    if (Fold(key) is { Length: > 0 } name && !names.Contains(name)) names.Add(name);
        return names;
    }

    /// <summary>The saved selection folded, and whether Hermes can resolve it. An unknown name gives no personality at
    /// run time, so the picker shows it as such rather than dropping it.</summary>
    public static (string Name, bool Known) Selected(string? saved, IReadOnlyList<string> available)
    {
        var name = Fold(saved);
        return (name, name.Length == 0 || available.Contains(name));
    }
}
