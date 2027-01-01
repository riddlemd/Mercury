using System.Text.Json;
using System.Text.Json.Nodes;

namespace Mercury.Core.Shell;

/// <summary>window-state.json: parse leniently (garbage is "no state"), write without dropping fields a newer build added.</summary>
public static class WindowStateFile
{
    // Far beyond any real desktop; keeps a corrupt number from overflowing the int maths in placement.
    private const double Limit = 1_000_000;

    public static WindowState? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            if (JsonNode.Parse(json) is not JsonObject o || Number(o["width"]) is not { } w || Number(o["height"]) is not { } h) return null;
            var pair = Number(o["x"]) is { } x && Number(o["y"]) is { } y ? (x, y) : ((int, int)?)null;
            return new WindowState(pair?.Item1, pair?.Item2, Math.Max(WindowDefaults.MinWidth, w), Math.Max(WindowDefaults.MinHeight, h),
                o["maximized"] is JsonValue m && m.TryGetValue<bool>(out var b) && b,
                o["fullScreen"] is JsonValue f && f.TryGetValue<bool>(out var fs) && fs);
        }
        catch (JsonException) { return null; }
    }

    public static string Serialize(WindowState state, string? existingJson)
    {
        JsonObject o;
        try { o = JsonNode.Parse(existingJson ?? "") as JsonObject ?? []; }
        catch (JsonException) { o = []; }
        if (state.X is { } x && state.Y is { } y) { o["x"] = x; o["y"] = y; }
        else { o.Remove("x"); o.Remove("y"); }
        o["width"] = state.Width;
        o["height"] = state.Height;
        o["maximized"] = state.Maximized;
        o["fullScreen"] = state.FullScreen;
        return o.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    private static int? Number(JsonNode? n) =>
        n is JsonValue v && v.TryGetValue<double>(out var d) && double.IsFinite(d) ? (int)Math.Round(Math.Clamp(d, -Limit, Limit), MidpointRounding.AwayFromZero) : null;
}
