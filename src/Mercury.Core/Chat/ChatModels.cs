namespace Mercury.Core.Chat;

public enum ChatRole { User, Assistant, System }

public enum ToolStatus { Running, Done, Failed }

/// <summary>One piece of a message, in the order it happened: text, reasoning or a tool call.</summary>
public abstract class ChatPart
{
    /// <summary>Bumped on every change, so a view re-renders only the parts that moved.</summary>
    public int Version { get; internal set; }
}

public sealed class TextPart : ChatPart
{
    public string Text { get; internal set; } = "";

    /// <summary>Sealed by <c>message.interim</c>: later text opens a new part rather than appending here.</summary>
    public bool Sealed { get; internal set; }
}

public sealed class ReasoningPart : ChatPart
{
    public string Text { get; internal set; } = "";
}

public sealed class ToolPart : ChatPart
{
    public required string ToolId { get; init; }
    public string Name { get; internal set; } = "";
    public string? Context { get; internal set; }
    public string? Args { get; internal set; }
    public ToolStatus Status { get; internal set; }
    public string? Result { get; internal set; }
    public double? DurationS { get; internal set; }

    /// <summary>The gateway's preview of what an edit changed (<c>tool.complete</c>'s <c>inline_diff</c>).</summary>
    public string? InlineDiff { get; internal set; }
}

/// <summary>
/// One bubble. An assistant bubble holds a whole turn: its reasoning, tool calls and text parts in order, as the
/// transcript stores them (tool rows, then the final assistant row) and as the live stream builds them.
/// </summary>
public sealed class ChatMessage
{
    private string _id = "";

    public required string Id { get => _id; init => _id = value; }

    /// <summary>Only to keep ids unique when pages join (<see cref="TranscriptBuilder.MakeIdsUnique"/>).</summary>
    internal void Rename(string id) => _id = id;
    public required ChatRole Role { get; init; }
    public List<ChatPart> Parts { get; } = [];

    /// <summary>A user message's files and images, shown with it; never part of <see cref="PlainText"/>.</summary>
    public List<MessageAttachment> Attachments { get; } = [];

    public long? RowId { get; internal set; }
    public DateTimeOffset? Timestamp { get; internal set; }

    /// <summary>A turn still streaming into this bubble.</summary>
    public bool Pending { get; internal set; }

    /// <summary>A sent prompt the gateway has not acknowledged (or refused: see <see cref="Error"/>).</summary>
    public bool Unconfirmed { get; internal set; }

    public string? Error { get; internal set; }
    public bool Interrupted { get; internal set; }

    /// <summary>Set on a local note answering a slash command: the command as typed. Never sent, never stored.</summary>
    public string? Command { get; internal set; }

    /// <summary>Set on a gateway notice (a subagent or process finishing, a model switch): the one line shown; the
    /// result folds under it.</summary>
    public string? Notice { get; internal set; }

    /// <summary>Bumped on every change to the message or any part.</summary>
    public int Version { get; internal set; }

    public string PlainText => string.Concat(Parts.OfType<TextPart>().Select(p => p.Text));

    internal void Touch(ChatPart? part = null)
    {
        Version++;
        if (part is not null) part.Version++;
    }
}
