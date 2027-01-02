using System.Collections.Immutable;

namespace Mercury.Core.Sessions;

/// <summary>One button of the chats pane's footer: the kind of non-standard chat group it shows or hides.</summary>
public sealed record ChatKind(string Id, string Letter, string Name);

/// <summary>
/// The kinds of chat the footer toggles, in button order (M I W O T K E S A). Each kind covers one or more source groups
/// (<see cref="ChatSources.GroupOf"/>) under every agent on every machine; the person's own chats, folders, the Bot Chat
/// and collab group chats belong to no kind and are never hidden. API takes I because Automations has A.
/// </summary>
public static class ChatKinds
{
    public const string Messaging = "messaging";
    public const string Api = "api";
    public const string Webhooks = "webhooks";
    public const string OneShot = "oneshot";
    public const string Tool = "tool";
    public const string Kanban = "kanban";
    public const string Editors = "editors";
    public const string Subagents = "subagents";
    public const string Automations = "automations";

    public static readonly ImmutableArray<ChatKind> All =
    [
        new(Messaging, "M", "Messaging"), new(Api, "I", "API"), new(Webhooks, "W", "Webhooks"), new(OneShot, "O", "One-shot"),
        new(Tool, "T", "Tool runs"), new(Kanban, "K", "Kanban"), new(Editors, "E", "Editors"), new(Subagents, "S", "Subagents"),
        new(Automations, "A", "Automations"),
    ];

    /// <summary>The kind a source group (or raw source id) belongs to; null for the person's own chats. API and webhooks are
    /// messaging sources to Hermes but have buttons of their own, so they are not under Messaging.</summary>
    public static string? KindOf(string? groupId) => ChatSources.Normalize(groupId) switch
    {
        "api_server" => Api,
        "webhooks" or "webhook" => Webhooks,
        "oneshot" => OneShot,
        "tool" => Tool,
        "kanban" => Kanban,
        "acp" => Editors,
        "subagent" => Subagents,
        "automations" or "cron" => Automations,
        var id when ChatSources.IsMessaging(id) => Messaging,
        _ => null,
    };

    /// <summary>The messaging platform a group id names (Matrix, Telegram, …); null for every other kind.</summary>
    public static string? PlatformOf(string? groupId) => KindOf(groupId) == Messaging ? ChatSources.Normalize(groupId) : null;
}

/// <summary>How M reads: every platform shown, some hidden, or all hidden.</summary>
public enum MessagingState { All, Partial, None }

/// <summary>
/// Which kinds and messaging platforms the footer hides. Hiding is a view choice only: the chats stay where they are, in the
/// count and in the command palette. Unknown ids are kept and ignored.
/// </summary>
public sealed record ChatTypeFilter(ImmutableHashSet<string> HiddenKinds, ImmutableHashSet<string> HiddenPlatforms)
{
    public static readonly ChatTypeFilter ShowAll = new(ImmutableHashSet<string>.Empty, ImmutableHashSet<string>.Empty);

    public bool Equals(ChatTypeFilter? other) =>
        other is not null && HiddenKinds.SetEquals(other.HiddenKinds) && HiddenPlatforms.SetEquals(other.HiddenPlatforms);

    public override int GetHashCode() => HiddenKinds.Count * 31 + HiddenPlatforms.Count;

    /// <summary>Whether the group is hidden: its kind, or (for messaging) its platform or the whole of messaging.</summary>
    public bool HidesGroup(string? groupId)
    {
        var kind = ChatKinds.KindOf(groupId);
        if (kind is null) return false;
        if (HiddenKinds.Contains(kind)) return true;
        return kind == ChatKinds.Messaging && HiddenPlatforms.Contains(ChatSources.Normalize(groupId)!);
    }

    public bool HidesSource(string? source) => HidesGroup(ChatSources.GroupOf(source));

    public ImmutableArray<SourceGroup> Apply(IEnumerable<SourceGroup> groups) => [.. groups.Where(g => !HidesGroup(g.Id))];

    /// <summary>The platforms the popover lists: those with chats, plus any hidden one so it can always be turned back on.</summary>
    public ImmutableArray<string> ListedPlatforms(IEnumerable<string> present) =>
        [.. present.Concat(HiddenPlatforms.Where(p => ChatKinds.PlatformOf(p) is not null)).Distinct(StringComparer.Ordinal)];

    public MessagingState MessagingState(IEnumerable<string> present)
    {
        if (HiddenKinds.Contains(ChatKinds.Messaging)) return Sessions.MessagingState.None;
        var listed = ListedPlatforms(present);
        var hidden = listed.Count(HiddenPlatforms.Contains);
        return hidden == 0 ? Sessions.MessagingState.All : hidden == listed.Length ? Sessions.MessagingState.None : Sessions.MessagingState.Partial;
    }

    public ChatTypeFilter ToggleKind(string kind) => this with
    {
        HiddenKinds = HiddenKinds.Contains(kind) ? HiddenKinds.Remove(kind) : HiddenKinds.Add(kind),
    };

    /// <summary>M itself: with any platform shown, hide all of messaging (platforms that turn up later too); with all hidden, show all.</summary>
    public ChatTypeFilter ClickMessaging(IEnumerable<string> present) => MessagingState(present) == Sessions.MessagingState.None
        ? this with { HiddenKinds = HiddenKinds.Remove(ChatKinds.Messaging), HiddenPlatforms = HiddenPlatforms.Clear() }
        : this with { HiddenKinds = HiddenKinds.Add(ChatKinds.Messaging), HiddenPlatforms = HiddenPlatforms.Clear() };

