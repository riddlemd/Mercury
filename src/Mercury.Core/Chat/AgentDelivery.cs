using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Mercury.Core.Chat;

public enum LetterStatus { Sending, Queued, Answered, Unanswered, Failed }

/// <summary>A teammate's answer (or why none came) to one <c>message_agent</c> delivery, read from the sender's
/// "Background process finished" notice.</summary>
public sealed record AgentReply(string? DeliveryId, string? ProcessId, string? To, string Status, string? Text, string? Error, string? Outcome, DateTimeOffset? At = null)
{
    public bool Settled => Status == "settled";
}

/// <summary>One teammate a letter went to, with the tool's per-target ack and the teammate's answer once it arrived.</summary>
public sealed record LetterTarget(string Handle, string? DeliveryId, string? Error, AgentReply? Reply);

/// <summary>A <c>message_agent</c> call presented as a letter: who, what was asked, the message, and where it stands.</summary>
public sealed record AgentLetter(
    IReadOnlyList<LetterTarget> Targets, string Message, string? Expecting, string? Constraints, bool ExpectsReply,
    DateTimeOffset? At, LetterStatus Status, string? Refusal, string? RefusalCode)
{
    public string StatusLabel => Status switch
    {
        LetterStatus.Sending => "Sending",
        LetterStatus.Queued => "Queued",
        LetterStatus.Answered => "Answered",
        LetterStatus.Unanswered => "Not answered",
        _ => "Failed",
    };
}

/// <summary>What a notice's raw text says about deliveries: the answers it carries and how many of its blocks are
/// something else (a batch notice mixes in unrelated processes).</summary>
public sealed record NoticeReply(IReadOnlyList<AgentReply> Replies, int OtherBlocks);

/// <summary>
/// The sender-side view of the <c>message_agent</c> tool: its call and ack become a letter card, and the teammate's
/// answer, which Hermes delivers later as a "Background process finished" notice, is attached to the same card
/// (paired by <c>delivery_id</c>, else by the process id the ack named) so the notice itself need not show.
/// </summary>
public static partial class AgentDelivery
{
    public const string ToolName = "message_agent";

    /// <summary>The Mercury plugin's twin of <c>message_agent</c> for chats other than Bot Chat (same arguments and ack).</summary>
    public const string PluginToolName = "agent_message";

    public static bool IsMessageTool(string? name) => name is ToolName or PluginToolName;

    /// <summary>The call as a letter; null for another tool, a <c>cancel</c> call (not a message) or a call with no
    /// message or target.</summary>
    public static AgentLetter? Letter(ToolPart tool)
    {
        if (!IsMessageTool(tool.Name) || Object(tool.Args) is not { } args) return null;
        if (Truthy(args["cancel"])) return null;
        var message = Text(args["message"]);
        var handles = Handles(args["target"]);
        if (message is null || handles.Count == 0) return null;
        var expects = !Falsy(args["expects_reply"]);

        var ack = ReadAck(tool);
        var targets = handles.Select(h => ack.For(h, handles.Count)).Select(t => t with { Reply = ReplyFor(tool, t, ack, handles.Count) }).ToList();
        var status = StatusOf(tool, ack, targets, expects);
        return new AgentLetter(targets, message, Text(args["expecting"]), Text(args["constraints"]), expects, tool.At, status,
            ack.Failed ? ack.Error : null, ack.Failed ? ack.Code : null);
    }

    /// <summary>The answers inside a notice's raw text (<c>[IMPORTANT: Background process proc_… completed … Output: {json}]</c>).
    /// Null when no block carries a delivery outcome.</summary>
    public static NoticeReply? ParseReplyNotice(string? content)
    {
        if (string.IsNullOrEmpty(content) || !content.StartsWith("[IMPORTANT: Background process", StringComparison.Ordinal)) return null;
        var replies = new List<AgentReply>();
        var other = 0;
        foreach (var block in BlockSplit().Split(content))
        {
            var found = BlockReplies(block);
            if (found.Count == 0) other++;
            else replies.AddRange(found);
        }
        return replies.Count == 0 ? null : new NoticeReply(replies, other);
    }

