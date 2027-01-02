using System.Text.Json.Nodes;
using Mercury.Core.Gateway;

namespace Mercury.Core.Chat;

public enum PromptKind { Approval, Clarify, Secret }

/// <summary>What a one-value prompt asks for (the gateway's <c>sudo</c>, <c>secret</c> and <c>vault.*</c> requests).</summary>
public enum SecretAsk { SudoPassword, EnvValue, VaultUnlock, SaveLogin, OneTimeCode }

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

    /// <summary>A <see cref="PromptKind.Secret"/> prompt: what it asks for. The value typed goes only into the frame's answer.</summary>
    public SecretAsk? Secret { get; init; }

    /// <summary>The name it is for: the env var, the password manager, the site.</summary>
    public string? SecretFor { get; init; }

    /// <summary>The card's heading for a one-value prompt.</summary>
    public string SecretTitle => Secret switch
    {
        SecretAsk.SudoPassword => "Password for sudo",
        SecretAsk.EnvValue => SecretFor is { } name ? $"Value for {name}" : "A value is needed",
        SecretAsk.VaultUnlock => SecretFor is { } manager ? $"Unlock {manager}" : "Unlock your password manager",
        SecretAsk.SaveLogin => SecretFor is { } site ? $"Save a login for {site}" : "Save a login",
        SecretAsk.OneTimeCode => SecretFor is { } site ? $"Code for {site}" : "One-time code",
        _ => "A value is needed",
    };

    /// <summary>True when what is typed is hidden (every kind except a one-time code).</summary>
    public bool SecretMasked => Secret != SecretAsk.OneTimeCode;
    public DateTimeOffset? Deadline { get; init; }

    /// <summary>The wait the gateway gave it (<c>timeout_s</c>): it starts again while someone is filling in the card.</summary>
    public double? TimeoutSeconds { get; init; }

    /// <summary>True when an id the gateway uses for this prompt (event id, frame id or queue id) is <paramref name="id"/>.</summary>
    public bool Answers(string? id) =>
        id is not null && (id == Id || id == QueueId || FrameId is JsonValue f && f.ToString() == id);

    /// <summary>What a choice says, in the reference client's words: Run, Reject, Allow this session, Always allow….</summary>
    public static string ChoiceLabel(string choice) => choice switch
    {
        "once" => "Run",
        "session" => "Allow this session",
        "always" => "Always allow…",
        "deny" => "Reject",
        _ => choice.Length > 0 ? char.ToUpperInvariant(choice[0]) + choice[1..] : choice,
    };

    // A plugin approve rule names a synthetic target ("<tool> (plugin approval rule)") while the real change sits in
    // the description: the card shows the description then, as it does when there is no command at all.
    private static readonly System.Text.RegularExpressions.Regex SyntheticCommand = new(@"^<[^>]+> \(", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>The card shows the description instead of the command (no command, or a synthetic one).</summary>
    public bool ShowsDescription => Command?.Trim() is not { Length: > 0 } command || SyntheticCommand.IsMatch(command);

    /// <summary>The text in the card's box: the command, or the description when that is what explains it.</summary>
    public string Details => (ShowsDescription ? Description : Command)?.Trim() ?? "";

    /// <summary>The card's small heading.</summary>
    public string Heading => ShowsDescription ? "Command details" : "Command";

    /// <summary>The agent's marked pick ends with this; the card shows it dimmed after the option.</summary>
    public const string RecommendedTag = "(Recommended)";

    /// <summary>An option split into what it says and whether the agent recommends it.</summary>
    public static (string Text, bool Recommended) SplitRecommended(string choice) =>
        choice.EndsWith(RecommendedTag, StringComparison.Ordinal) ? (choice[..^RecommendedTag.Length].TrimEnd(), true) : (choice, false);

    /// <summary>The letter key of an option: A, B, C ….</summary>
    public static string LetterFor(int index) => ((char)('A' + index)).ToString();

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
            TimeoutSeconds = JsonNumber.Read(p["timeout_s"]) is { } ts && ts > 0 ? ts : null,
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
            // One-value prompts; a person answers each with {value}, and "" declines.
            case "sudo":
                return OneValue(request, SecretAsk.SudoPassword, null, command: Str(p, "command"), text: "The agent's command needs your sudo password. It goes to this run only.");
            case "secret":
                return OneValue(request, SecretAsk.EnvValue, Str(p, "env_var"), text: Str(p, "prompt"));
            case "vault.unlock_prompt":
                return OneValue(request, SecretAsk.VaultUnlock, Str(p, "display_name") ?? Str(p, "backend"), text: "Its master password unlocks it for this chat.");
            case "vault.save_login":
                return OneValue(request, SecretAsk.SaveLogin, Str(p, "site") ?? Str(p, "origin"), text: Str(p, "origin"));
            case "vault.code":
                return OneValue(request, SecretAsk.OneTimeCode, Str(p, "site"), text: Str(p, "hint") ?? "The code from your authenticator or messages.");
            default:
                return null;
        }
    }

    private static PendingPrompt OneValue(GatewayServerRequest request, SecretAsk ask, string? name, string? command = null, string? text = null) => new()
    {
        Id = request.Id.ToString(), Kind = PromptKind.Secret, FrameId = request.Id, Secret = ask, SecretFor = name,
        Command = command, Description = text,
    };

    /// <summary>The frame's answer for a one-value prompt: the value, or for a login to save, its identifier and password as JSON.</summary>
    public static string SecretAnswer(SecretAsk ask, string value, string? identifier = null) => ask == SecretAsk.SaveLogin
        ? new JsonObject { ["identifier"] = identifier ?? "", ["password"] = value }.ToJsonString()
        : value;

    private static bool Flag(JsonObject p, string key, bool fallback) =>
        p[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : fallback;

    private static IReadOnlyList<string> Strings(JsonNode? node) =>
        node is JsonArray a ? [.. a.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null).OfType<string>()] : [];

    private static string? Str(JsonObject? o, string key) =>
        o?[key] is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0 ? s : null;
}
