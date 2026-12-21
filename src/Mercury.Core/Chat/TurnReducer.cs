using System.Text.Json;
using System.Text.Json.Nodes;
using Mercury.Core.Gateway;
using static Mercury.Core.Chat.TranscriptBuilder;

namespace Mercury.Core.Chat;

/// <summary>How much an applied event changed: nothing, streamed text (coalesce the repaint), or structure (repaint now).</summary>
public enum TurnChange { None, Text, Structure }

/// <summary>
/// Applies one session's turn events to its bubbles. Replay-safe: a delta is placed by its <c>(turn_id, segment,
/// offset)</c>, so a re-sent or overlapping frame never paints twice; tool events are keyed by <c>tool_id</c>, so a late
/// <c>tool.complete</c> finds its own call even after the bubble moved on.
/// </summary>
public sealed class TurnReducer(List<ChatMessage> messages)
{
    private string? _turnId;
    private int _segment = -1;
    private int _segmentEnd;
    private int _sequence;
    private DateTimeOffset? _promptAt;

    /// <summary>How long after a send a "not running" report is taken as the turn not having started yet.</summary>
    public static readonly TimeSpan PreTurnGrace = TimeSpan.FromSeconds(15);

    /// <summary>A turn is streaming: the composer shows Stop and the panel shows Working.</summary>
    public bool TurnLive { get; private set; }

    /// <summary>The latest turn start confirmed none of this view's own prompts: someone else's message began it, and
    /// its stored user row has not been shown.</summary>
    public bool UnpromptedStart { get; private set; }

    /// <summary>
    /// Drops the bubbles from <paramref name="index"/> on: an edit or retry rewound them on the gateway. The gateway
    /// rewinds only an idle chat, so no turn is live after it, whatever end this view has yet to hear.
    /// </summary>
    public void Truncate(int index)
    {
        if (index < 0 || index > messages.Count) return;
        messages.RemoveRange(index, messages.Count - index);
        TurnLive = false;
        _turnId = null;
        _segment = -1;
        _segmentEnd = 0;
    }