    /// <summary>Attaches each delivery notice's answers to the letters they belong to and folds a notice whose
    /// answers all found their letter. Safe to run again after any change to the list.</summary>
    public static void Attach(IReadOnlyList<ChatMessage> messages)
    {
        var calls = new List<(int At, ChatMessage Owner, ToolPart Tool, Ack Ack, AgentLetter Letter)>();
        for (var i = 0; i < messages.Count; i++)
            foreach (var tool in messages[i].Parts.OfType<ToolPart>())
                if (Letter(tool) is { } letter) calls.Add((i, messages[i], tool, ReadAck(tool), letter));
        for (var n = 0; n < messages.Count; n++)
        {
            var notice = messages[n];
            if (notice.DeliveryReply is not { } reply) continue;
            var all = true;
            foreach (var answer in reply.Replies)
            {
                var call = calls.FirstOrDefault(c => c.Ack.Owns(answer));
                // The gateway's stored transcript leaves a tool result out, so a stored call has no ids to pair on:
                // the answer then goes to the earliest call before it that still waits and was sent to that teammate.
                if (call.Tool is null) call = calls.FirstOrDefault(c => c.At < n && c.Tool.Holds(answer));
                if (call.Tool is null) call = calls.FirstOrDefault(c => c.At < n && !c.Ack.Identified && c.Letter.ExpectsReply && (c.Tool.Replies.Count == 0 || (answer.To is not null && c.Tool.Replies.All(r => r.To != answer.To)))
                    && (answer.To is null || c.Letter.Targets.Any(t => t.Handle == answer.To)));
                if (call.Tool is null) { all = false; continue; }
                call.Tool.SetReply(call.Owner, answer with { At = notice.Timestamp });
            }
            notice.Folded = all && reply.OtherBlocks == 0;
        }
    }

    /// <summary>The first line of an answer, markdown marks and all stripped, cut to <paramref name="max"/> characters.</summary>
    public static string FirstLine(string? text, int max = 80)
    {
        foreach (var raw in (text ?? "").Split('\n'))
        {
            var line = Marks().Replace(raw.Trim(), "").Trim();
            if (line.Length == 0 || line.All(c => c is '-' or '=' or '_' or '`')) continue;
            return line.Length <= max ? line : line[..(max - 1)].TrimEnd() + "…";
        }
        return "";
    }

    /// <summary>"under a minute later", "4 min later", "2 h later", "3 d later".</summary>
    public static string Later(TimeSpan gap) => gap.TotalMinutes switch
    {
        < 1 => "under a minute later",
        < 60 => $"{(int)gap.TotalMinutes} min later",
        < 1440 => $"{(int)gap.TotalHours} h later",
        _ => $"{(int)gap.TotalDays} d later",
    };

    /// <summary>A routing alias as one name: <c>@Scribe</c>, <c>scribe@laptop</c>, <c>peer/scribe</c> all read <c>scribe</c>.</summary>
    public static string Handle(string target)
    {
        var t = target.Trim().TrimStart('@');
        var at = t.LastIndexOf('@');
        if (at > 0) t = t[..at];
        var slash = t.LastIndexOf('/');
        if (slash >= 0) t = t[(slash + 1)..];
        return t.Trim().ToLowerInvariant();
    }

    private static List<string> Handles(JsonNode? target)
    {
        IEnumerable<string> raw = target switch
        {
            JsonArray a => a.Select(Text).OfType<string>().SelectMany(s => s.Split(',')),
            _ => (Text(target) ?? "").Split(','),
        };
        return raw.Select(Handle).Where(h => h.Length > 0).Distinct().ToList();
    }

    private static LetterStatus StatusOf(ToolPart tool, Ack ack, List<LetterTarget> targets, bool expects)
    {
        if (ack.Failed || (tool.Status == ToolStatus.Failed && !ack.Present)) return LetterStatus.Failed;
        if (!ack.Present && tool.Status == ToolStatus.Running) return LetterStatus.Sending;
        var sent = targets.Where(t => t.Error is null).ToList();
        if (sent.Count == 0) return LetterStatus.Failed;
        if (sent.Any(t => t.Reply is null)) return LetterStatus.Queued;
        if (sent.All(t => t.Reply!.Settled)) return LetterStatus.Answered;
        return sent.Any(t => t.Reply!.Status is "failed" or "cancelled" or "ambiguous") ? LetterStatus.Failed : LetterStatus.Unanswered;
    }

