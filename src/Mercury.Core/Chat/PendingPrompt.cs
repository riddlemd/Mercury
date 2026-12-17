using System.Text.Json.Nodes;
using Mercury.Core.Gateway;

namespace Mercury.Core.Chat;

public enum PromptKind { Approval, Clarify }

/// <summary>One question of a clarify prompt; <see cref="Choices"/> empty means free text only.</summary>
public sealed record PromptQuestion(string Id, string Question, IReadOnlyList<string> Choices, bool MultiSelect);

/// <summary>
/// The agent waiting on the person: a command to approve or a question to answer. It reaches the client one of two
/// ways and is answered the same way back: an <c>approval.request</c>/<c>clarify.request</c> event (answered by the
/// <c>approval.respond</c>/<c>clarify.respond</c> RPC) or a request frame sent to this window (answered by its response).
/// </summary>
public sealed record PendingPrompt
{
    public required string Id { get; init; }
    public required PromptKind Kind { get; init; }

    /// <summary>Set when the prompt came as a request frame: the frame's id, answered through its response.</summary>
    public JsonNode? FrameId { get; init; }

    /// <summary>The approval queue's id for a request frame (the id its <c>approval.settled</c> names).</summary>
    public string? QueueId { get; init; }

    public long ExecutionGeneration { get; init; }
    public string? Command { get; init; }
    public string? Description { get; init; }

    /// <summary>Approval choices as the gateway names them: once, session, always, deny.</summary>
    public IReadOnlyList<string> Choices { get; init; } = [];

    public IReadOnlyList<PromptQuestion> Questions { get; init; } = [];
    public DateTimeOffset? Deadline { get; init; }

    /// <summary>True when an id the gateway uses for this prompt (event id, frame id or queue id) is <paramref name="id"/>.</summary>
    public bool Answers(string? id) =>
        id is not null && (id == Id || id == QueueId || FrameId is JsonValue f && f.ToString() == id);

    /// <summary>What a choice says on its button.</summary>
    public static string ChoiceLabel(string choice) => choice switch
    {
        "once" => "Allow once",
        "session" => "Allow this session",
        "always" => "Always allow",
        "deny" => "Deny",
        _ => choice.Length > 0 ? char.ToUpperInvariant(choice[0]) + choice[1..] : choice,
    };

    /// <summary>An <c>approval.request</c>/<c>clarify.request</c> event payload, or a snapshot's <c>prompts</c> entry.</summary>
    public static PendingPrompt? FromEvent(JsonObject? p)
    {
        if (p is null || Str(p, "prompt_id") is not { } id) return null;
        var kind = Str(p, "kind") == "clarify" ? PromptKind.Clarify : PromptKind.Approval;
        var deadline = JsonNumber.Read(p["timeout_s"]) is { } t && t > 0 ? DateTimeOffset.Now.AddSeconds(t) : (DateTimeOffset?)null;
        return new PendingPrompt
        {
            Id = id,
            Kind = kind,
            ExecutionGeneration = JsonNumber.Long(p["execution_generation"]) ?? 0,
            Command = Str(p, "command"),
            Description = Str(p, "description"),
            Choices = kind == PromptKind.Approval ? Strings(p["choices"]) : [],
            Questions = kind == PromptKind.Clarify
                ? [new PromptQuestion(id, Str(p, "question") ?? "", Strings(p["choices"]), p["multi_select"] is JsonValue m && m.TryGetValue<bool>(out var multi) && multi)]
                : [],
            Deadline = deadline,
        };
    }

    /// <summary>An <c>approval</c>/<c>clarify</c> request frame; null for any other method.</summary>
    public static PendingPrompt? FromRequest(GatewayServerRequest request)
    {
        var p = request.Params;
        var frameId = request.Id.ToString();
        switch (request.Method)
        {
            case "approval":
                var choices = Strings(p["choices"]);
                if (choices.Count == 0)
                {
                    // The frame may name only what is forbidden; the full set is what the gateway's own prompt offers.
                    var mayRemember = !(p["smart_denied"] is JsonValue sd && sd.TryGetValue<bool>(out var denied) && denied);
                    choices = [.. new[] { "once", "deny" },
                        .. mayRemember && Flag(p, "allow_session", true) ? ["session"] : Array.Empty<string>(),
                        .. mayRemember && Flag(p, "allow_permanent", true) ? ["always"] : Array.Empty<string>()];
                }
                return new PendingPrompt
                {
                    Id = frameId, Kind = PromptKind.Approval, FrameId = request.Id, QueueId = Str(p, "request_id"),
                    Command = Str(p, "command"), Description = Str(p, "description"), Choices = choices,
                };
            case "clarify":
                var questions = (p["questions"] as JsonArray ?? []).OfType<JsonObject>()
                    .Where(q => Str(q, "qid") is not null)
                    .Select(q => new PromptQuestion(Str(q, "qid")!, Str(q, "question") ?? "", Strings(q["choices"]),
                        q["multi_select"] is JsonValue m && m.TryGetValue<bool>(out var multi) && multi))
                    .ToList();
                return questions.Count == 0 ? null : new PendingPrompt { Id = frameId, Kind = PromptKind.Clarify, FrameId = request.Id, Questions = questions };
            default:
                return null;
        }
    }

    private static bool Flag(JsonObject p, string key, bool fallback) =>
        p[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : fallback;

    private static IReadOnlyList<string> Strings(JsonNode? node) =>
        node is JsonArray a ? [.. a.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null).OfType<string>()] : [];

    private static string? Str(JsonObject? o, string key) =>
        o?[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
}