    public TurnChange Apply(GatewayEvent e)
    {
        var p = e.Payload as JsonObject;
        switch (e.Type)
        {
            case "message.start":
            {
                var turnId = Str(p, "turn_id");
                // A re-sent start for the turn already streaming changes nothing.
                if (turnId is not null && turnId == _turnId && Live is not null) return TurnChange.None;
                // A new turn while an older one still looks live: that one's end was lost, so it is over now.
                if (Live is { } stale) SettleBubble(stale, interrupted: false);
                // A turn the gateway started itself (a subagent or process finished) opens with its notice, not a
                // message of the person's; a queued copy of the same text shown as theirs is replaced.
                if (Str(p, "display_kind") is var kind && GatewayNotice.IsNotice(kind))
                {
                    var text = Str(p, "text");
                    messages.RemoveAll(m => m is { Role: ChatRole.User, RowId: null } && text is not null && m.PlainText == text.Trim());
                    // A live start carries the card's title at the top level; a stored row nests it in display_metadata.
                    var meta = p?["display_metadata"] ?? (Str(p, "display_text") is { } title ? new JsonObject { ["display_text"] = title } : null);
                    messages.Add(NoticeMessage($"notice-{turnId ?? Guid.NewGuid().ToString("N")}", kind!, meta, text, null, DateTimeOffset.Now));
                    AgentDelivery.Attach(messages);
                }
                UnpromptedStart = !GatewayNotice.IsNotice(kind) && kind != GatewayNotice.Hidden && !ConfirmPrompt();
                _turnId = turnId;
                _segment = -1;
                _segmentEnd = 0;
                TurnLive = true;
                OpenTurn();
                return TurnChange.Structure;
            }
            case "message.delta":
                return ApplyDelta(p);
            case "message.interim":
            {
                if (Live is not { } turn || turn.Parts.LastOrDefault() is not TextPart text || text.Sealed) return TurnChange.None;
                var segment = Int(p?["segment"]);
                if (segment is { } s && Str(p, "turn_id") == _turnId && s < _segment) return TurnChange.None;
                text.Sealed = true;
                turn.Touch(text);
                return TurnChange.Structure;
            }
            case "reasoning.delta":
            case "reasoning.available":
            {
                var chunk = Str(p, "text");
                if (string.IsNullOrEmpty(chunk)) return TurnChange.None;
                var turn = Live ?? OpenTurn();
                var part = turn.Parts.LastOrDefault() as ReasoningPart;
                if (part is null) turn.Parts.Add(part = new ReasoningPart());
                part.Text = e.Type == "reasoning.available" ? chunk : part.Text + chunk;
                turn.Touch(part);
                return TurnChange.Text;
            }
            case "tool.start":
            {
                if (Str(p, "tool_id") is not { } id) return TurnChange.None;
                if (FindTool(id) is not null) return TurnChange.None; // re-delivered
                var turn = Live ?? OpenTurn();
                TurnLive = true;
                var tool = new ToolPart
                {
                    ToolId = id, Name = Str(p, "name") ?? Str(p, "tool_name") ?? "tool", Context = Str(p, "context"),
                    Args = p?["args"]?.ToJsonString(), Status = ToolStatus.Running, At = DateTimeOffset.Now, Labels = ToolLabel.Read(p?["labels"]),
                };
                turn.Parts.Add(tool);
                turn.Touch(tool);
                return TurnChange.Structure;
            }
            case "tool.complete":
            {
                if (Str(p, "tool_id") is not { } id) return TurnChange.None;
                var (owner, tool) = FindTool(id) ?? Adopt(p!, id);
                tool.Status = p?["is_error"]?.GetValueKind() == JsonValueKind.True ? ToolStatus.Failed : ToolStatus.Done;
                tool.Result = Str(p, "result_text") ?? Str(p, "summary") ?? (p?["result"] is { } r ? AsText(r) : tool.Result);
                tool.DurationS = JsonNumber.Read(p?["duration_s"]) ?? tool.DurationS;
                tool.InlineDiff = Str(p, "inline_diff") ?? Str(p?["tool_result_metadata"] as JsonObject, "inline_diff") ?? tool.InlineDiff;
                tool.Context ??= Str(p, "context");
                if (ToolLabel.Read(p?["labels"]) is { Count: > 0 } labels) tool.Labels = labels;
                owner.Touch(tool);
                return TurnChange.Structure;
            }
            case "message.complete":
                return Complete(p);
            case "session.info" when IsNotRunning(p) && TurnLive:
                // "Not running" right after a send is the gateway reporting before the turn began; later, it means
                // the turn ended and its final frame was lost, so whatever still looks live is over.
                if (_promptAt is { } sent && DateTimeOffset.Now - sent < PreTurnGrace && Live is null) return TurnChange.None;
                if (Live is { } orphan) SettleBubble(orphan, interrupted: false);
                TurnLive = false;
                return TurnChange.Structure;
            default:
                return TurnChange.None;
        }
    }

    /// <summary>The sent prompt bubble, shown before the gateway confirms it.</summary>
    public ChatMessage AddPrompt(string text, IEnumerable<MessageAttachment>? attachments = null)
    {
        var prompt = new ChatMessage { Id = $"local-{Guid.NewGuid():N}", Role = ChatRole.User, Unconfirmed = true, Timestamp = DateTimeOffset.Now };
        prompt.Parts.Add(new TextPart { Text = text });
        if (attachments is not null) prompt.Attachments.AddRange(attachments);
        messages.Add(prompt);
        TurnLive = true;
        _promptAt = DateTimeOffset.Now;
        return prompt;
    }

    /// <summary>The submit failed: the prompt shows why, and no turn is waited for.</summary>
    public void FailPrompt(ChatMessage prompt, string error)
    {
        prompt.Error = error;
        prompt.Touch();
        if (Live is null) TurnLive = false;
    }

    /// <summary>A message for the running turn (a redirect or steer), shown before the gateway answers. Until it is
    /// taken, the reply keeps streaming into its own bubble above it.</summary>
    public ChatMessage AddCorrection(string text)
    {
        var correction = new ChatMessage { Id = $"local-{Guid.NewGuid():N}", Role = ChatRole.User, Unconfirmed = true, Timestamp = DateTimeOffset.Now };
        correction.Parts.Add(new TextPart { Text = text });
        messages.Add(correction);
        return correction;
    }

    /// <summary>
    /// The running turn took the correction: the reply so far closes where it stands, the correction follows it,
    /// and what the turn says next opens a new bubble below. Running tools stay running; their results still land.
    /// </summary>
    public void JoinCorrection(ChatMessage correction)
    {
        if (Live is { } reply)
        {
            reply.Pending = false;
            foreach (var text in reply.Parts.OfType<TextPart>()) text.Sealed = true;
            reply.Touch();
        }
        messages.Remove(correction);
        messages.Add(correction);
        correction.Unconfirmed = false;
        correction.Touch();
        TurnLive = true;
    }

