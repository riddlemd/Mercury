using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static Mercury.Core.Chat.TranscriptBuilder;

namespace Mercury.Core.Chat;

public enum ActivityKind { Sending, Waiting, Reviewing, Thinking, PreparingTool, RunningTool, Writing, Delegating, Status, NeedsInput }

/// <summary>What the agent is doing right now, in words: the line shown under a working turn instead of dots.
/// <see cref="Since"/> is when this step (kind and text) began, so a long silent step still shows its own clock.</summary>
public sealed record TurnActivity(ActivityKind Kind, string Text, string? Detail = null, int? Percent = null, int Step = 0, DateTimeOffset? Since = null);

/// <summary>
/// Reads a turn's side-channel events (the ones that never reach the transcript) into a <see cref="TurnActivity"/>:
/// waiting on the model, its own thinking, writing a tool call's arguments, running a tool with its progress,
/// a delegated sub-agent's work, the gateway's status lines (compacting, retrying a provider).
/// </summary>
public sealed partial class ActivityTracker
{
    private int _step;
    private int _subagents;
    private TurnActivity? _beforeInput;

    public TurnActivity? Current { get; private set; }

    /// <summary>Auto-compaction (or a manual /compress) is running: the line says so, and nothing else the turn sends
    /// replaces it until the gateway reports it finished (the reference client's fixed "Compacting…").</summary>
    public bool Compacting { get; private set; }

    /// <summary>What the activity line says while compacting.</summary>
    public const string CompactingLabel = "Compacting…";

    /// <summary>When the turn (or the send that starts it) began; the activity line counts from here.</summary>
    public DateTimeOffset? Started { get; private set; }

    public void Sending()
    {
        _step = 0;
        _subagents = 0;
        Started = DateTimeOffset.Now;
        Current = new TurnActivity(ActivityKind.Sending, "Sending", Since: Started);
    }

    public void Clear()
    {
        Current = null;
        Started = null;
        Compacting = false;
    }

    /// <summary>A prompt sent while a turn runs waits behind it; the running turn's line says so beneath its own work.</summary>
    /// <summary>A prompt waits on the person: the line says so until it is answered, then goes back to the work.</summary>
    public void AwaitingUser(PromptKind kind)
    {
        if (Current?.Kind != ActivityKind.NeedsInput) _beforeInput = Current;
        Set(ActivityKind.NeedsInput, kind switch { PromptKind.Clarify => "Waiting for your answer", PromptKind.Secret => "Waiting for a value from you", _ => "Waiting for your approval" });
    }

    /// <summary>The last prompt was answered: the work it paused carries on, on a fresh step clock.</summary>
    public void UserAnswered()
    {
        if (Current?.Kind != ActivityKind.NeedsInput) return;
        Current = _beforeInput is { } before ? before with { Since = DateTimeOffset.Now } : null;
        _beforeInput = null;
    }

    public void Queued() => Current = (Current ?? new TurnActivity(ActivityKind.Waiting, "Working", Since: DateTimeOffset.Now)) with { Detail = "Your next message is queued behind this turn" };

    /// <summary>Attaching to a turn already running: its clock counts from when it really began, when that is known.</summary>
    public void StartedAt(DateTimeOffset? started) => Started = started ?? Started ?? DateTimeOffset.Now;