    /// <summary>One platform's switch in the popover. With all of messaging hidden, ticking one shows only that one.</summary>
    public ChatTypeFilter TogglePlatform(string platform, IEnumerable<string> present)
    {
        if (HiddenKinds.Contains(ChatKinds.Messaging))
        {
            var others = ListedPlatforms(present).Where(p => p != platform);
            return this with { HiddenKinds = HiddenKinds.Remove(ChatKinds.Messaging), HiddenPlatforms = [.. others] };
        }
        return this with { HiddenPlatforms = HiddenPlatforms.Contains(platform) ? HiddenPlatforms.Remove(platform) : HiddenPlatforms.Add(platform) };
    }
}

/// <summary>One listed chat as the footer sees it: its source, whether it is working, whether it is unread.</summary>
public sealed record ChatKindRow(string? Source, bool Working, bool Unread);

/// <summary>The dot a hidden kind's letter carries: its chats are working (the working colour) or unread, never silent.</summary>
public enum ChatKindDot { None, Unread, Working }

public sealed record ChatKindButton(ChatKind Kind, int Count, bool Shown, bool Partial, int Working, int Unread, ChatKindDot Dot, string Tooltip);

public sealed record PlatformChoice(string Id, string Label, string? Color, int Count, bool Shown);

public sealed record MessagingChoices(MessagingState State, int Count, ImmutableArray<PlatformChoice> Platforms);

/// <summary>The footer's content: nine buttons and M's popover, built from every listed chat on every machine.</summary>
public sealed record ChatKindBar(ImmutableArray<ChatKindButton> Buttons, MessagingChoices Messaging)
{
    public static string Plural(int n) => n == 1 ? "1 chat" : $"{n} chats";

    public static ChatKindBar Build(ChatTypeFilter filter, IEnumerable<ChatKindRow> rows)
    {
        var classified = rows
            .Select(r => (Row: r, Group: ChatSources.GroupOf(r.Source)))
            .Select(x => (x.Row, x.Group, Kind: ChatKinds.KindOf(x.Group)))
            .Where(x => x.Kind is not null)
            .ToList();

        var platforms = classified.Where(x => x.Kind == ChatKinds.Messaging).GroupBy(x => x.Group!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var state = filter.MessagingState(platforms.Keys);
        var choices = filter.ListedPlatforms(platforms.Keys)
            .Select(p => new PlatformChoice(p, ChatSources.Label(p), ChatSources.Color(p), platforms.GetValueOrDefault(p), !filter.HidesGroup(p)))
            .OrderByDescending(c => c.Count).ThenBy(c => c.Label, StringComparer.Ordinal).ToImmutableArray();

        var buttons = ChatKinds.All.Select(kind =>
        {
            var own = classified.Where(x => x.Kind == kind.Id).ToList();
            var isM = kind.Id == ChatKinds.Messaging;
            var shown = isM ? state != MessagingState.None : !filter.HiddenKinds.Contains(kind.Id);
            var partial = isM && state == MessagingState.Partial;
            var hiddenRows = own.Where(x => filter.HidesGroup(x.Group)).ToList();
            var working = hiddenRows.Count(x => x.Row.Working);
            var unread = hiddenRows.Count(x => !x.Row.Working && x.Row.Unread);
            var dot = working > 0 ? ChatKindDot.Working : unread > 0 ? ChatKindDot.Unread : ChatKindDot.None;
            var parts = new List<string> { kind.Name, Plural(own.Count) };
            if (partial) parts.Add("some hidden");
            if (working > 0) parts.Add($"{working} working");
            if (unread > 0) parts.Add($"{unread} unread");
            parts.Add(shown ? "click to hide" : "click to show");
            return new ChatKindButton(kind, own.Count, shown, partial, working, unread, dot, string.Join(" · ", parts));
        }).ToImmutableArray();

        return new ChatKindBar(buttons, new MessagingChoices(state, platforms.Values.Sum(), choices));
    }
}

/// <summary>
/// A popover that opens when the pointer is over its button and stays open while the pointer crosses the gap to it: leaving
/// starts a short grace, and coming back (to the button or the popover) cancels it. The keyboard and Esc skip the wait.
/// </summary>
public sealed class HoverPopover(TimeSpan grace) : IDisposable
{
    private CancellationTokenSource? _pending;
    private readonly Lock _lock = new();

    public bool IsOpen { get; private set; }

    /// <summary>Raised just before it opens, so the panel can close its other menus.</summary>
    public event Action? Opening;

    public event Action? Changed;

    public void Enter() => Open();

    public void Leave()
    {
        var cts = new CancellationTokenSource();
        lock (_lock)
        {
            _pending?.Cancel();
            _pending = cts;
        }
        _ = CloseAfterAsync(cts);
    }

    private async Task CloseAfterAsync(CancellationTokenSource cts)
    {
        try { await Task.Delay(grace, cts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        if (!cts.IsCancellationRequested) Close();
    }

    public void Open()
    {
        Cancel();
        if (IsOpen) return;
        Opening?.Invoke();
        IsOpen = true;
        Changed?.Invoke();
    }

    public void Close()
    {
        Cancel();
        if (!IsOpen) return;
        IsOpen = false;
        Changed?.Invoke();
    }

    public void Toggle()
    {
        if (IsOpen) Close(); else Open();
    }

    private void Cancel()
    {
        lock (_lock)
        {
            _pending?.Cancel();
            _pending = null;
        }
    }

    public void Dispose() => Cancel();
}
