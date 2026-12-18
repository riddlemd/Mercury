using System.Text.Json.Nodes;
using Mercury.Core.Gateway;
using Mercury.Core.Sessions;
using static Mercury.Core.Chat.TranscriptBuilder;

namespace Mercury.Core.Chat;

/// <summary>What "Continue privately" did: a branch to open, a new empty chat with this draft, or why neither.</summary>
public sealed record PrivateContinuation(string? Branch, string? NewChatDraft, string? Problem);

// What the chats panel's listing tells a chat that its own snapshot may not (a chat whose agent isn't loaded reports
// no route; a messaging chat's snapshot names no origin), and the guard on sending into a messaging-origin chat.
public sealed partial class ChatSession
{
    /// <summary>Longer than any prompt-cache tier Hermes keeps (<c>agent/prompt_caching.py</c> <c>TTL_SECONDS</c>: 5m,
    /// 30m, 1h, 12h): a chat idle past it is certainly cold.</summary>
    public static readonly TimeSpan LongestCacheWindow = TimeSpan.FromHours(12);

    /// <summary>The gateway's refusal for a branch of a chat with no local copy policy (a messaging lane's chat):
    /// <c>branch_in_transaction</c> needs the <c>gateway.local_policy.v1:</c> row only local chats have.</summary>
    internal const string NoLocalCopy = "runtime_coordination_required";

    private bool _modelFromListing;
    private bool _defaultEffortAsked;
    private string? _infoSource;

    /// <summary>Names this chat in the trace log (<see cref="ChatTrace"/>): its tab and machine.</summary>
    public string? TraceTag { get; init; }

    /// <summary>Why a prompt into a messaging-origin chat was not sent: the bubble shows it.</summary>
    public static string MessagingSendRefused(string platform) =>
        $"Not sent: this chat belongs to a {platform} conversation, so it would go out there as someone else. "
        + "Choose “Send anyway” on the notice to send it there, or continue privately.";

    /// <summary>A new chat sends only to the session its own <c>session.create</c> returned.</summary>
    public const string NoOwnSession = "Not sent: Hermes didn't give this new chat a session of its own.";

    /// <summary>The chats panel's row for this chat, once the listing has it.</summary>
    public SessionRow? Listing { get; private set; }

    /// <summary>The agent's default effort (<c>config.get reasoning</c> for the profile, i.e. <c>agent.reasoning_effort</c>),
    /// shown provisionally while the chat has not reported its own (<see cref="Effort"/> null).</summary>
    public string? DefaultEffort { get; private set; }

    /// <summary>The chat has not reported its effort yet; anything shown is the agent's default (Hermes desktop's
    /// <c>reasoningEffortPending</c>).</summary>
    public bool EffortPending => Effort is null;

    /// <summary>The platform whose conversation this chat belongs to (matrix, telegram, …); null for an app chat.</summary>
    public string? MessagingPlatform => ChatSources.MessagingPlatform(Listing?.Source) ?? ChatSources.MessagingPlatform(_infoSource);

    /// <summary>The person chose "Send anyway" in this messaging chat: its composer shows until the tab closes.</summary>
    public bool SendAnyway { get; private set; }

    /// <summary>The composer is replaced by the messaging notice: sending here would go out as someone else.</summary>
    public bool ComposerGuarded => MessagingPlatform is not null && !SendAnyway;

    public void AllowSendAnyway() => Set(() => SendAnyway = true);

    /// <summary>
    /// The panel listed this chat: keep its row (source, origin, last activity) and, until the chat reports its own route,
    /// show the model it last ran on (Hermes desktop's <c>session.model</c> from the sidebar row). A live report always wins.
    /// </summary>
    public void ApplyListing(SessionRow row)
    {
        bool changed;
        lock (_lock)
        {
            var before = (Listing, Model);
            // Only this chat's own row: a new chat has none until its create, and another session's never applies.
            if (row.Id != StoredId) return;
            Listing = row;
            if (row.Model is { } model && (Model is null || _modelFromListing))
            {
                Model = model;
                _modelFromListing = true;
            }
            changed = before != (Listing, Model);
        }
        if (changed) RaiseChanged();
    }

    private void RaiseChanged() => Changed?.Invoke(true);

    // A chat that began as a new chat, and the session its own session.create returned: the only one it sends to.
    private readonly bool _startedNew;
    private string? _ownSession;

    // Why a prompt must not go out: the chat belongs to a messaging room and the person hasn't chosen "Send anyway".
    private string? MessagingRefusal() => MessagingPlatform is { } platform && !SendAnyway ? MessagingSendRefused(ChatSources.Label(platform)) : null;

