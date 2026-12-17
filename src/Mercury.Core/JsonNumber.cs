using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mercury.Core;

/// <summary>
/// Reads a JSON number whatever it holds: a parsed value (a JsonElement) or one built in code (an int, a long),
/// which <c>GetValue&lt;double&gt;</c> refuses to convert.
/// </summary>
public static class JsonNumber
{
    public static double? Read(JsonNode? node)
    {
        if (node is not JsonValue v || v.GetValueKind() != JsonValueKind.Number) return null;
        if (v.TryGetValue<double>(out var d)) return d;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<decimal>(out var m)) return (double)m;
        return v.TryGetValue<float>(out var f) ? f : null;
    }

    public static long? Long(JsonNode? node) => Read(node) is { } d ? (long)d : null;

    public static int? Int(JsonNode? node) => Read(node) is { } d ? (int)Math.Round(d, MidpointRounding.AwayFromZero) : null;

    public static DateTimeOffset? Unix(JsonNode? node) => Read(node) is { } d ? DateTimeOffset.FromUnixTimeMilliseconds((long)(d * 1000)) : null;
}
