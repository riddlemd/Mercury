using System.Text.Json.Nodes;

namespace Mercury.Core.Chat;

/// <summary>What Enter does while a turn runs: the profile's <c>display.busy_input_mode</c>.</summary>
public enum BusyInputMode
{
    /// <summary>Stop and correct: the live turn takes the message now (<c>session.redirect</c>).</summary>
    Interrupt,
    /// <summary>The message joins the turn after its next tool call, nothing stops (<c>session.steer</c>).</summary>
    Steer,
    /// <summary>The message waits and runs as the next turn.</summary>
    Queue,
}

/// <summary>What a correction's answer means for the message just sent.</summary>
public enum CorrectionOutcome
{
    /// <summary>The running turn took it: it is part of this turn now.</summary>
    Joined,
    /// <summary>The gateway kept it for the next turn (a redirect before the agent was ready).</summary>
    NextTurn,
    /// <summary>No agent saw it: it is safe to send as an ordinary queued message.</summary>
    Undelivered,
    /// <summary>Refused after it may have reached the agent: never sent again.</summary>
    Refused,
    /// <summary>A stop phrase ended a voice chat: nothing to show.</summary>
    Dropped,
}

public static class BusyInput
{
    /// <summary>A <c>config.get {key: "busy"}</c> answer; anything unknown is the gateway's default, interrupt.</summary>
    public static BusyInputMode Parse(JsonNode? result) =>
        (result?["value"] as JsonValue)?.TryGetValue<string>(out var v) == true ? v.Trim().ToLowerInvariant() switch
        {
            "queue" => BusyInputMode.Queue,
            "steer" => BusyInputMode.Steer,
            _ => BusyInputMode.Interrupt,
        } : BusyInputMode.Interrupt;

    /// <summary>The refusals that come before any agent saw the text (the reference client's set).</summary>
    public static readonly IReadOnlySet<string> UndeliveredReasons = new HashSet<string>(StringComparer.Ordinal)
    {
        "execution_not_ready", "stale_generation", "unsupported_control",
    };

    /// <summary>Reads a <c>session.redirect</c> / <c>session.steer</c> answer for the mode that sent it.</summary>
    public static CorrectionOutcome Outcome(JsonNode? result, BusyInputMode mode)
    {
        if (result?["voice_stopped"] is JsonValue stopped && stopped.TryGetValue<bool>(out var s) && s) return CorrectionOutcome.Dropped;
        var status = (result?["status"] as JsonValue)?.TryGetValue<string>(out var st) == true ? st : null;
        return status switch
        {
            "redirected" => CorrectionOutcome.Joined,
            // An accepted steer joins this turn after its running tool; a queued redirect is the next turn.
            "queued" => mode == BusyInputMode.Steer ? CorrectionOutcome.Joined : CorrectionOutcome.NextTurn,
            "rejected" when result?["delivered"] is JsonValue d && d.TryGetValue<bool>(out var delivered) && !delivered => CorrectionOutcome.Undelivered,
            _ => CorrectionOutcome.Refused,
        };
    }
}