    private static AgentReply? ReplyFor(ToolPart tool, LetterTarget target, Ack ack, int count)
    {
        // Newest first: a later notice (the plugin's reply keeper) supersedes a pending one for the same delivery.
        foreach (var reply in tool.Replies.Reverse())
        {
            if (target.DeliveryId is not null && reply.DeliveryId == target.DeliveryId) return reply;
            if (reply.DeliveryId is null && reply.ProcessId is not null && reply.ProcessId == ack.ProcessId) return reply;
            if (!ack.Identified && (count == 1 || reply.To == target.Handle)) return reply;
        }
        return null;
    }

    private sealed record Ack(bool Present, bool Failed, string? Error, string? Code, string? ProcessId, string? DeliveryId, string? To,
        IReadOnlyList<(string Handle, string? DeliveryId, string? Error)> FanOut)
    {
        /// <summary>The ack names a delivery or process an answer can be matched to.</summary>
        public bool Identified => DeliveryId is not null || ProcessId is not null || FanOut.Count > 0;

        public LetterTarget For(string handle, int count)
        {
            if (!Present) return new LetterTarget(handle, null, null, null);
            if (FanOut.Count > 0)
            {
                var own = FanOut.FirstOrDefault(f => f.Handle == handle);
                return own.Handle is null ? new LetterTarget(handle, null, Failed ? Error : null, null) : new LetterTarget(handle, own.DeliveryId, own.Error, null);
            }
            var single = count == 1 || To is null || Handle(To) == handle;
            return new LetterTarget(handle, single ? DeliveryId : null, Failed && single ? Error : null, null);
        }

        /// <summary>Does this answer answer this call? By delivery id, else (a runner that printed none) by process id.</summary>
        public bool Owns(AgentReply reply)
        {
            if (reply.DeliveryId is not null) return DeliveryId == reply.DeliveryId || FanOut.Any(f => f.DeliveryId == reply.DeliveryId);
            return reply.ProcessId is not null && reply.ProcessId == ProcessId;
        }
    }

    // A tool result that queued nothing: a failed or cancelled status, or an error with no status (a refusal).
    // `ambiguous` stays "sent": the delivery may have landed.
    private static Ack ReadAck(ToolPart tool)
    {
        var none = new Ack(false, false, null, null, null, null, null, []);
        if (string.IsNullOrWhiteSpace(tool.Result)) return none;
        if (Object(tool.Result) is not { } o)
            return tool.Status == ToolStatus.Failed ? none with { Present = true, Failed = true, Error = tool.Result.Trim() } : none;
        var status = Text(o["status"]);
        var error = Text(o["error"]);
        var fan = o["fan_out"] is JsonArray a
            ? a.OfType<JsonObject>().Select(f => (Handle(Text(f["to"]) ?? ""), Text(f["delivery_id"]), Text(f["error"]))).ToList()
            : [];
        var failed = status is not null ? status is "failed" or "cancelled" : error is not null;
        if (status is null && error is null && fan.Count == 0 && Text(o["delivery_id"]) is null) return none;
        return new Ack(true, failed, error ?? Text(o["detail"]), Text(o["reason"]), Text(o["process_id"]), Text(o["delivery_id"]), Text(o["to"]), fan);
    }

    private static List<AgentReply> BlockReplies(string block)
    {
        var list = new List<AgentReply>();
        var process = Process().Match(block) is { Success: true } m ? m.Groups[1].Value : null;
        var at = block.IndexOf("\nOutput:\n", StringComparison.Ordinal);
        if (at < 0) return list;
        if (FirstValue(block[(at + 9)..]) is JsonObject o)
        {
            if (o["replies"] is JsonArray replies)
            {
                foreach (var r in replies.OfType<JsonObject>()) list.Add(ReplyOf(r, process, null));
            }
            else if (Text(o["delivery_id"]) is not null || Text(o["outcome"]) is not null)
            {
                // A single runner never names its teammate: the outcome line ("@scribe answered.") or the runner's
                // "-p <profile>" argument does.
                var one = ReplyOf(o, process, Text(o["outcome"]));
                var hint = OutcomeWho().Match(one.Outcome ?? "") is { Success: true } w ? w.Groups[1].Value
                    : RunnerProfile().Match(block[..at]) is { Success: true } p ? p.Groups[1].Value : null;
                list.Add(hint is null || hint == "default" ? one : one with { To = Handle(hint) });
            }
        }
        if (list.Count == 0 && PeerDm().Match(block[..at]) is { Success: true } peer) list.AddRange(PeerReply(block[(at + 9)..], peer.Groups[1].Value, block, process));
        return list;
    }