    /// <summary>The correction never reached the turn: its bubble goes, the reply above carries on untouched.</summary>
    public void DropCorrection(ChatMessage correction) => messages.Remove(correction);

    /// <summary>
    /// A queued message's turn started: its bubble joins the transcript, confirmed. A reply still marked live is over
    /// (the gateway starts one turn at a time), and an opened-but-empty reply bubble moves below the prompt.
    /// </summary>
    public ChatMessage AddStartedPrompt(string text, IReadOnlyList<MessageAttachment>? attachments = null)
    {
        if (Live is { Parts.Count: > 0 } stale) SettleBubble(stale, interrupted: false);
        var prompt = new ChatMessage { Id = $"queued-{Guid.NewGuid():N}", Role = ChatRole.User, Timestamp = DateTimeOffset.Now };
        // Sent from here, its attachments are known; queued elsewhere, they ride the text as refs. Either way the
        // refs never show as typed text.
        var (typed, refs) = Attachments.Split(text);
        prompt.Parts.Add(new TextPart { Text = typed });
        prompt.Attachments.AddRange(attachments is { Count: > 0 } ? attachments : refs);
        var at = messages.Count > 0 && messages[^1] is { Role: ChatRole.Assistant, Pending: true, Parts.Count: 0 } ? messages.Count - 1 : messages.Count;
        messages.Insert(at, prompt);
        TurnLive = true;
        return prompt;
    }

    /// <summary>Stop was confirmed or the turn's end was lost: settle whatever is still streaming.</summary>
    private static void SettleBubble(ChatMessage turn, bool interrupted)
    {
        turn.Pending = false;
        turn.Interrupted |= interrupted;
        // A reply's time is when it finished, as the reference client's hover time shows it.
        turn.Timestamp = DateTimeOffset.Now;
        foreach (var tool in turn.Parts.OfType<ToolPart>().Where(t => t.Status == ToolStatus.Running)) tool.Status = ToolStatus.Failed;
        turn.Touch();
    }

    // The turn still streaming: the last pending assistant bubble, wherever it sits. A prompt sent mid-turn lands
    // after it, so "the last message" is the user's and must not orphan the running reply.
    private ChatMessage? Live
    {
        get
        {
            for (var i = messages.Count - 1; i >= 0; i--)
            {
                if (messages[i] is { Role: ChatRole.Assistant, Pending: true } m) return m;
                // Only bounds the scan: nothing before a confirmed prompt can still be live (a new turn settles the old).
                if (messages[i] is { Role: ChatRole.User, Unconfirmed: false }) return null;
            }
            return null;
        }
    }

    private ChatMessage OpenTurn()
    {
        var turn = new ChatMessage { Id = $"live-{_turnId ?? Guid.NewGuid().ToString("N")}-{_sequence++}", Role = ChatRole.Assistant, Pending = true, Timestamp = DateTimeOffset.Now };
        messages.Add(turn);
        return turn;
    }

    private bool ConfirmPrompt()
    {
        for (var i = messages.Count - 1; i >= 0; i--)
        {
            if (messages[i] is { Role: ChatRole.User, Unconfirmed: true } prompt)
            {
                prompt.Unconfirmed = false;
                prompt.Touch();
                return true;
            }
            if (messages[i].Role == ChatRole.User) return false;
        }
        return false;
    }

    private TurnChange ApplyDelta(JsonObject? p)
    {
        var chunk = Str(p, "text");
        var turnId = Str(p, "turn_id");
        var segment = Int(p?["segment"]);
        var offset = Int(p?["offset"]);

        if (chunk is null)
        {
            // A null delta is a segment boundary: the next text starts a new part.
            if (Live?.Parts.LastOrDefault() is TextPart open) open.Sealed = true;
            return TurnChange.None;
        }
        if (turnId is not null && segment is { } seg && offset is { } off)
        {
            var length = chunk.Length;
            if (turnId != _turnId)
            {
                // A turn whose start we missed (attached mid-stream): take the delta whole.
                _turnId = turnId;
                _segment = seg;
            }
            else if (seg > _segment)
            {
                if (_segment >= 0) SealText();
                _segment = seg;
            }
            else if (seg < _segment || off + length <= _segmentEnd)
            {
                return TurnChange.None; // already painted
            }
            else if (off < _segmentEnd)
            {
                chunk = chunk[(_segmentEnd - off)..]; // overlap: only the new tail
            }
            _segmentEnd = off + length;
        }
        TurnLive = true;
        var turn = Live ?? OpenTurn();
        if (turn.Parts.LastOrDefault() is not TextPart { Sealed: false } text)
        {
            // Text after a tool call (or a sealed segment) is its own part, so the call stays between the two.
            chunk = chunk.TrimStart('\n');
            if (chunk.Length == 0) return TurnChange.None;
            turn.Parts.Add(text = new TextPart());
        }
        text.Text += chunk;
        turn.Touch(text);
        return TurnChange.Text;
    }

