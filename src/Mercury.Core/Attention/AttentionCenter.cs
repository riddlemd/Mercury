using System.Text.RegularExpressions;
using Mercury.Core.Sessions;
using Mercury.Core.Tabs;

namespace Mercury.Core.Attention;

/// <summary>What a chat needs the person for. <see cref="Waiting"/> is a followed chat (no tab) whose machine reports
/// it waiting, without saying whether on an approval or a question. <see cref="Result"/> is a scheduled run's result
/// filed into the agent's Inbox (<c>docs/schedule-results.md</c>).</summary>
public enum AttentionKind { Approval, Question, Finished, Failed, Waiting, Result }

/// <summary>A chat needs the person: the kind, and the raw text the notice is made from (command, question, reply, error).</summary>
public sealed record AttentionSignal(AttentionKind Kind, string Text);

/// <summary>Settings › Notifications. All on by default, as Hermes desktop ships them.</summary>
public sealed record AttentionSettings
{
    public bool Enabled { get; init; } = true;
    public bool Approval { get; init; } = true;
    public bool Question { get; init; } = true;
    public bool Finished { get; init; } = true;
    public bool Failed { get; init; } = true;
    public bool Sound { get; init; } = true;

    public bool Allows(AttentionKind kind) => Enabled && kind switch
    {
        AttentionKind.Approval => Approval,
        AttentionKind.Question => Question,
        AttentionKind.Finished => Finished,
        AttentionKind.Failed => Failed,
        // The machine can't say which of the two it waits on, so either switch lets it through.
        AttentionKind.Waiting => Approval || Question,
        // A scheduled run finishing is an agent finishing; it has no switch of its own.
        AttentionKind.Result => Finished,
        _ => false,
    };
}

/// <summary>What an OS notification shows.</summary>
public sealed record AttentionNotice(string Title, string Body, bool Silent);

/// <summary>A Mercury window as attention sees it: whether the person is in it, and its taskbar flash / Dock bounce.</summary>
public interface IAttentionWindow
{
    bool IsFocused { get; }
    void Flash(bool on);
}

public interface IShownNotice
{
    void Close();
}

/// <summary>The OS notification service. <paramref name="clicked"/> runs when the person clicks the notice.</summary>
public interface IAttentionNotifier
{
    bool IsSupported { get; }
    IShownNotice? Show(AttentionNotice notice, Action clicked);
}

/// <summary>One chat needing the person. <see cref="Chat"/> keys dedupe and replacement; <see cref="Open"/> brings the
/// chat forward when its notice is clicked.</summary>
public sealed record AttentionRequest(string Chat, string Agent, AttentionSignal Signal, IAttentionWindow Window, Action Open);

public enum AttentionOutcome { Shown, FlashedOnly, WindowFocused, Off, Duplicate }

/// <summary>Notice titles and bodies: one trimmed line each, capped, with plain fallbacks (Hermes desktop's
/// <c>turn-done-notification-body.ts</c> cap and fallback).</summary>
public static partial class AttentionText
{
    public const int MaxBody = 140;
    public const int MaxAgent = 60;

    public static string Title(AttentionKind kind, string? agent)
    {
        var name = OneLine(agent) is { Length: > 0 } a ? Cap(a, MaxAgent) : "Your agent";
        return kind switch
        {
            AttentionKind.Approval => $"{name} needs approval",
            AttentionKind.Question => $"{name} has a question",
            AttentionKind.Finished => $"{name} finished",
            AttentionKind.Failed => $"{name} hit an error",
            AttentionKind.Result => $"{name} has a scheduled result",
            _ => $"{name} is waiting for you",
        };
    }

    public static string Body(AttentionKind kind, string? text)
    {
        var line = kind switch
        {
            // A reply or an error reads best by its first line; a command or question needs all of it.
            AttentionKind.Finished => Marker().Replace(FirstLine(text), ""),
            AttentionKind.Failed => FirstLine(text),
            _ => OneLine(text),
        };
        line = line.Trim();
        if (line.Length == 0) line = kind switch
        {
            AttentionKind.Approval => "Waiting for your approval.",
            AttentionKind.Finished => "Message complete.",
            AttentionKind.Failed => "The turn failed.",
            AttentionKind.Result => "A scheduled run finished.",
            _ => "Waiting for your answer.",
        };
        return Cap(line, MaxBody);
    }

    private static string FirstLine(string? text) =>
        (text ?? "").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) is { } first ? OneLine(first) : "";

    private static string OneLine(string? text) => Space().Replace(text ?? "", " ").Trim();

    private static string Cap(string text, int max)
    {
        if (text.Length <= max) return text;
        var cut = max - 1;
        if (char.IsHighSurrogate(text[cut - 1])) cut--;
        return text[..cut].TrimEnd() + "…";
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Space();

    // A heading, quote or bullet marker at the start of a reply's first line.
    [GeneratedRegex(@"^(#{1,6}|>|[-*+])\s+")]
    private static partial Regex Marker();
}

