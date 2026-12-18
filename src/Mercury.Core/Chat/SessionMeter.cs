using System.Text.Json.Nodes;

namespace Mercury.Core.Chat;

/// <summary>
/// The footer's gauges for one chat: how full the context window is, whether the prompt cache is still warm, and how
/// the agent's commands get approved. Built from the gateway's usage (<c>session.usage</c> events and RPC, the final
/// <c>usage</c> on <c>message.complete</c>) and <c>session.info</c>; a field a frame does not carry keeps its value.
/// </summary>
public sealed record SessionMeter
{
    public long? ContextUsed { get; init; }
    public long? ContextMax { get; init; }
    public bool ContextEstimated { get; init; }

    /// <summary>Context compressions (auto or manual) in the live agent so far; null when the gateway hasn't said.</summary>
    public int? Compressions { get; init; }

    /// <summary>When the prompt cache goes cold; a past time means cold now; null is unknown.</summary>
    public DateTimeOffset? CacheWarmUntil { get; init; }

    public int? CacheHitPercent { get; init; }

    /// <summary>The profile's <c>approvals.mode</c>: manual, smart or off.</summary>
    public string? ApprovalMode { get; init; }

    /// <summary>Approvals switched off for this chat alone (the session's yolo), whatever the profile's mode.</summary>
    public bool Yolo { get; init; }

    private int? _percent;

    /// <summary>The gateway's own percent when it gives one, else used over max.</summary>
    public int? ContextPercent
    {
        get => _percent ?? (ContextUsed is { } u && ContextMax is { } m && m > 0 ? (int)Math.Round(100.0 * u / m) : null);
        init => _percent = value;
    }

    /// <summary>Seconds of warm cache left at <paramref name="now"/>; 0 when cold, null when unknown.</summary>
    public int? CacheSecondsLeft(DateTimeOffset now) =>
        CacheWarmUntil is { } until ? Math.Max(0, (int)Math.Ceiling((until - now).TotalSeconds)) : null;

    /// <summary>The meter after one frame: <c>session.usage</c>, <c>message.complete</c>, or <c>session.info</c>
    /// (the snapshot's <c>info</c> included), each carrying the status-bar usage object.</summary>
    public SessionMeter Apply(string type, JsonObject? payload)
    {
        if (payload is null) return this;
        switch (type)
        {
            case "session.usage":
                return WithUsage(payload["usage"] as JsonObject, payload);
            case "message.complete":
                return payload["usage"] is JsonObject final ? WithUsage(final, null) : this;
            case "session.info":
                // The snapshot's and session.info's status-bar usage: a chat just opened paints its own gauges.
                var next = payload["usage"] is JsonObject current ? WithUsage(current, null) : this;
                if (payload["approval_mode"] is JsonValue m && m.TryGetValue<string>(out var mode) && mode.Length > 0) next = next with { ApprovalMode = mode };
                if (payload["yolo"] is JsonValue y && y.TryGetValue<bool>(out var yolo)) next = next with { Yolo = yolo };
                return next;
            default:
                return this;
        }
    }

    // The Usage object first; the event's own flat fields (context_tokens, context_length, prompt_cache_warm_until)
    // fill what it leaves out.
    private SessionMeter WithUsage(JsonObject? usage, JsonObject? flat)
    {
        var used = JsonNumber.Long(usage?["context_used"]) ?? JsonNumber.Long(flat?["context_tokens"]);
        var max = JsonNumber.Long(usage?["context_max"]) ?? JsonNumber.Long(flat?["context_length"]);
        var percent = JsonNumber.Int(usage?["context_percent"]);
        var warm = usage?["cache_warm_until"] ?? flat?["prompt_cache_warm_until"];
        var hit = JsonNumber.Int(usage?["cache_hit_pct"]);
        var compressions = JsonNumber.Int(usage?["compressions"]);
        var estimated = usage?["context_estimated"] is JsonValue e && e.TryGetValue<bool>(out var est) ? est : (bool?)null;
        return this with
        {
            ContextUsed = used ?? ContextUsed,
            ContextMax = max ?? ContextMax,
            // A new used/max pair outdates an old percent; the gateway's percent wins when it sends one.
            ContextPercent = percent ?? (used is not null || max is not null ? null : _percent),
            ContextEstimated = estimated ?? ContextEstimated,
            CacheWarmUntil = JsonNumber.Read(warm) is { } w ? DateTimeOffset.FromUnixTimeMilliseconds((long)(w * 1000)) : CacheWarmUntil,
            CacheHitPercent = hit ?? CacheHitPercent,
            Compressions = compressions ?? Compressions,
        };
    }

    /// <summary>
    /// The meter with an idle chat's <c>session.context_breakdown</c> laid over its context figures (the reference
    /// client's <c>gaugeUsage</c>): the breakdown wins whenever it knows the window, so a chat that has not spoken in
    /// this gateway process shows its estimate (marked "~") before any turn. An agentless breakdown (no window) leaves
    /// the chat's own reading.
    /// </summary>
    public SessionMeter WithEstimate(ContextBreakdown? breakdown) => breakdown is { Max: > 0 } b
        ? this with { ContextUsed = b.Used, ContextMax = b.Max, ContextPercent = b.Percent, ContextEstimated = b.Estimated }
        : this;

    /// <summary>"52.1k/1M", as the reference client's status bar shows it (a leading "~" when estimated); null with no max.</summary>
    public string? ContextLabel => ContextMax is { } max && max > 0 ? $"{(ContextEstimated ? "~" : "")}{Tokens(ContextUsed ?? 0)}/{Tokens(max)}" : null;

    /// <summary>The reference client's compact count: 999 → "999", 1230 → "1.2k", 1.5e6 → "1.5M". The rungs sit just
    /// under each unit so rounding never shows "1000k"; nothing positive reads "0".</summary>
    public static string Tokens(long n)
    {
        static string Scaled(double v, string unit) => v.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture).Replace(".0", "", StringComparison.Ordinal) + unit;
        return n switch
        {
            <= 0 => "0",
            >= 999_950 => Scaled(n / 1_000_000.0, "M"),
            >= 1_000 => Scaled(n / 1_000.0, "k"),
            _ => n.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
    }
}