    /// <summary>Applies one event; true when the line changed.</summary>
    public bool Apply(string type, JsonObject? p)
    {
        var before = Current;
        switch (type)
        {
            case "message.start":
                Started ??= DateTimeOffset.Now;
                _step = 0;
                Set(ActivityKind.Waiting, "Waiting for response");
                break;
            case "agent.step" when JsonNumber.Int(p?["iteration"]) is { } step:
                _step = step;
                // Each step after the first is another model call, made after the previous step's tools returned.
                if (step > 1 && Current?.Kind is not (ActivityKind.Delegating or ActivityKind.Reviewing)) Set(ActivityKind.Reviewing, "Reviewing tool output");
                else if (Current is not null && Current.Step != step) Current = Current with { Step = step };
                break;
            case "thinking.delta":
                // The gateway's spinner word is not progress: after a tool, "Reviewing tool output" (which becomes
                // "Continuing with …" as it lengthens) stays, as in the reference client.
                if (CleanThinking(Str(p, "text")) is { } label && Current?.Kind is null or ActivityKind.Waiting or ActivityKind.Thinking or ActivityKind.Sending)
                    Set(ActivityKind.Thinking, label);
                break;
            case "reasoning.delta":
                if (Current?.Kind != ActivityKind.Thinking || Current.Text != "Thinking") Set(ActivityKind.Thinking, "Thinking");
                break;
            case "tool.generating":
                Set(ActivityKind.PreparingTool, $"Preparing {ToolName(Str(p, "name"))}");
                break;
            case "tool.start":
                Set(ActivityKind.RunningTool, ActivityWording.ToolPending(p), Str(p, "context"));
                break;
            case "tool.progress":
            {
                var percent = JsonNumber.Int(p?["percent"]) ?? (JsonNumber.Read(p?["progress"]) is { } done && JsonNumber.Read(p?["total"]) is { } total and > 0 ? (int)(done * 100 / total) : null);
                Set(ActivityKind.RunningTool, ActivityWording.ToolPending(p, Current?.Text), Str(p, "message") ?? Current?.Detail, percent);
                break;
            }
            case "tool.complete":
                Set(ActivityKind.Reviewing, "Reviewing tool output");
                break;
            case "message.delta" when !string.IsNullOrEmpty(Str(p, "text")):
                if (Current?.Kind != ActivityKind.Writing) Set(ActivityKind.Writing, "Writing");
                break;
            case "subagent.start":
                _subagents++;
                Set(ActivityKind.Delegating, _subagents > 1 ? $"Delegating · {_subagents} sub-agents" : "Delegating", Str(p, "goal"));
                break;
            case "subagent.tool" or "subagent.progress":
                Set(ActivityKind.Delegating, _subagents > 1 ? $"Delegating · {_subagents} sub-agents" : "Delegating",
                    Str(p, "tool_name") is { } t ? $"{Str(p, "goal") ?? "sub-agent"} → {ToolName(t)}" : Str(p, "goal") ?? Current?.Detail);
                break;
            case "subagent.complete":
                _subagents = Math.Max(0, _subagents - 1);
                if (_subagents == 0) Set(ActivityKind.Reviewing, "Reviewing tool output", "the sub-agents' reports");
                break;
            case "status.update":
            {
                var kind = Str(p, "kind");
                var text = Str(p, "text");
                // compacting/compacted is auto-compaction's pair; a manual /compress says compressing/ready.
                if (kind is "compacting" or "compressing")
                {
                    Compacting = true;
                    Set(ActivityKind.Status, CompactingLabel, string.IsNullOrWhiteSpace(text) ? null : Trim(text!));
                    break;
                }
                if (kind is "compacted" or "ready")
                {
                    if (!Compacting) break;
                    Compacting = false;
                    Set(ActivityKind.Status, "Context compacted", null);
                    break;
                }
                if (kind is "heartbeat" || string.IsNullOrWhiteSpace(text)) break;
                Set(ActivityKind.Status, Trim(text!), null);
                break;
            }
            case "message.complete":
                Clear();
                break;
            case "session.info" when JsonNumber.Unix(p?["turn_started_at"]) is { } turnStarted:
                // The gateway's own clock for the turn; it wins over when this client happened to see it start.
                if (Current is not null && Started != turnStarted) { Started = turnStarted; return true; }
                break;
        }
        return before != Current;
    }

    private void Set(ActivityKind kind, string text, string? detail = null, int? percent = null)
    {
        // While compacting the label holds: the turn's other events (a heartbeat-like step, thinking) wait for it.
        if (Compacting && text != CompactingLabel) return;
        // A new step (another kind or another action) restarts the step clock; progress and detail keep it.
        var since = Current is { } c && c.Kind == kind && c.Text == text ? c.Since : DateTimeOffset.Now;
        var next = new TurnActivity(kind, text, string.IsNullOrWhiteSpace(detail) ? null : Trim(detail!), percent, _step, since);
        if (next != Current) Current = next;
    }

    // The gateway's spinner text is a face plus a verb ("(⌐■_■) deliberating...", ">⌐■-■ synthesizing"): drop
    // every leading token that is a bracketed face or holds no letter, keep the words.
    internal static string? CleanThinking(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var words = Kaomoji().Replace(text, "").Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .SkipWhile(w => !w.Any(char.IsAsciiLetter));
        var verb = string.Join(' ', words).Trim().TrimEnd('.', '…').Trim();
        if (verb.Length == 0) return null;
        return char.ToUpperInvariant(verb[0]) + verb[1..];
    }

    private static string ToolName(string? name) =>
        string.IsNullOrEmpty(name) ? "a tool" : name.StartsWith("mcp__", StringComparison.Ordinal) ? name.Split("__")[^1] : name;

    private static string Trim(string text)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Length <= 120 ? line : line[..119] + "…";
    }

    [GeneratedRegex(@"^\s*\([^)]{0,16}\)\s*")]
    private static partial Regex Kaomoji();
}