/// <summary>
/// Decides what happens when a chat needs the person, as Hermes desktop's notification IPC does: nothing while the
/// chat's window has focus; otherwise one OS notification (with sound unless muted) and a flash of that window
/// (Windows taskbar, one macOS Dock bounce, Linux urgency) that stops when the window gains focus and is never
/// restarted while it runs. The same chat and kind within <see cref="DedupeWindow"/> is one event; a newer notice for a
/// chat closes the older, so they don't pile up. Thread-safe.
/// </summary>
public sealed class AttentionCenter(IAttentionNotifier notifier, Func<AttentionSettings> settings, Func<DateTimeOffset>? now = null)
{
    /// <summary>Hermes desktop uses 1 s for replayed copies; a request frame can trail its event by a little more.</summary>
    public static readonly TimeSpan DedupeWindow = TimeSpan.FromSeconds(2);

    private readonly Lock _lock = new();
    private readonly Func<DateTimeOffset> _now = now ?? (() => DateTimeOffset.UtcNow);
    private readonly Dictionary<(string Chat, AttentionKind Kind), DateTimeOffset> _last = [];
    private readonly Dictionary<string, IShownNotice> _shown = [];
    private readonly HashSet<IAttentionWindow> _flashing = new(ReferenceEqualityComparer.Instance);

    public AttentionOutcome Raise(AttentionRequest request)
    {
        var kind = request.Signal.Kind;
        if (!settings().Allows(kind)) return AttentionOutcome.Off;
        if (request.Window.IsFocused) return AttentionOutcome.WindowFocused;
        var silent = !settings().Sound;
        IShownNotice? older;
        bool flash;
        lock (_lock)
        {
            var at = _now();
            foreach (var stale in _last.Where(p => at - p.Value >= DedupeWindow).Select(p => p.Key).ToList()) _last.Remove(stale);
            if (_last.ContainsKey((request.Chat, kind))) return AttentionOutcome.Duplicate;
            _last[(request.Chat, kind)] = at;
            _shown.Remove(request.Chat, out older);
            flash = _flashing.Add(request.Window);
        }
        older?.Close();
        if (flash) request.Window.Flash(true);
        if (!notifier.IsSupported) return AttentionOutcome.FlashedOnly;
        IShownNotice? shown = null;
        shown = notifier.Show(new AttentionNotice(AttentionText.Title(kind, request.Agent), AttentionText.Body(kind, request.Signal.Text), silent), () =>
        {
            // Once clicked it is gone from the OS; a later notice for the chat must not close a stale handle.
            lock (_lock) if (_shown.TryGetValue(request.Chat, out var current) && ReferenceEquals(current, shown)) _shown.Remove(request.Chat);
            request.Open();
        });
        if (shown is not null) lock (_lock) _shown[request.Chat] = shown;
        return AttentionOutcome.Shown;
    }

    /// <summary>The person came back to <paramref name="window"/>: its flash stops.</summary>
    public void WindowFocused(IAttentionWindow window)
    {
        bool was;
        lock (_lock) was = _flashing.Remove(window);
        if (was) window.Flash(false);
    }

    /// <summary>The person is looking at <paramref name="chat"/> (its tab in front of a focused window): its notice is closed,
    /// so the OS list doesn't keep a call for something already seen (as the reference client does).</summary>
    public void Viewed(string chat)
    {
        IShownNotice? shown;
        lock (_lock) _shown.Remove(chat, out shown);
        shown?.Close();
    }

    /// <summary>The window is gone; nothing of it is kept.</summary>
    public void WindowClosed(IAttentionWindow window)
    {
        lock (_lock) _flashing.Remove(window);
    }

    public bool IsFlashing(IAttentionWindow window)
    {
        lock (_lock) return _flashing.Contains(window);
    }
}

/// <summary>
/// Followed chats with no tab have no live events, only their machine's status list. This finds the chats that
/// start waiting on the person between two readings. A machine's first reading is its baseline, so chats already
/// waiting when Mercury starts or reconnects don't all notify at once.
/// </summary>
public sealed class WaitingWatch
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, HashSet<SessionRef>> _waiting = [];

    public IReadOnlyList<SessionRef> Update(string gateway, IEnumerable<(SessionRef Chat, SessionStatus Status)> statuses)
    {
        var now = statuses.Where(s => s.Status == SessionStatus.Waiting).Select(s => s.Chat).ToHashSet();
        lock (_lock)
        {
            var known = _waiting.TryGetValue(gateway, out var before);
            _waiting[gateway] = now;
            return known ? [.. now.Where(c => !before!.Contains(c))] : [];
        }
    }
}