    // `hermes peer dm` prints the peer's answer as plain text, or why it can't come back on this call (the peer kept the
    // message in its own Bot Chat: no answer yet, the Mercury plugin's reply keeper brings it later).
    private static IEnumerable<AgentReply> PeerReply(string output, string target, string block, string? process)
    {
        var end = output.LastIndexOf("\n]", StringComparison.Ordinal);
        var text = (end >= 0 ? output[..end] : output).Trim();
        if (text.Length == 0 || text.Contains("The reply cannot come back on this call", StringComparison.Ordinal)) yield break;
        var ok = ExitCode().Match(block) is { Success: true } c && c.Groups[1].Value == "0";
        yield return new AgentReply(null, process, Handle(target), ok ? "settled" : "failed", ok ? text : null, ok ? null : text, null);
    }

    private static AgentReply ReplyOf(JsonObject o, string? process, string? outcome)
    {
        var status = Text(o["status"]) ?? (Text(o["error"]) is null ? "settled" : "failed");
        var reply = Text(o["reply"]);
        return new AgentReply(Text(o["delivery_id"]), process, Text(o["to"]) is { } to ? Handle(to) : null, status, reply,
            Text(o["error"]) ?? Text(o["detail"]), outcome ?? Text(o["outcome"]));
    }

    // The runner prints one JSON value, then the gateway's closing bracket and footer follow it.
    private static JsonNode? FirstValue(string text)
    {
        var start = text.IndexOf('{');
        if (start < 0) return null;
        try
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(text[start..]));
            return JsonNode.Parse(ref reader);
        }
        catch (JsonException) { return null; }
    }

    private static JsonObject? Object(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var node = JsonNode.Parse(json);
            // Args and results sometimes arrive as JSON text inside JSON text.
            return node is JsonValue v && v.TryGetValue<string>(out var inner) ? Object(inner) : node as JsonObject;
        }
        catch (JsonException) { return null; }
    }

    private static string? Text(JsonNode? n) =>
        n is JsonValue v && v.TryGetValue<string>(out var s) && s.Trim().Length > 0 ? s.Trim() : null;

    private static bool Truthy(JsonNode? n) => n switch
    {
        JsonValue v when v.TryGetValue<bool>(out var b) => b,
        JsonValue v when v.TryGetValue<string>(out var s) => s.Trim().Length > 0 && !s.Trim().Equals("false", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    private static bool Falsy(JsonNode? n) => n switch
    {
        JsonValue v when v.TryGetValue<bool>(out var b) => !b,
        JsonValue v when v.TryGetValue<string>(out var s) => s.Trim().Equals("false", StringComparison.OrdinalIgnoreCase) || s.Trim() == "0",
        _ => false,
    };

    [GeneratedRegex(@"\n\n(?=\[IMPORTANT: )")]
    private static partial Regex BlockSplit();

    [GeneratedRegex(@"^@([\w.\-]+) ")]
    private static partial Regex OutcomeWho();

    [GeneratedRegex(@"\s-p ([\w.\-]+)\s*$", RegexOptions.Multiline)]
    private static partial Regex RunnerProfile();

    [GeneratedRegex(@"^\[IMPORTANT: Background process (proc_\w+)")]
    private static partial Regex Process();

    [GeneratedRegex(@"\speer dm ([\w.\-]+(?:/[\w.\-]+)?)\s*$", RegexOptions.Multiline)]
    private static partial Regex PeerDm();

    [GeneratedRegex(@"\(exit code (-?\d+)")]
    private static partial Regex ExitCode();

    [GeneratedRegex(@"^(?:#{1,6}\s+|>\s*|[-*+]\s+|\d+\.\s+)|\*\*|__|`")]
    private static partial Regex Marks();
}