    // The send path's check before anything (a correction, an upload) reaches the gateway: the prompt shows, refused.
    private bool RefuseMessagingSend(string text, IReadOnlyList<ComposerAttachment> attachments)
    {
        if (MessagingRefusal() is not { } why) return false;
        ChatMessage? prompt = null;
        Set(() => prompt = _reducer.AddPrompt(text, [.. attachments.Select(a => a.Display)]));
        Refuse(prompt, null, attachments, why, RuntimeId ?? StoredId);
        return true;
    }

    // Nothing reached the agent: the files go back to the composer and the bubble (or the queue line) says why.
    private void Refuse(ChatMessage? prompt, QueuedPrompt? local, IReadOnlyList<ComposerAttachment> attachments, string why, string? target)
    {
        Set(() =>
        {
            if (attachments.Count > 0) _draftAttachments.InsertRange(0, attachments.Where(a => _draftAttachments.All(d => d.Id != a.Id)));
            if (local is not null)
            {
                _localQueued.Remove(local);
                Error = why;
            }
            if (prompt is not null) _reducer.FailPrompt(prompt, why);
            if (!_reducer.TurnLive) _activity.Clear();
        });
        Trace("refuse", target);
    }

    private void Trace(string kind, string? runtime)
    {
        string? stored, source;
        lock (_lock) (stored, source) = (StoredId, Listing?.Source ?? _infoSource);
        ChatTrace.Write(kind, TraceTag, Profile, stored, runtime, source);
    }

    /// <summary>Reads the agent's default effort once (no session: the profile's own setting).</summary>
    public async Task LoadDefaultEffortAsync()
    {
        lock (_lock)
        {
            if (_defaultEffortAsked) return;
            _defaultEffortAsked = true;
        }
        try
        {
            var answer = await _rpc.RequestAsync("config.get", Scoped(new JsonObject { ["key"] = "reasoning" }), TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            if (Str(answer as JsonObject, "value") is { } value) Set(() => DefaultEffort = value);
        }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException or TimeoutException)
        {
            lock (_lock) _defaultEffortAsked = false; // Asked again next time the chat is shown.
        }
    }

    /// <summary>When the chat last did anything: the newest of the listing's activity and the transcript's last row.</summary>
    public DateTimeOffset? LastActivity
    {
        get
        {
            lock (_lock)
            {
                var row = _messages.LastOrDefault(m => m.Timestamp is not null)?.Timestamp;
                var listed = Listing?.LastActive;
                return row is null ? listed : listed is null || row > listed ? row : listed;
            }
        }
    }

    /// <summary>The footer says "Cache cold" though the gateway reported no cache window: nothing is known about the
    /// cache and the chat has been idle longer than any cache lives.</summary>
    public bool CacheColdByAge(DateTimeOffset now) => Meter.CacheWarmUntil is null && LastActivity is { } last && now - last > LongestCacheWindow;

    /// <summary>The notice that stands in for the composer of a messaging-origin chat.</summary>
    public string? GuardText
    {
        get
        {
            if (MessagingPlatform is not { } platform) return null;
            var origin = Listing?.Origin;
            var label = ChatSources.Label(platform);
            var where = origin?.ChatType == "dm" && origin.UserName is { } partner ? $"the {label} DM with {partner}"
                : origin?.Room is { } room ? $"the {label} conversation {room}{(origin.InThread ? " (thread)" : "")}"
                : $"a {label} conversation";
            var sender = origin?.UserName ?? "its original sender";
            return $"This chat belongs to {where}. Messages sent here go out as {sender} and replies are posted there.";
        }
    }

    /// <summary>
    /// "Continue privately": a branch of this chat at its latest reply, opened as a normal app chat. Hermes refuses to
    /// branch a messaging lane's chat (no local copy policy), so then the result is a new empty chat with the same agent,
    /// its composer holding a line that names the conversation it continues.
    /// </summary>
    public async Task<PrivateContinuation> ContinuePrivatelyAsync()
    {
        ChatMessage? latest;
        lock (_lock) latest = _messages.LastOrDefault(m => m is { Role: ChatRole.Assistant, Pending: false, Command: null, Notice: null });
        if (latest is not null)
        {
            var (child, problem, reason) = await BranchCoreAsync(latest).ConfigureAwait(false);
            if (child is not null) return new(child, null, null);
            if (reason != NoLocalCopy) return new(null, null, problem);
        }
        else if (TurnLive)
        {
            return new(null, null, BranchStopCurrent);
        }
        var label = ChatSources.Label(MessagingPlatform ?? Listing?.Source);
        var title = Listing?.DisplayTitle is { } t && t != "New chat" ? $" “{t}”" : "";
        return new(null, $"About the {label} conversation{title}: ", null);
    }
}