    private void SealText()
    {
        if (Live?.Parts.LastOrDefault() is TextPart text) text.Sealed = true;
    }

    private TurnChange Complete(JsonObject? p)
    {
        var status = Str(p, "status");
        var turn = Live;
        if (turn is null)
        {
            // A re-delivered completion for the turn just settled changes nothing.
            if (messages.Count > 0 && messages[^1] is { Role: ChatRole.Assistant, Pending: false } settled
                && (string.IsNullOrEmpty(Str(p, "text")) || Normalize(settled.PlainText).Contains(Normalize(Str(p, "text")!), StringComparison.Ordinal)))
            {
                var wasLive = TurnLive;
                TurnLive = false;
                return wasLive ? TurnChange.Structure : TurnChange.None;
            }
            // A turn whose start we never saw (attached late): its final text still has to show.
            if (string.IsNullOrEmpty(Str(p, "text")) && status is not "error") { TurnLive = false; return TurnChange.Structure; }
            turn = OpenTurn();
        }
        var final = Str(p, "text");
        var streamed = turn.PlainText;
        if (status == "error")
        {
            turn.Error = Str(p, "error") ?? Str(p, "failure_reason") ?? "The turn failed.";
            if (p?["partial"]?.GetValueKind() != JsonValueKind.True)
                turn.Parts.RemoveAll(part => part is TextPart);
        }
        else if (!string.IsNullOrEmpty(final) && Normalize(streamed) != Normalize(final))
        {
            // The final text is authoritative for what followed the last tool call: replace that streamed tail
            // rather than appending a second copy.
            var lastTool = turn.Parts.FindLastIndex(part => part is ToolPart);
            var tail = turn.Parts.Skip(lastTool + 1).OfType<TextPart>().ToList();
            if (Normalize(string.Concat(tail.Select(t => t.Text))) != Normalize(final))
            {
                turn.Parts.RemoveAll(part => part is TextPart t && tail.Contains(t));
                turn.Parts.Add(new TextPart { Text = final.TrimStart('\n'), Sealed = true });
            }
        }
        turn.Interrupted = status == "interrupted";
        turn.Pending = false;
        // A reply's time is when it finished, as the reference client's hover time shows it.
        turn.Timestamp = DateTimeOffset.Now;
        foreach (var tool in turn.Parts.OfType<ToolPart>().Where(t => t.Status == ToolStatus.Running)) tool.Status = turn.Interrupted ? ToolStatus.Failed : ToolStatus.Done;
        if (p?["persisted_turn"]?["final_assistant_row_id"] is { } rowId) turn.RowId = Long(rowId);
        foreach (var text in turn.Parts.OfType<TextPart>()) text.Sealed = true;
        turn.Touch();
        TurnLive = false;
        _turnId = null;
        return TurnChange.Structure;
    }

    private (ChatMessage, ToolPart)? FindTool(string id)
    {
        for (var i = messages.Count - 1; i >= 0 && i >= messages.Count - 40; i--)
            if (messages[i].Parts.OfType<ToolPart>().FirstOrDefault(t => t.ToolId == id) is { } tool) return (messages[i], tool);
        return null;
    }

    /// <summary>A completion for a call whose start we missed: show it in the current turn.</summary>
    private (ChatMessage, ToolPart) Adopt(JsonObject p, string id)
    {
        var turn = Live ?? OpenTurn();
        var tool = new ToolPart { ToolId = id, Name = Str(p, "name") ?? Str(p, "tool_name") ?? "tool", Context = Str(p, "context"), Args = p["args"]?.ToJsonString() };
        turn.Parts.Add(tool);
        return (turn, tool);
    }

    private static bool IsNotRunning(JsonObject? p) => p?["running"]?.GetValueKind() == JsonValueKind.False;

    private static string Normalize(string s) => s.Trim();

    private static int? Int(JsonNode? n) => JsonNumber.Int(n);

    private static string AsText(JsonNode n) => n is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : n.ToJsonString();
}
