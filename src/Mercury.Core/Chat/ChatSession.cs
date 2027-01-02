using System.Text.Json;
using System.Text.Json.Nodes;
using Mercury.Core.Gateway;
using static Mercury.Core.Chat.TranscriptBuilder;

namespace Mercury.Core.Chat;

public enum ChatLoadState { NotLoaded, Loading, Ready, Failed }

/// <summary>
/// One tab's conversation. Opening reads the stored transcript (cheap: no agent is built) beside
/// <c>session.resume</c> (which may take seconds on a cold profile), so rows paint without waiting for the agent.
/// Events are applied in <c>seq</c> order once the snapshot says where the history ends, so nothing paints twice.
/// All state changes happen under one lock; <see cref="Changed"/> is raised outside it.
/// </summary>
public sealed partial class ChatSession
{
    public const int PageSize = 80;

    private volatile IGatewayRpc _rpc;
    private readonly Lock _lock = new();
    private readonly List<ChatMessage> _messages = [];
    private readonly List<PendingPrompt> _prompts = [];
    private readonly List<QueuedPrompt> _localQueued = [];
    private readonly List<QueuedPrompt> _pending = [];
    private readonly HashSet<string> _seenQueued = [];
    private readonly Dictionary<string, ChatMessage> _bubbleFor = [];
    private readonly List<ComposerAttachment> _draftAttachments = [];
    private readonly Dictionary<string, IReadOnlyList<MessageAttachment>> _attachmentsFor = [];
    private TurnReducer _reducer;
    private readonly SubagentTracker _subagents = new();
    private readonly ActivityTracker _activity = new();
    private readonly List<GatewayEvent> _early = [];
    private string? _olderCursor;
    private long _lastSeq = -1;
    // The numbering the seqs above belong to (the snapshot's replay_epoch); a reconnect's cursor carries it.
    private string? _replayEpoch;
    private bool _attached;
    private Task? _opening;

    public ChatSession(IGatewayRpc rpc, string profile, string? storedId, bool isDefaultProfile, bool hidden = false)
    {
        _rpc = rpc;
        Profile = profile;
        StoredId = storedId;
        IsDefaultProfile = isDefaultProfile;
        Hidden = hidden;
        _startedNew = storedId is null;
        _reducer = new TurnReducer(_messages);
        State = storedId is null ? ChatLoadState.Ready : ChatLoadState.NotLoaded;
    }

    public string Profile { get; }
    public bool IsDefaultProfile { get; }

    /// <summary>A new chat this session mints stays out of every chat list (self-checks).</summary>
    public bool Hidden { get; }

    /// <summary>The gateway runs on this Mac and can open a picked file by its path, so only images and clips need
    /// their bytes sent; a remote one gets every file's bytes.</summary>
    public bool GatewayReadsLocalFiles { get; init; }

    public TimeSpan ProcessPollInterval { get; init; } = TimeSpan.FromSeconds(5);

    private readonly BackgroundProcessTracker _processes = new();
    private Timer? _processPoll, _processExpiry;
    private int _processReading;
    private bool _processAgain;
    private bool _processesDetached;
    private (IGatewayRpc Rpc, string Runtime, string Subscription)? _superseded;

    /// <summary>The last background drop of a superseded subscription (never faults); tests await it.</summary>
    internal Task? SubscriptionDrop { get; private set; }

    /// <summary>The chat's background processes (<c>terminal(background=true)</c>): running ones, and finished ones until
    /// they linger out. Copies, safe to read while snapshots arrive.</summary>
    public IReadOnlyList<BackgroundProcess> BackgroundProcesses { get { lock (_lock) return _processes.Visible(); } }

    /// <summary>Reads this chat's process list from the gateway (<c>process.list</c>, over the chat's own connection).
    /// Overlapping calls coalesce into one follow-up read, so answers never apply out of order.</summary>
    public async Task RefreshProcessesAsync()
    {
        if (Interlocked.Exchange(ref _processReading, 1) == 1) { _processAgain = true; return; }
        try
        {
            do
            {
                _processAgain = false;
                await ReadProcessesOnceAsync().ConfigureAwait(false);
            } while (_processAgain);
        }
        finally { Interlocked.Exchange(ref _processReading, 0); }
    }

    private async Task ReadProcessesOnceAsync()
    {
        if (RuntimeId is not { } id) return;
        JsonNode? answer;
        try
        {
            answer = await _rpc.RequestAsync("process.list", Scoped(new JsonObject { ["session_id"] = id }), TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        catch (GatewayRpcException e) when (e.Reason != "request_timeout")
        {
            // The gateway refused (the runtime is gone): polling it again would only repeat the refusal.
            lock (_lock) { _processPoll?.Dispose(); _processPoll = null; }
            return;
        }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException)
        {
            // A timeout or a drop says nothing about the runtime: the next poll asks again.
            return;
        }
        bool changed;
        lock (_lock)
        {
            changed = _processes.Reconcile(answer?["processes"] as JsonArray);
            ArmProcessTimersLocked();
        }
        if (changed) Changed?.Invoke(true);
    }

    /// <summary>Kills one process (<c>process.kill</c>, scoped to this chat) and drops its row once the gateway confirms.
    /// Null on success, else the line to show.</summary>
    public async Task<string?> KillProcessAsync(string processId)
    {
        if (RuntimeId is not { } id) return "Not connected to this chat.";
        try
        {
            await _rpc.RequestAsync("process.kill", Scoped(new JsonObject { ["process_id"] = processId, ["session_id"] = id })).ConfigureAwait(false);
        }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException)
        {
            return e.Message;
        }
        lock (_lock) { _processes.Dismiss(processId); ArmProcessTimersLocked(); }
        Changed?.Invoke(true);
        return null;
    }

    /// <summary>Self-check seam: takes in a <c>process.list</c> answer as if the gateway had sent it, for a chat that has no
    /// session to ask (the gateway won't run a background process on demand). Never used by the app itself.</summary>
    public void ApplySyntheticProcesses(JsonArray list)
    {
        lock (_lock) { _processes.Reconcile(list); ArmProcessTimersLocked(); }
        Changed?.Invoke(true);
    }

    // The poll runs only while a process runs; a second timer repaints when a finished row lingers out.
    private void ArmProcessTimersLocked()
    {
        // A closed tab's late answer must not start the poll again.
        if (_processesDetached) { _processPoll?.Dispose(); _processPoll = null; }
        else if (_processes.AnyRunning) _processPoll ??= new Timer(_ => _ = RefreshProcessesAsync(), null, ProcessPollInterval, ProcessPollInterval);
        else { _processPoll?.Dispose(); _processPoll = null; }
        _processExpiry?.Dispose();
        _processExpiry = _processes.NextExpiry() is { } left
            ? new Timer(_ => ExpireProcesses(), null, left + TimeSpan.FromMilliseconds(50), Timeout.InfiniteTimeSpan)
            : null;
    }

    private void ExpireProcesses()
    {
        lock (_lock)
        {
            _processes.Visible();
            ArmProcessTimersLocked();
        }
        Changed?.Invoke(true);
    }

    private void StopProcessTimers()
    {
        lock (_lock)
        {
            _processesDetached = true;
            _processPoll?.Dispose();
            _processExpiry?.Dispose();
            _processPoll = _processExpiry = null;
        }
    }

    // The same moments the reference client re-reads the list: a tool that can spawn or end a process, a process notice, a turn's end.
    private bool MayAffectProcessesLocked(GatewayEvent e)
    {
        switch (e.Type)
        {
            case "message.complete":
                return true;
            case "status.update":
                return Str(e.Payload as JsonObject, "kind") == "process";
            case "tool.complete":
                var p = e.Payload as JsonObject;
                var name = Str(p, "name") ?? (Str(p, "tool_id") is { } toolId && FindToolLocked(toolId) is var (_, tool) ? tool.Name : null);
                return name is "terminal" or "process" or "process_manage" or "delegate_task" or "tool_call";
            default:
                return false;
        }
    }

    /// <summary>Files waiting in this chat's composer, in the order added. They go with the next message.</summary>
    public IReadOnlyList<ComposerAttachment> DraftAttachments
    {
        get { lock (_lock) return [.. _draftAttachments]; }
    }

    /// <summary>Adds a file to the composer; the reason instead when it can't go (the gateway's ten-media limit).</summary>
    public string? AddAttachment(ComposerAttachment attachment)
    {
        string? problem = null;
        Set(() =>
        {
            if (attachment.IsMedia && _draftAttachments.Count(a => a.IsMedia) >= Attachments.MaxMedia)
                problem = $"A message can carry up to {Attachments.MaxMedia} images and clips.";
            else if (_draftAttachments.All(a => a.Id != attachment.Id)) _draftAttachments.Add(attachment);
        });
        return problem;
    }

    public void RemoveAttachment(string id) => Set(() => _draftAttachments.RemoveAll(a => a.Id == id));

    private List<ComposerAttachment> TakeDraftAttachments()
    {
        lock (_lock)
        {
            var taken = _draftAttachments.ToList();
            _draftAttachments.Clear();
            return taken;
        }
    }

    /// <summary>The durable id (the panel's row id); null for a new chat until its first prompt.</summary>
    public string? StoredId { get; private set; }

    /// <summary>The id events and control verbs use; known once attached.</summary>
    public string? RuntimeId { get; private set; }

    public string? SubscriptionId { get; private set; }

    /// <summary>The model the session runs on, as the gateway names it; the activity strip says what it waits for.</summary>
    public string? Model { get; private set; }

    /// <summary>The provider the model is served by, as <c>model.options</c> names it (its slug).</summary>
    public string? Provider { get; private set; }

    /// <summary>The effort level picked for this chat (none, minimal … ultra).</summary>
    public string? Effort { get; private set; }

    /// <summary>The level actually sent to the model when the route clamps the pick (e.g. xhigh sent as max).</summary>
    public string? EffortWire { get; private set; }

    public long ExecutionGeneration { get; private set; }

    /// <summary>The session's revision: a policy mutation (model, effort) names the one it was picked against.</summary>
    public long Revision { get; private set; }

    public ChatLoadState State { get; private set; }
    public string? Error { get; private set; }
    public bool HasOlder { get { lock (_lock) return _olderCursor is not null; } }
    public bool LoadingOlder { get; private set; }
    public bool TurnLive { get { lock (_lock) return _reducer.TurnLive; } }

    /// <summary>What the agent is waiting on the person for (approvals, questions), oldest first.</summary>
    public IReadOnlyList<PendingPrompt> Prompts { get { lock (_lock) return [.. _prompts]; } }

    /// <summary>Context, cache and approval gauges for the footer. While no turn runs, the idle context estimate
    /// (<see cref="RefreshContextEstimateAsync"/>) stands in for the context figures (a turn drops it), unless a
    /// compaction since made it stale.</summary>
    public SessionMeter Meter
    {
        get
        {
            lock (_lock)
                return _estimate is null || _estimateCompressions != _meter.Compressions ? _meter : _meter.WithEstimate(_estimate);
        }
    }

    private SessionMeter _meter = new();

    // The idle chat's context breakdown, the compaction count it was measured at, and which refresh is current.
    private ContextBreakdown? _estimate;
    private int? _estimateCompressions;
    private int _estimateRun;

    /// <summary>The reference client's retry ladder for an estimate that failed or came back empty.</summary>
    internal TimeSpan[] EstimateRetry { get; set; } = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(12)];

    /// <summary>
    /// Measures an idle chat's context (<c>session.context_breakdown</c>: a read-only estimate of the live prompt,
    /// tools and transcript; no model call) so the footer shows it before any turn has reported usage, as the reference
    /// client's <c>use-context-breakdown</c> does. Run when the chat opens, after each turn and after a compaction. A
    /// failed or empty answer is asked again after 1, 4 and 12 s; after that the estimate is dropped rather than kept
    /// stale. A turn starting meanwhile wins: its streamed usage carries the gauge.
    /// </summary>
    public async Task RefreshContextEstimateAsync()
    {
        int run;
        lock (_lock)
        {
            if (RuntimeId is null || _reducer.TurnLive) return;
            run = ++_estimateRun;
        }
        for (var attempt = 0; ; attempt++)
        {
            int? compressions;
            lock (_lock) compressions = _meter.Compressions;
            var breakdown = await ContextBreakdownAsync().ConfigureAwait(false);
            lock (_lock)
                if (run != _estimateRun || _reducer.TurnLive) return;
            if (breakdown is not null && (breakdown.Max > 0 || breakdown.Categories.Count > 0))
            {
                Set(() => (_estimate, _estimateCompressions) = (breakdown, compressions));
                return;
            }
            if (attempt >= EstimateRetry.Length)
            {
                Set(() => _estimate = null);
                return;
            }
            await Task.Delay(EstimateRetry[attempt]).ConfigureAwait(false);
        }
    }

    /// <summary>True while a prompt waits on the person: the tab and the strip say so.</summary>
    public bool NeedsInput { get { lock (_lock) return _prompts.Count > 0; } }

    /// <summary>Raised after any change. <paramref name="structural"/> false means only streamed text grew (coalesce repaints).</summary>
    public event Action<bool>? Changed;

    /// <summary>The agent asked the client to open or close its preview pane (<c>preview.open</c> / <c>preview.close</c>).</summary>
    public event Action<GatewayEvent>? PreviewRequested;

    /// <summary>The chat needs the person: an approval or question arrived live, or a turn finished or failed. Raised outside the session lock.</summary>
    public event Action<Mercury.Core.Attention.AttentionSignal>? NeedsUser;

    private readonly List<Mercury.Core.Attention.AttentionSignal> _needs = [];

    // The live turn was opened by a gateway notice (a process or subagent finishing) or is hidden scaffolding: its end
    // is not the person's work finishing.
    private bool _quietTurn;

    private void FlushAttention()
    {
        Mercury.Core.Attention.AttentionSignal[] pending;
        lock (_lock)
        {
            if (_needs.Count == 0) return;
            pending = [.. _needs];
            _needs.Clear();
        }
        foreach (var signal in pending) NeedsUser?.Invoke(signal);
    }

    private static Mercury.Core.Attention.AttentionSignal SignalFor(PendingPrompt prompt) => prompt.Kind switch
    {
        PromptKind.Approval => new(Mercury.Core.Attention.AttentionKind.Approval, prompt.Details),
        // Never the value, only what is asked for.
        PromptKind.Secret => new(Mercury.Core.Attention.AttentionKind.Question, prompt.SecretTitle),
        _ => new(Mercury.Core.Attention.AttentionKind.Question, prompt.Questions.FirstOrDefault()?.Question ?? ""),
    };

    private void NoteTurnEndLocked(JsonObject? p)
    {
        var status = Str(p, "status");
        if (status == "interrupted") return;
        var reply = _messages.LastOrDefault(m => m.Role == ChatRole.Assistant);
        if (status == "error")
            _needs.Add(new(Mercury.Core.Attention.AttentionKind.Failed, Str(p, "error") ?? Str(p, "failure_reason") ?? reply?.Error ?? ""));
        else if (!_quietTurn)
            _needs.Add(new(Mercury.Core.Attention.AttentionKind.Finished, reply?.PlainText ?? Str(p, "text") ?? ""));
    }

    private readonly List<GatewayEvent> _previewEvents = [];

    /// <summary>The chat's working folder as the gateway last reported it; a relative path in a preview request is read against it.</summary>
    public string? Cwd { get; private set; }

    // Raised outside the lock, after the events that asked were applied.
    private void FlushPreviewEvents()
    {
        GatewayEvent[] pending;
        lock (_lock)
        {
            if (_previewEvents.Count == 0) return;
            pending = [.. _previewEvents];
            _previewEvents.Clear();
        }
        foreach (var e in pending) PreviewRequested?.Invoke(e);
    }

    /// <summary>The minted session's ids, once a new chat's first prompt creates it.</summary>
    public event Action<string>? Created;

    public IReadOnlyList<ChatMessage> Messages { get { lock (_lock) return [.. _messages]; } }

    // Only the default profile omits the selector: the host-scoped socket serves siblings by name.
    private JsonObject Scoped(JsonObject p)
    {
        if (!IsDefaultProfile) p["profile"] = Profile;
        return p;
    }

    private bool _reattach;

    /// <summary>Why sends are refused right now (its machine is reconnecting); null while the connection is up.</summary>
    public string? ConnectionNote { get; private set; }

    /// <summary>Sets or clears the connection note; the composer shows it and holds sends while it is set.</summary>
    public void SetConnectionNote(string? note)
    {
        lock (_lock) { if (ConnectionNote == note) return; ConnectionNote = note; }
        Changed?.Invoke(true);
    }

    /// <summary>
    /// What this chat holds for a reconnect's <c>client.hello</c>: its live session id, the last event seq it applied
    /// and that numbering's epoch. Null unless it is attached and showing its transcript (anything else reopens in full).
    /// </summary>
    public ReplayCursor? ReconnectCursor()
    {
        lock (_lock)
            return _attached && RuntimeId is { } id && _lastSeq >= 0 && State == ChatLoadState.Ready
                ? new ReplayCursor(id, _lastSeq, _replayEpoch, IsDefaultProfile ? null : Profile)
                : null;
    }

    // The reconnect's replay window for this chat (from client.hello) and whether that connection pages replays.
    private JsonObject? _replayWindow;
    private bool _replayPaging;

    /// <summary>
    /// The machine's connection was replaced (after a drop or a sleep): this chat talks through <paramref name="rpc"/>
    /// from now on. Its tab, draft, files and send guard stay. When the new connection's <c>client.hello</c> carried a
    /// complete replay window for this chat (<paramref name="hello"/>), the next open applies the missed events on top of
    /// what is shown and resumes; otherwise the transcript is re-read and the gateway session resumed again (a turn still
    /// running is picked up from the replay ring, as when opening a running chat).
    /// Returns true when the chat had been opened, so the caller opens it again.
    /// </summary>
    public bool Rebind(IGatewayRpc rpc, GatewayHello? hello = null)
    {
        lock (_lock)
        {
            // The old link may still be alive on the gateway: its subscription is dropped once the new one is known.
            if (RuntimeId is { } runtime && SubscriptionId is { } subscription) _superseded = (_rpc, runtime, subscription);
            _rpc = rpc;
            ConnectionNote = null;
            // Only a chat still attached on the old link holds the cursor its window was cut from.
            _replayWindow = _attached && State == ChatLoadState.Ready ? hello?.WindowFor(RuntimeId) : null;
            _replayPaging = hello?.ReplayPaging == true;
            if (StoredId is null || State == ChatLoadState.NotLoaded && !_attached) return false;
            _attached = false;
            _reattach = true;
            _opening = null;
            SubscriptionId = null;
        }
        return true;
    }

    /// <summary>Loads the transcript and attaches; repeated calls share the one open.</summary>
    public Task OpenAsync()
    {
        lock (_lock)
        {
            if (StoredId is null || State is ChatLoadState.Ready && _attached) return Task.CompletedTask;
            return _opening ??= OpenCoreAsync();
        }
    }

    private async Task OpenCoreAsync()
    {
        bool reattach;
        JsonObject? window;
        bool paging;
        lock (_lock) { reattach = _reattach; window = _replayWindow; paging = _replayPaging; _replayWindow = null; }
        // A re-attach keeps the transcript on screen while it is re-read; only a first open shows the skeleton.
        Set(() => { if (!reattach) State = ChatLoadState.Loading; Error = null; });
        JsonObject? resumed = null;
        if (reattach && GatewayHello.IsComplete(window))
        {
            try
            {
                var (caughtUp, snapshot) = await CatchUpAsync(window!, paging).ConfigureAwait(false);
                if (caughtUp)
                {
                    lock (_lock) { _reattach = false; _opening = null; }
                    AfterAttach();
                    return;
                }
                resumed = snapshot;
            }
            catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException) { }
        }
        // The full re-read below is the path every chat took before client.hello, and still the one any doubt falls back to.
        var transcript = ReadPageAsync(null);
        var resume = resumed is not null ? Task.FromResult<JsonNode?>(resumed) : _rpc.RequestAsync("session.resume", ResumeParams());

        try
        {
            var (rows, cursor) = await transcript.ConfigureAwait(false);
            Set(() =>
            {
                // A live turn may already have painted into the list; history goes in front of it.
                if (reattach) ResetLiveStateLocked();
                var history = TranscriptBuilder.Build(rows);
                TranscriptBuilder.MakeIdsUnique(history, _messages);
                _messages.InsertRange(0, history);
                AgentDelivery.Attach(_messages);
                _olderCursor = cursor;
                State = ChatLoadState.Ready;
            });
        }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException)
        {
            Set(() => { State = ChatLoadState.Failed; Error = e.Message; });
        }

        try
        {
            var snapshot = await resume.ConfigureAwait(false) as JsonObject;
            await AdoptSnapshotAsync(snapshot).ConfigureAwait(false);
            lock (_lock) _reattach = false;
            AfterAttach();
        }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException)
        {
            // A transcript already on screen is replaced by the next open, never prepended to a second time.
            Set(() => { if (State != ChatLoadState.Ready) State = ChatLoadState.Failed; else _reattach = true; Error = $"Couldn't attach: {e.Message}"; });
        }
        finally
        {
            lock (_lock) _opening = null;
        }
    }

    private JsonObject ResumeParams() => Scoped(new JsonObject
    {
        ["session_id"] = StoredId, ["source"] = "desktop", ["omit_messages"] = true, ["defer_history"] = true, ["cols"] = 96,
    });

    private void AfterAttach()
    {
        _ = RefreshBusyModeAsync();
        _ = RefreshContextEstimateAsync();
        _ = RefreshSubagentsAsync();
        _ = RefreshProcessesAsync();
        // A chat whose agent isn't loaded reports no effort until a turn runs: show the agent's default meanwhile.
        if (Effort is null) _ = LoadDefaultEffortAsync();
    }

    /// <summary>Most <c>session.events.since</c> pages one catch-up reads before it gives up and re-reads the transcript.</summary>
    internal const int MaxReplayPages = 64;

    /// <summary>
    /// A reconnect whose <c>client.hello</c> answered this chat's window: the missed events go on top of what is shown
    /// (seq-fenced, exactly as live frames), the pages the byte budget cut are read with <c>session.events.since</c>,
    /// then the session is resumed on the new connection and whatever arrived between the hello and the resume is read
    /// the same way. Returns (true, snapshot) when the chat is caught up and attached; (false, snapshot-or-null) when
    /// anything is in doubt (a refused or lost page, a runtime or epoch that moved), so the caller re-reads the
    /// transcript, reusing the snapshot when the resume already happened.
    /// </summary>
    private async Task<(bool CaughtUp, JsonObject? Snapshot)> CatchUpAsync(JsonObject window, bool paging)
    {
        string? runtime;
        string? epoch;
        lock (_lock) { runtime = RuntimeId; epoch = _replayEpoch; }
        if (runtime is null) return (false, null);
        // How far this chat has seen: the last applied seq, or the window's latest_seq once a window came uncut.
        var seen = ApplyReplayPage(window);
        var page = window;
        for (var pages = 0; GatewayHello.More(page); pages++)
        {
            if (pages >= MaxReplayPages || await ReadReplayPageAsync(runtime, epoch, paging).ConfigureAwait(false) is not { } next) return (false, null);
            page = next;
            seen = ApplyReplayPage(page);
        }

        var snapshot = await _rpc.RequestAsync("session.resume", ResumeParams()).ConfigureAwait(false) as JsonObject;
        if (snapshot is null) return (false, null);
        // Another runtime, or a restarted owner's numbering: the cursor means nothing there.
        if (Str(snapshot, "session_id") != runtime || epoch is not null && Str(snapshot, "replay_epoch") is { } now && now != epoch)
            return (false, snapshot);
        var last = Long(snapshot["last_sequence"]) ?? 0;
        for (var pages = 0; seen < last; pages++)
        {
            if (pages >= MaxReplayPages || await ReadReplayPageAsync(runtime, epoch, paging).ConfigureAwait(false) is not { } gap) return (false, snapshot);
            seen = ApplyReplayPage(gap);
            // The ring has nothing newer yet the snapshot is ahead: events are missing, so only a re-read is safe.
            if (seen < last && !GatewayHello.More(gap)) return (false, snapshot);
        }
        await AdoptSnapshotAsync(snapshot, caughtUp: true).ConfigureAwait(false);
        return (true, snapshot);
    }

    // One replay page through the live path (ApplyLocked fences seqs already applied). Its side effects are the
    // reference client's for replayed frames: no preview offers. Returns how far the chat has now seen.
    private long ApplyReplayPage(JsonObject page)
    {
        lock (_lock)
        {
            var previews = _previewEvents.Count;
            foreach (var node in page["events"] as JsonArray ?? [])
                if (node is JsonObject ev && Str(ev, "type") is { } type)
                    ApplyLocked(new GatewayEvent(type, Str(ev, "session_id") ?? RuntimeId, ev["payload"]?.DeepClone(), (JsonObject)ev.DeepClone()));
            if (_previewEvents.Count > previews) _previewEvents.RemoveRange(previews, _previewEvents.Count - previews);
            // An uncut window answers everything up to its latest_seq, whether or not each seq carried a frame.
            return GatewayHello.More(page) ? _lastSeq : Math.Max(_lastSeq, Long(page["latest_seq"]) ?? _lastSeq);
        }
    }

    // The next page after what this chat has applied; null when it is refused, lost or incomplete.
    private async Task<JsonObject?> ReadReplayPageAsync(string runtime, string? epoch, bool paging)
    {
        long from;
        lock (_lock) from = _lastSeq;
        var p = new JsonObject { ["session_id"] = runtime, ["last_sequence"] = from };
        if (epoch is not null) p["replay_epoch"] = epoch;
        // Only a connection that advertised replay_paging accepts the limit; an older one refuses the key.
        if (paging) p["max_bytes"] = GatewayHello.ReplayBudgetBytes;
        try
        {
            var page = await _rpc.RequestAsync("session.events.since", Scoped(p), TimeSpan.FromSeconds(10)).ConfigureAwait(false) as JsonObject;
            return GatewayHello.IsComplete(page) ? page : null;
        }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException) { return null; }
    }

    // The stored transcript replaces what was shown, so the live pieces built on it start over; the resume's snapshot
    // and replay ring rebuild a running turn, its prompts and its queue. What was seen queued goes too: a row that
    // started meanwhile is in the stored transcript now, so the snapshot listing it started must not paint it again
    // (rows still queued are seen again in the snapshot's queue).
    private void ResetLiveStateLocked()
    {
        _messages.Clear();
        _reducer = new TurnReducer(_messages);
        _activity.Clear();
        _prompts.Clear();
        _bubbleFor.Clear();
        _seenQueued.Clear();
    }

    // caughtUp: a reconnect's catch-up already applied every event up to the snapshot on top of what is shown, so the
    // ring is not read again (it would paint the turn twice) and the seq cursor only moves forward.
    private async Task AdoptSnapshotAsync(JsonObject? snapshot, bool caughtUp = false)
    {
        if (snapshot is null) return;
        var running = snapshot["running"]?.GetValueKind() == JsonValueKind.True;
        var generation = Long(snapshot["execution_generation"]) ?? 0;
        var lastSeq = Long(snapshot["last_sequence"]) ?? 0;
        var replay = running && !caughtUp ? await ReadInFlightTurnAsync(snapshot, generation, lastSeq).ConfigureAwait(false) : [];
        // The ring holds the turn from its start: it rebuilds the live bubble, replacing the turn's partial stored rows.
        var ringOwnsTurn = replay.Any(e => e.Type == "message.start");

        (IGatewayRpc Rpc, string Runtime, string Subscription)? stale;
        lock (_lock)
        {
            RuntimeId = Str(snapshot, "session_id") ?? StoredId;
            // A re-attach of the chat this session created keeps its runtime id the one it sends to.
            var sameChat = (Str(snapshot, "stored_session_id") ?? StoredId) == StoredId;
            StoredId = Str(snapshot, "stored_session_id") ?? StoredId;
            if (sameChat) _ownSession = RuntimeId;
            SubscriptionId = Str(snapshot, "subscription_id");
            stale = _superseded is { } old && old.Subscription != SubscriptionId ? old : null;
            _superseded = null;
            _processesDetached = false;
            ExecutionGeneration = caughtUp ? Math.Max(ExecutionGeneration, generation) : generation;
            _lastSeq = caughtUp ? Math.Max(_lastSeq, lastSeq) : lastSeq;
            _replayEpoch = Str(snapshot, "replay_epoch") ?? _replayEpoch;
            _attached = true;
            AdoptRouteLocked(snapshot["info"] as JsonObject);
            Revision = Math.Max(Revision, Long(snapshot["revision"]) ?? 0);
            foreach (var ev in replay)
            {
                // Without the turn's start the stored rows already hold its text; replay only what they lack.
                if (ringOwnsTurn || ev.Type is not ("message.delta" or "message.interim" or "reasoning.delta" or "reasoning.available"))
                    _reducer.Apply(ev);
                _activity.Apply(ev.Type, ev.Payload as JsonObject);
                ApplyPromptEventLocked(ev);
                if (ev.Type == "message.start" && Str(ev.Payload as JsonObject, "display_kind") is var shown)
                    _quietTurn = GatewayNotice.IsNotice(shown) || shown == GatewayNotice.Hidden;
                // A turn reopened mid-delegation: its children's events are in the ring too.
                if (ev.Type.StartsWith("subagent.", StringComparison.Ordinal)) ApplySubagentLocked(ev.Type, ev.Payload as JsonObject);
            }
            if (snapshot["pending"] is JsonArray queue) ApplyPendingLocked(queue);
            _meter = _meter.Apply("session.info", snapshot["info"] as JsonObject);
            // The snapshot is the authority on which prompts are still open: a caught-up chat drops a card it no longer
            // lists (answered elsewhere during the drop). A frame copy stays unless the snapshot lists the open requests
            // (an owner may leave them out, and a frame redelivered by the hello must not vanish for that).
            if (caughtUp) RemovePromptLocked(p => !Listed(snapshot, p) && (p.FrameId is null || snapshot["open_requests"] is JsonArray));
            // The snapshot lists every prompt still open, whatever the ring still holds.
            foreach (var entry in (snapshot["prompts"] as JsonArray ?? []).OfType<JsonObject>())
                if (PendingPrompt.FromEvent(entry) is { } prompt) AddPromptLocked(prompt);
            foreach (var entry in (snapshot["open_requests"] as JsonArray ?? []).OfType<JsonObject>())
                if (entry["id"] is { } id && Str(entry, "method") is { } method && entry["params"] is JsonObject ps
                    && PendingPrompt.FromRequest(new GatewayServerRequest(id.DeepClone(), method, (JsonObject)ps.DeepClone())) is { } open)
                    AddPromptLocked(open);
            if (ringOwnsTurn) DropStoredCopyOfLiveTurn(_messages);
            if (running && !_reducer.TurnLive)
            {
                _reducer.Apply(new GatewayEvent("message.start", RuntimeId, new JsonObject(), null));
                if (_activity.Current is null) _activity.Apply("message.start", null);
            }
            // The turn began when its prompt was stored; the replayed frames carry no clock of their own.
            if (running) _activity.StartedAt(_messages.LastOrDefault(m => m.Role == ChatRole.User)?.Timestamp);
            // The ring is history the person may already have seen; only frames from here on are news.
            _needs.Clear();
            // ApplyLocked fences anything at or below the snapshot's last sequence.
            foreach (var ev in _early.OrderBy(e => e.Seq ?? long.MaxValue)) ApplyLocked(ev);
            _early.Clear();
        }
        if (stale is { } old2) SubscriptionDrop = DropSubscriptionAsync(old2.Rpc, old2.Runtime, old2.Subscription);
        Trace(caughtUp ? "catch-up" : "open", RuntimeId);
        FlushPreviewEvents();
        Changed?.Invoke(true);
        FlushAttention();
    }

    // The snapshot names this prompt among its open prompts or open requests.
    private static bool Listed(JsonObject snapshot, PendingPrompt prompt) =>
        (snapshot["prompts"] as JsonArray ?? []).OfType<JsonObject>().Any(e => PendingPrompt.FromEvent(e) is { } listed && (prompt.Answers(listed.Id) || listed.QueueId is { } q && prompt.Answers(q)))
        || (snapshot["open_requests"] as JsonArray ?? []).OfType<JsonObject>().Any(e => e["id"] is JsonValue id && prompt.Answers(id.ToString()));

    private async Task DropSubscriptionAsync(IGatewayRpc rpc, string runtime, string subscription)
    {
        try
        {
            await rpc.RequestAsync("session.detach", Scoped(new JsonObject { ["session_id"] = runtime, ["subscription_id"] = subscription }), TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException) { }
    }

    /// <summary>
    /// The running turn's frames from the gateway's replay ring (it holds the last ~512). The request must carry the
    /// snapshot's <c>replay_epoch</c> and a cursor the ring still covers, or it answers <c>snapshot_required</c> with no
    /// events; a wide window is tried first, then narrower ones.
    /// </summary>
    private async Task<List<GatewayEvent>> ReadInFlightTurnAsync(JsonObject snapshot, long generation, long lastSeq)
    {
        foreach (var window in (long[])[500, 250, 100, 30])
        {
            try
            {
                var since = await _rpc.RequestAsync("session.events.since", Scoped(new JsonObject
                {
                    ["session_id"] = Str(snapshot, "session_id"),
                    ["last_sequence"] = Math.Max(0, lastSeq - window),
                    ["replay_epoch"] = Str(snapshot, "replay_epoch"),
                }), TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                if (since?["snapshot_required"]?.GetValueKind() == JsonValueKind.True) continue;
                List<GatewayEvent> frames = [];
                foreach (var node in since?["events"] as JsonArray ?? [])
                    if (node is JsonObject ev && Str(ev, "type") is { } type && Long(ev["execution_generation"]) == generation && Long(ev["seq"]) <= lastSeq)
                        frames.Add(new GatewayEvent(type, Str(ev, "session_id"), ev["payload"], ev));
                return [.. frames.OrderBy(e => e.Seq)];
            }
            catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException)
            {
                return [];
            }
        }
        return [];
    }

    /// <summary>
    /// The in-flight turn persists rows as it goes, so the transcript may hold a partial copy of the turn the ring just
    /// rebuilt. The stored bubble right before the live one goes only when everything in it is in the live one (its
    /// tool calls by id, its text and thinking by content): a finished earlier answer never matches and stays.
    /// </summary>
    private static void DropStoredCopyOfLiveTurn(List<ChatMessage> messages)
    {
        var live = messages.FindLastIndex(m => m is { Role: ChatRole.Assistant, Pending: true });
        if (live < 1 || messages[live - 1] is not { Role: ChatRole.Assistant, Pending: false } stored) return;
        static string Squash(string s) => string.Concat(s.Where(c => !char.IsWhiteSpace(c)));
        var liveTools = messages[live].Parts.OfType<ToolPart>().Select(t => t.ToolId).ToHashSet();
        var liveText = Squash(string.Concat(messages[live].Parts.Select(p => p switch { TextPart t => t.Text, ReasoningPart r => r.Text, _ => "" })));
        var covered = stored.Parts.All(p => p switch
        {
            ToolPart t => liveTools.Contains(t.ToolId),
            TextPart t => liveText.Contains(Squash(t.Text), StringComparison.Ordinal),
            ReasoningPart r => liveText.Contains(Squash(r.Text), StringComparison.Ordinal),
            _ => false,
        });
        if (covered && stored.Parts.Count > 0) messages.RemoveAt(live - 1);
    }

    /// <summary>Reads one page of history, newest first: rows come back oldest first inside the page.</summary>
    private async Task<(List<JsonNode?> Rows, string? Cursor)> ReadPageAsync(string? cursor)
    {
        var page = await _rpc.RequestAsync("session.transcript", Scoped(new JsonObject
        {
            ["session_id"] = StoredId, ["order"] = "latest", ["limit"] = PageSize, ["cursor"] = cursor,
        })).ConfigureAwait(false);
        return ([.. page?["rows"] as JsonArray ?? []], Str(page as JsonObject, "next_cursor"));
    }

    /// <summary>Prepends the next older page. Returns how many bubbles were added (0 when none are left).</summary>
    public async Task<int> LoadOlderAsync()
    {
        string? cursor;
        lock (_lock)
        {
            if (_olderCursor is null || LoadingOlder) return 0;
            cursor = _olderCursor;
            LoadingOlder = true;
        }
        try
        {
            var (rows, next) = await ReadPageAsync(cursor).ConfigureAwait(false);
            var older = TranscriptBuilder.Build(rows);
            int added = 0;
            Set(() =>
            {
                // A turn split across the page edge: its tool rows end this page and its bubble starts the shown list.
                if (older.Count > 0 && _messages.Count > 0 && older[^1].Role == ChatRole.Assistant && _messages[0].Role == ChatRole.Assistant && _messages[0].Parts.Count > 0 && !_messages[0].Pending)
                {
                    _messages[0].Parts.InsertRange(0, older[^1].Parts);
                    _messages[0].Touch();
                    older.RemoveAt(older.Count - 1);
                }
                TranscriptBuilder.MakeIdsUnique(older, _messages);
                _messages.InsertRange(0, older);
                AgentDelivery.Attach(_messages);
                _olderCursor = next;
                added = older.Count;
            });
            return added;
        }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException)
        {
            Set(() => Error = e.Message);
            return 0;
        }
        finally
        {
            Set(() => LoadingOlder = false);
        }
    }

    /// <summary>Sends a prompt with the composer's attachments; a new chat mints its session first. The prompt shows
    /// at once, unconfirmed.</summary>
    public async Task SendAsync(string text)
    {
        // A folder walked into from the @ menu and never committed is still the reference picked (path-refs.ts).
        // The machine is reconnecting: nothing is taken from the composer, and the note says why.
        if (ConnectionNote is not null) return;
        text = ComposerRefs.Pathify(text.Trim());
        var attachments = TakeDraftAttachments();
        if (text.Length == 0 && attachments.Count == 0) return;
        // Nothing goes into a messaging room's session unless the person chose to (before any correction or upload).
        if (RefuseMessagingSend(text, attachments)) return;
        // A redirect or steer carries text only (the reference client: no tool-result image carriage), so a message
        // with attachments always waits for the next turn, whatever the busy setting says.
        if (attachments.Count == 0 && CorrectionMode() is { } mode && await CorrectAsync(text, mode).ConfigureAwait(false)) return;
        await SubmitAsync(text, attachments).ConfigureAwait(false);
    }

    /// <summary>
    /// What Enter does while a turn runs, from the profile's <c>display.busy_input_mode</c> (read with
    /// <c>config.get {key: "busy"}</c>, as the reference client does). Null until it is read: an unread setting
    /// queues rather than risk turning an intended queue into an interrupt.
    /// </summary>
    public BusyInputMode? BusyMode { get; private set; }

    // A correction only when a turn is running, its tools are not parked on an approval or question card (a steer
    // cannot reach the model then), and the setting asks for one.
    private BusyInputMode? CorrectionMode()
    {
        lock (_lock)
            return _reducer.TurnLive && _prompts.Count == 0 && RuntimeId is not null && BusyMode is BusyInputMode.Interrupt or BusyInputMode.Steer
                ? BusyMode
                : null;
    }

    /// <summary>Re-reads the busy setting (opening the chat, and after each turn, so a change elsewhere is followed).</summary>
    public async Task RefreshBusyModeAsync()
    {
        if (RuntimeId is not { } id) return;
        try
        {
            var mode = BusyInput.Parse(await _rpc.RequestAsync("config.get", Scoped(new JsonObject { ["key"] = "busy", ["session_id"] = id }), TimeSpan.FromSeconds(10)).ConfigureAwait(false));
            lock (_lock) BusyMode = mode;
        }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException) { }
    }

    // Sends the text into the running turn. False when no agent saw it, so the caller queues it instead.
    private async Task<bool> CorrectAsync(string text, BusyInputMode mode)
    {
        ChatMessage? correction = null;
        string? id;
        long generation;
        lock (_lock) (id, generation) = (RuntimeId, ExecutionGeneration);
        Set(() => correction = _reducer.AddCorrection(text));
        CorrectionOutcome outcome;
        try
        {
            var result = await _rpc.RequestAsync(mode == BusyInputMode.Steer ? "session.steer" : "session.redirect", Scoped(new JsonObject
            {
                ["session_id"] = id, ["execution_generation"] = generation, ["text"] = text,
            })).ConfigureAwait(false);
            outcome = BusyInput.Outcome(result, mode);
        }
        catch (GatewayRpcException e) when ((e.ErrorData?["reason"] as JsonValue)?.TryGetValue<string>(out var reason) == true && BusyInput.UndeliveredReasons.Contains(reason))
        {
            outcome = CorrectionOutcome.Undelivered;
        }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException)
        {
            Set(() => _reducer.FailPrompt(correction!, e.Message));
            return true;
        }
        Set(() =>
        {
            switch (outcome)
            {
                case CorrectionOutcome.Joined:
                    _reducer.JoinCorrection(correction!);
                    break;
                case CorrectionOutcome.NextTurn:
                    // It waits at the end, unconfirmed, and the next turn's start confirms it like any sent prompt.
                    break;
                case CorrectionOutcome.Refused:
                    // It may have reached the agent already, so it is never sent twice; the bubble says so.
                    correction!.Error = "The running turn didn't confirm it took this message.";
                    correction.Touch();
                    break;
                default:
                    _reducer.DropCorrection(correction!);
                    break;
            }
        });
        return outcome != CorrectionOutcome.Undelivered;
    }

    /// <summary>
    /// Sends a message that failed, or that the running turn didn't confirm, again, because the person asked: one refused by
    /// the running turn may have reached the agent, so Mercury never resends it on its own. The failed bubble goes, and its
    /// text and attachments go out as a new message would (into the running turn, or queued behind it).
    /// </summary>
    public async Task ResendAsync(ChatMessage failed)
    {
        if (failed.Role != ChatRole.User || failed.Error is null) return;
        var text = failed.PlainText;
        List<MessageAttachment> kept = [.. failed.Attachments];
        Set(() => _reducer.DropCorrection(failed));
        if (kept.Count == 0 && CorrectionMode() is { } mode && await CorrectAsync(text, mode).ConfigureAwait(false)) return;
        await SubmitAsync(text, [], kept).ConfigureAwait(false);
    }

    private async Task SubmitAsync(string text, IReadOnlyList<ComposerAttachment> attachments, IReadOnlyList<MessageAttachment>? kept = null)
    {
        ChatMessage? prompt = null;
        QueuedPrompt? local = null;
        bool turnAlreadyLive = false;
        kept ??= [];
        var shown = attachments.Select(a => a.Display).Concat(kept).ToList();
        var label = text.Length > 0 ? text : string.Join(", ", shown.Select(a => a.Name));
        Set(() =>
        {
            turnAlreadyLive = _reducer.TurnLive;
            // Behind a running turn the message waits in the queue strip, not the transcript: it joins the transcript
            // when its own turn starts, so it never lands in the middle of the reply still streaming.
            if (turnAlreadyLive) _localQueued.Add(local = new QueuedPrompt($"local-{Guid.NewGuid():N}", label, Local: true));
            else
            {
                prompt = _reducer.AddPrompt(text, shown);
                _activity.Sending();
            }
        });
        try
        {
            if (RuntimeId is null && StoredId is null)
            {
                var create = new JsonObject { ["source"] = "gui", ["request_id"] = Guid.NewGuid().ToString() };
                if (Hidden) create["hidden"] = true;
                var snapshot = await _rpc.RequestAsync("session.create", Scoped(create)).ConfigureAwait(false) as JsonObject;
                lock (_lock)
                {
                    RuntimeId = Str(snapshot, "session_id");
                    AdoptRouteLocked(snapshot?["info"] as JsonObject);
                    Revision = Math.Max(Revision, Long(snapshot?["revision"]) ?? 0);
                    StoredId = Str(snapshot, "stored_session_id") ?? RuntimeId;
                    SubscriptionId = Str(snapshot, "subscription_id");
                    ExecutionGeneration = Long(snapshot?["execution_generation"]) ?? 0;
                    _lastSeq = Long(snapshot?["last_sequence"]) ?? 0;
                    _replayEpoch = Str(snapshot, "replay_epoch");
                    _attached = true;
                    _meter = _meter.Apply("session.info", snapshot?["info"] as JsonObject);
                }
                lock (_lock) _ownSession = RuntimeId;
                Trace("create", RuntimeId);
                if (StoredId is { } id) Created?.Invoke(id);
                await ApplyPendingRouteAsync().ConfigureAwait(false);
                _ = RefreshBusyModeAsync();
            }
            else if (!_attached)
            {
                await OpenAsync().ConfigureAwait(false);
            }
            var sessionId = RuntimeId ?? StoredId;
            // A new chat sends only to what its own session.create returned; and opening a stored chat may have just
            // revealed it belongs to a messaging room. Either way nothing reaches the gateway.
            if (_startedNew && (sessionId is null || sessionId != _ownSession))
            {
                Refuse(prompt, local, attachments, NoOwnSession, sessionId);
                return;
            }
            if (MessagingRefusal() is { } why)
            {
                Refuse(prompt, local, attachments, why, sessionId);
                return;
            }
            Trace("submit", sessionId);
            var (wireText, media) = await StageAsync(sessionId!, text, attachments, kept).ConfigureAwait(false);
            var submit = new JsonObject
            {
                ["session_id"] = sessionId, ["text"] = wireText, ["submission_id"] = Guid.NewGuid().ToString(),
            };
            if (media is not null) submit["attachments"] = media;
            var receipt = await _rpc.RequestAsync("prompt.submit", Scoped(submit)).ConfigureAwait(false) as JsonObject;
            var status = Str(receipt, "status");
            var admission = Str(receipt, "admission_id");
            Set(() =>
            {
                if (local is not null) _localQueued.Remove(local);
                if (status == "terminal")
                {
                    if (prompt is not null) _reducer.FailPrompt(prompt, Str(receipt, "outcome") ?? "The gateway refused the prompt.");
                    else Error = $"Couldn't queue the message: {Str(receipt, "outcome") ?? "refused"}";
                    return;
                }
                if (admission is not null)
                {
                    if (prompt is not null) _bubbleFor[admission] = prompt;
                    else
                    {
                        _seenQueued.Add(admission);
                        if (shown.Count > 0) _attachmentsFor[admission] = shown;
                        // The queue strip shows it until the gateway's pending list does (or its turn already began).
                        if (status == "started") StartQueuedLocked(admission, text);
                        else if (_pending.All(q => q.Id != admission)) _pending.Add(new QueuedPrompt(admission, label));
                    }
                }
                if (status == "queued" && turnAlreadyLive) _activity.Queued();
                else if (_activity.Current?.Kind == ActivityKind.Sending) _activity.Apply("message.start", null);
            });
        }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException or AttachmentException)
        {
            Set(() =>
            {
                // Nothing reached the agent: the files go back to the composer, ready to send again.
                if (attachments.Count > 0) _draftAttachments.InsertRange(0, attachments.Where(a => _draftAttachments.All(d => d.Id != a.Id)));
                if (local is not null)
                {
                    _localQueued.Remove(local);
                    Error = $"Couldn't queue the message: {e.Message}";
                }
                if (prompt is not null) _reducer.FailPrompt(prompt, e.Message);
                if (!_reducer.TurnLive) _activity.Clear();
            });
        }
    }

    /// <summary>
    /// Puts each attachment where <c>prompt.submit</c> can name it: images and clips go up as bytes and come back as
    /// gateway paths for <c>attachments</c>; other files go through <c>file.attach</c>, whose <c>@file:</c> ref leads
    /// the text. Staging needs the session subscribed, which the caller has done.
    /// </summary>
    private async Task<(string Text, JsonArray? Media)> StageAsync(string sessionId, string text, IReadOnlyList<ComposerAttachment> attachments,
        IReadOnlyList<MessageAttachment> kept)
    {
        if (attachments.Count == 0 && kept.Count == 0) return (text, null);
        var (keptRefs, keptMedia) = Attachments.Resend(kept);
        var refs = new List<string>(keptRefs);
        var media = keptMedia ?? [];
        var upload = TimeSpan.FromMinutes(3);
        foreach (var a in attachments)
        {
            try
            {
                if (a.RefText is { } refText)
                {
                    refs.Add(refText);
                    continue;
                }
                if (a.IsMedia)
                {
                    var bytes = a.Bytes ?? await File.ReadAllBytesAsync(a.LocalPath!).ConfigureAwait(false);
                    var staged = await _rpc.RequestAsync(a.Kind == AttachmentKind.Image ? "image.attach_bytes" : "media.attach_bytes", Scoped(new JsonObject
                    {
                        ["session_id"] = sessionId, ["content_base64"] = Convert.ToBase64String(bytes), ["filename"] = a.Name,
                    }), upload).ConfigureAwait(false) as JsonObject;
                    media.Add(new JsonObject { ["path"] = Str(staged, "path"), ["mime"] = Str(staged, "mime") ?? a.Mime });
                    continue;
                }
                JsonNode? attached = null;
                if (GatewayReadsLocalFiles && a.LocalPath is { } path)
                {
                    try
                    {
                        attached = await _rpc.RequestAsync("file.attach", Scoped(new JsonObject { ["session_id"] = sessionId, ["path"] = path }), upload).ConfigureAwait(false);
                    }
                    // macOS privacy can stop the gateway opening a file this app may read: send its bytes instead,
                    // as the reference client does.
                    catch (GatewayRpcException e) when (e.Reason == "permission_denied" || (e.ErrorData?["reason"] as JsonValue)?.ToString() == "permission_denied") { }
                }
                attached ??= await _rpc.RequestAsync("file.attach", Scoped(new JsonObject
                {
                    ["session_id"] = sessionId, ["name"] = a.Name,
                    ["data_url"] = Attachments.DataUrl(a.Mime, a.Bytes ?? await File.ReadAllBytesAsync(a.LocalPath!).ConfigureAwait(false)),
                }), upload).ConfigureAwait(false);
                refs.Add(Str(attached as JsonObject, "ref_text") ?? throw new AttachmentException($"Couldn't attach {a.Name}: the gateway gave no reference."));
            }
            catch (Exception e) when (e is GatewayRpcException or IOException or UnauthorizedAccessException)
            {
                throw new AttachmentException($"Couldn't attach {a.Name}: {e.Message}");
            }
        }
        return (Attachments.ComposeText(text, refs, attachments.Select(a => a.Kind).Concat(kept.Select(k => k.Kind))), media.Count > 0 ? media : null);
    }

    /// <summary>Messages waiting behind the running turn, in send order: ours still in flight, then the gateway's queue.</summary>
    public IReadOnlyList<QueuedPrompt> Queued
    {
        // A send whose row the gateway already lists (its receipt still on the way) shows once. A lost turn with the same
        // words is another message: the person may be sending it again.
        get { lock (_lock) return [.. _localQueued.Where(l => _pending.All(p => p.Lost || p.Text != l.Text)), .. _pending]; }
    }

    /// <summary>Withdraws a queued message before its turn starts. A lost turn is acknowledged instead (<see cref="ResolveLostAsync"/>).</summary>
    public Task RemoveQueuedAsync(QueuedPrompt queued) =>
        queued.Lost ? ResolveLostAsync(queued) : QueuedActionAsync(queued, "prompt.cancel", new JsonObject(), "remove");

    /// <summary>Hands a queued message to the running turn now, instead of waiting for it to end.</summary>
    public Task SteerQueuedAsync(QueuedPrompt queued) => QueuedActionAsync(queued, "prompt.steer_queued", new JsonObject(), "send");

    /// <summary>Replaces a queued message's text (the gateway re-queues it at the back under a new id).</summary>
    public Task EditQueuedAsync(QueuedPrompt queued, string text) =>
        text.Trim() is { Length: > 0 } t
            ? QueuedActionAsync(queued, "prompt.replace_queued", new JsonObject { ["text"] = t, ["submission_id"] = Guid.NewGuid().ToString() }, "edit")
            : RemoveQueuedAsync(queued);

    /// <summary>The gateway answered that it serves neither <c>prompt.resolve_unknown</c> nor
    /// <c>prompt.recheck_detached_hold</c>: a lost turn still shows, without actions.</summary>
    public bool LostTurnActionsUnsupported { get; private set; }

    /// <summary>
    /// Acknowledges a turn lost across a gateway restart so the queue behind it moves on. The gateway settles it as
    /// interrupted and never runs it again; nor does Mercury send it again, because the agent may already have acted
    /// on it. The person can send the words again themselves.
    /// </summary>
    public async Task ResolveLostAsync(QueuedPrompt lost)
    {
        if (!lost.CanResolve || RuntimeId is null) return;
        Set(() => _pending.RemoveAll(q => q.Id == lost.Id));
        try
        {
            await _rpc.RequestAsync("prompt.resolve_unknown", Scoped(new JsonObject
            {
                ["session_id"] = RuntimeId, ["admission_id"] = lost.Id, ["execution_generation"] = lost.Generation,
            })).ConfigureAwait(false);
        }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException)
        {
            Set(() =>
            {
                // The next pending list is the truth; until then the row stays where it was.
                if (_pending.All(q => q.Id != lost.Id)) _pending.Insert(0, lost);
                if (e is GatewayRpcException { UnknownMethod: true }) LostTurnActionsUnsupported = true;
                else Error = $"Couldn't resolve the lost turn: {e.Message}";
            });
        }
    }

    /// <summary>
    /// Asks the gateway to check again whether a held turn's worker is still running, once its own checks are over.
    /// Nothing is discarded or retried here: a worker found gone lets the queue move on, one found alive finishes its
    /// turn, and the gateway's next pending list shows either.
    /// </summary>
    public async Task<HoldCheck> RecheckLostAsync(QueuedPrompt held)
    {
        if (!held.Lost || !held.Held || held.Generation is null || RuntimeId is null) return HoldCheck.Failed;
        try
        {
            var result = await _rpc.RequestAsync("prompt.recheck_detached_hold", Scoped(new JsonObject
            {
                ["session_id"] = RuntimeId, ["admission_id"] = held.Id, ["execution_generation"] = held.Generation,
            })).ConfigureAwait(false) as JsonObject;
            return Str(result, "status") switch
            {
                "alive" => HoldCheck.Alive,
                "dead" => HoldCheck.Dead,
                _ => HoldCheck.Unverified,
            };
        }
        catch (GatewayRpcException e) when (e.UnknownMethod)
        {
            Set(() => LostTurnActionsUnsupported = true);
            return HoldCheck.Unsupported;
        }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException)
        {
            return HoldCheck.Failed;
        }
    }

    // The row goes (or changes) at once; the next pending list from the gateway is the truth either way.
    private async Task QueuedActionAsync(QueuedPrompt queued, string method, JsonObject extra, string verb)
    {
        if (queued.Local || RuntimeId is null) return;
        Set(() => _pending.RemoveAll(q => q.Id == queued.Id));
        extra["session_id"] = RuntimeId;
        extra["admission_id"] = queued.Id;
        try { await _rpc.RequestAsync(method, Scoped(extra)).ConfigureAwait(false); }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException)
        {
            Set(() =>
            {
                if (_pending.All(q => q.Id != queued.Id)) _pending.Insert(0, queued);
                Error = $"Couldn't {verb} the queued message: {e.Message}";
            });
        }
    }

    // The gateway's queue as of this session.info / snapshot. A queued row seen here and later reported started is a
    // turn beginning: its message joins the transcript then. Rows first seen already started (the turn running when
    // the chat opened) are in the stored transcript, and a row steered into the running turn has no turn of its own.
    private bool ApplyPendingLocked(JsonArray pending)
    {
        var queued = new List<QueuedPrompt>();
        var changed = false;
        foreach (var entry in pending.OfType<JsonObject>())
        {
            // A notice the gateway queued for itself is not the person's message: no queue row, no bubble.
            if (entry["display_kind"] is JsonValue dk && dk.TryGetValue<string>(out var kind) && (GatewayNotice.IsNotice(kind) || kind == GatewayNotice.Hidden)) continue;
            if (QueuedPrompt.FromPending(entry) is not var (row, status, steering)) continue;
            // An automation's result is no message of the person's either: its turn's message.start paints the notice.
            // (An automation's lost turn needs nobody: the gateway settles it itself.)
            if (row.Automation) continue;
            if (row.Lost)
            {
                // The hold's deadline was read against this fanout's clock; a repeat of the same hold keeps the first
                // reading, so an unchanged queue stays unchanged.
                if (row.Held && _pending.Find(p => p.Id == row.Id && p.Held) is { ChecksUntil: { } until }) row = row with { ChecksUntil = until };
                // Not marked seen: a held worker found alive resumes as started, and its prompt is already in the
                // transcript from before the restart.
                queued.Add(row);
            }
            else if (status == "queued")
            {
                queued.Add(row);
                _seenQueued.Add(row.Id);
            }
            else if (status == "started" && !steering && _seenQueued.Contains(row.Id) && !_bubbleFor.ContainsKey(row.Id))
            {
                StartQueuedLocked(row.Id, row.Text, row.Files);
                changed = true;
            }
        }
        if (!queued.SequenceEqual(_pending)) changed = true;
        _pending.Clear();
        _pending.AddRange(queued);
        return changed;
    }

    private void StartQueuedLocked(string admission, string text, IReadOnlyList<MessageAttachment>? files = null)
    {
        if (_bubbleFor.ContainsKey(admission)) return;
        // Sent from here, the files (and their previews) are known; queued elsewhere, the gateway's entry names them.
        if (!_attachmentsFor.Remove(admission, out var shown)) shown = files;
        _bubbleFor[admission] = _reducer.AddStartedPrompt(text, shown);
    }

    /// <summary>How one task of a background delegation ended, as <c>subagent.list</c> last said; null while it runs or unknown.</summary>
    public (SubagentStatus Status, string? Error)? DelegationOutcome(string delegationId, int taskIndex)
    {
        lock (_lock) return _subagents.Outcome(delegationId, taskIndex);
    }

    /// <summary>The children delegated in this chat, newest last: copies, safe to read while events arrive.</summary>
    public IReadOnlyList<SubagentState> Subagents
    {
        get { lock (_lock) return [.. _subagents.All.Select(s => s.Copy())]; }
    }

    /// <summary>A child is still working. A background delegation outlives the turn that started it, so a chat can be
    /// busy with no turn of its own running.</summary>
    public bool SubagentsWorking
    {
        get { lock (_lock) return _subagents.All.Any(s => s.Live); }
    }

    /// <summary>The chat is doing something: its own turn, a child it delegated, or a background process it started.</summary>
    public bool Busy => TurnLive || SubagentsWorking || ProcessesRunning;

    /// <summary>A background process this chat started is still running; like a child, it outlives the turn.</summary>
    public bool ProcessesRunning
    {
        get { lock (_lock) return _processes.AnyRunning; }
    }

    /// <summary>Work that outlives the turn: a child or a background process. The chats panel reads it as working.</summary>
    public bool OffTurnWorking => SubagentsWorking || ProcessesRunning;

    // A child the parent stream reports. A new one belongs to the delegate_task call running now (spawn events follow
    // its tool.start); the call's bubble is touched so its card paints the change.
    private bool ApplySubagentLocked(string type, JsonObject? payload)
    {
        var running = LatestDelegateLocked();
        if (_subagents.Apply(type, payload, running?.Tool.ToolId) is not { } row) return false;
        if (row.ToolId is { } toolId && FindToolLocked(toolId) is var (owner, tool)) owner.Touch(tool);
        return true;
    }

    private (ChatMessage Owner, ToolPart Tool)? LatestDelegateLocked()
    {
        for (var i = _messages.Count - 1; i >= 0; i--)
        {
            if (_messages[i].Role != ChatRole.Assistant) continue;
            if (_messages[i].Parts.OfType<ToolPart>().LastOrDefault(t => t.Name == DelegateCard.ToolName) is { } tool) return (_messages[i], tool);
        }
        return null;
    }

    private (ChatMessage Owner, ToolPart Tool)? FindToolLocked(string toolId)
    {
        for (var i = _messages.Count - 1; i >= 0; i--)
            if (_messages[i].Parts.OfType<ToolPart>().FirstOrDefault(t => t.ToolId == toolId) is { } tool) return (_messages[i], tool);
        return null;
    }

    // Every delegate_task call in the transcript (a settled background task redraws its card).
    private IEnumerable<(ChatMessage Owner, ToolPart Tool)> DelegateToolsLocked() =>
        [.. _messages.SelectMany(m => m.Parts.OfType<ToolPart>().Where(t => t.Name == DelegateCard.ToolName).Select(t => (m, t)))];

    // The newest delegate_task call naming this goal: where a child first heard of in subagent.list belongs.
    private string? DelegateForGoalLocked(string goal)
    {
        for (var i = _messages.Count - 1; i >= 0; i--)
            if (_messages[i].Parts.OfType<ToolPart>().LastOrDefault(t => DelegateCard.GoalsOf(t).Contains(goal)) is { } tool) return tool.ToolId;
        return null;
    }

    /// <summary>Re-reads this chat's children from the gateway (<c>subagent.list</c>): after opening, so a reopened
    /// chat or a restarted window still shows children working in the background.</summary>
    public async Task RefreshSubagentsAsync()
    {
        if (RuntimeId is not { } id) return;
        JsonNode? answer;
        try
        {
            answer = await _rpc.RequestAsync("subagent.list", Scoped(new JsonObject { ["session_id"] = id }), TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException)
        {
            return;
        }
        var changed = false;
        lock (_lock)
        {
            var live = _subagents.Reconcile(answer?["subagents"] as JsonArray, DelegateForGoalLocked);
            var settled = _subagents.Settle(answer?["outcomes"] as JsonArray, answer?["delegations"] as JsonArray);
            if (!live && !settled) return;
            changed = true;
            if (settled) foreach (var (owner, tool) in DelegateToolsLocked()) owner.Touch(tool);
            foreach (var toolId in _subagents.All.Select(s => s.ToolId).OfType<string>().Distinct())
                if (FindToolLocked(toolId) is var (owner, tool)) owner.Touch(tool);
        }
        if (changed) Changed?.Invoke(true);
    }

    /// <summary>The end of one child's live transcript, or null when the gateway can't give it.</summary>
    public async Task<SubagentTail?> SubagentTailAsync(string subagentId)
    {
        if (RuntimeId is not { } id) return null;
        try
        {
            var answer = await _rpc.RequestAsync("subagent.tail", Scoped(new JsonObject { ["session_id"] = id, ["subagent_id"] = subagentId }),
                TimeSpan.FromSeconds(10)).ConfigureAwait(false) as JsonObject;
            return new SubagentTail(answer?["available"]?.GetValueKind() == JsonValueKind.True, Str(answer, "text") ?? "",
                answer?["truncated"]?.GetValueKind() == JsonValueKind.True);
        }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException)
        {
            return null;
        }
    }

    /// <summary>Sends instructions to one running child (<c>subagent.steer</c>, keyed by this parent session); the line
    /// the panel shows after.</summary>
    public async Task<string> SteerSubagentAsync(string subagentId, string text)
    {
        if (RuntimeId is not { } id || text.Trim().Length == 0) return "Nothing to send.";
        try
        {
            var answer = await _rpc.RequestAsync("subagent.steer", Scoped(new JsonObject
            {
                ["session_id"] = id, ["subagent_id"] = subagentId, ["text"] = text.Trim(),
            })).ConfigureAwait(false);
            // Queued is not delivered: the child takes it at its next checkpoint, if it reaches one.
            return Str(answer as JsonObject, "status") == "queued" ? "Queued for the next checkpoint" : "The subagent did not accept the request";
        }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException)
        {
            return e.Message;
        }
    }

    /// <summary>Stops one child (<c>subagent.interrupt</c>); the parent turn and the other children carry on.</summary>
    public async Task<string> StopSubagentAsync(string subagentId)
    {
        if (RuntimeId is not { } id) return "Not connected to this chat.";
        try
        {
            var answer = await _rpc.RequestAsync("subagent.interrupt", Scoped(new JsonObject
            {
                ["session_id"] = id, ["subagent_id"] = subagentId,
            })).ConfigureAwait(false);
            return answer?["found"]?.GetValueKind() == JsonValueKind.True ? "Stop requested" : "The subagent did not accept the request";
        }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException)
        {
            return e.Message;
        }
    }

    /// <summary>Stops the running turn. The stream's <c>message.complete {status: interrupted}</c> settles the bubble.</summary>
    public async Task InterruptAsync()
    {
        if (RuntimeId is null) return;
        try
        {
            await _rpc.RequestAsync("session.interrupt", Scoped(new JsonObject
            {
                ["session_id"] = RuntimeId, ["execution_generation"] = ExecutionGeneration,
            })).ConfigureAwait(false);
        }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException)
        {
            // Every caller fires and forgets, and edit/retry/"/stop" call it first: a drop must not escape.
            Set(() => Error = $"Couldn't stop: {e.Message}");
        }
    }

    /// <summary>The reference client's toast when the turn to rewind is gone (compressed or already cut).</summary>
    public const string NoLongerInHistory = "This turn is no longer in server history (it may have been compressed away).";

    /// <summary>A sent message not yet stored can't be addressed; the reference client's wording.</summary>
    public const string NotSavedYet = "This message is not saved yet; wait for it to settle, then edit it again";

    /// <summary>How long a rewind keeps trying past a busy refusal (the turn still winding down), and how often.</summary>
    public static readonly TimeSpan RewindPatience = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan RewindRetry = TimeSpan.FromMilliseconds(150);

    /// <summary>Whether this user bubble can be edited or rerun: a message the person sent and the gateway took.</summary>
    public bool CanRewind(ChatMessage message)
    {
        lock (_lock)
            return message is { Role: ChatRole.User, Command: null, Notice: null, Unconfirmed: false, Error: null } && _messages.Contains(message)
                && (RuntimeId ?? StoredId) is not null;
    }

    /// <summary>The user turn a reply answers (the nearest user bubble above it), or null.</summary>
    public ChatMessage? PromptOf(ChatMessage reply)
    {
        lock (_lock)
        {
            for (var i = _messages.IndexOf(reply) - 1; i >= 0; i--)
                if (_messages[i] is { Role: ChatRole.User, Command: null, Notice: null } user) return user;
            return null;
        }
    }

    /// <summary>Whether a later user turn would be cut too (the reference client asks before such a deep cut).</summary>
    public bool HasLaterPrompts(ChatMessage prompt)
    {
        lock (_lock)
        {
            var index = _messages.IndexOf(prompt);
            return index >= 0 && _messages.Skip(index + 1).Any(m => m is { Role: ChatRole.User, Command: null, Notice: null });
        }
    }

    /// <summary>
    /// Edits an earlier message and runs the chat again from it (the reference client's edit, restore and refresh):
    /// the turn and everything after it are rewound in place on the gateway (<c>session.mutate rewind</c>; nothing is
    /// deleted, no new chat), then the new text is sent with the files the turn carried. A running turn is stopped
    /// first. Returns null when it went through, else what to tell the person.
    /// </summary>
    public async Task<string?> RewindAsync(ChatMessage prompt, string text, string failure = "Edit failed")
    {
        text = text.Trim();
        if (!CanRewind(prompt)) return failure;
        if (text.Length == 0 && prompt.Attachments.Count == 0) return failure;
        var rowId = prompt.RowId ?? await FindRowIdAsync(prompt).ConfigureAwait(false);
        if (rowId is null) return NotSavedYet;
        if (TurnLive) await InterruptAsync().ConfigureAwait(false);
        var deadline = DateTimeOffset.UtcNow + RewindPatience;
        var fenceRetried = false;
        while (true)
        {
            long revision, generation;
            lock (_lock) (revision, generation) = (Revision, ExecutionGeneration);
            try
            {
                var result = await _rpc.RequestAsync("session.mutate", Scoped(new JsonObject
                {
                    ["session_id"] = RuntimeId ?? StoredId, ["request_id"] = Guid.NewGuid().ToString(), ["operation"] = "rewind",
                    ["expected_revision"] = revision, ["expected_generation"] = generation,
                    ["payload"] = new JsonObject { ["target_message_id"] = rowId },
                })).ConfigureAwait(false) as JsonObject;
                Set(() =>
                {
                    if (Long(result?["revision"]) is { } rev && rev > Revision) Revision = rev;
                    if (Long(result?["execution_generation"]) is { } gen && gen > ExecutionGeneration) ExecutionGeneration = gen;
                    var index = _messages.IndexOf(prompt);
                    if (index >= 0) _reducer.Truncate(index);
                    _activity.Clear();
                });
                break;
            }
            catch (GatewayRpcException e) when (Reason(e) is "session_busy" or "unknown_execution" && DateTimeOffset.UtcNow < deadline)
            {
                // The stop is still landing: ask again, then try once more shortly.
                if (TurnLive) await InterruptAsync().ConfigureAwait(false);
                await Task.Delay(RewindRetry).ConfigureAwait(false);
            }
            catch (GatewayRpcException e) when (Reason(e) is "revision_conflict" or "stale_generation" && !fenceRetried)
            {
                // Another window moved the chat on: take the fences the refusal names and try once with them.
                fenceRetried = true;
                Set(() =>
                {
                    if (Long(e.ErrorData?["revision"]) is { } rev && rev > Revision) Revision = rev;
                    if (Long(e.ErrorData?["execution_generation"]) is { } gen && gen > ExecutionGeneration) ExecutionGeneration = gen;
                });
            }
            catch (GatewayRpcException e)
            {
                // The owner names a gone target in data.detail, not the message (which is just the reason).
                var detail = (e.ErrorData?["detail"] as JsonValue)?.ToString() ?? "";
                return detail.StartsWith("compacted:", StringComparison.Ordinal) || detail.Contains("no longer in session history", StringComparison.Ordinal)
                    ? NoLongerInHistory
                    : Reason(e) == "session_busy" ? $"{failure}: Hermes is still replying." : $"{failure}: {(detail.Length > 0 ? detail : Reason(e))}";
            }
            catch (Exception e) when (e is GatewayDisconnectedException or GatewayConnectException)
            {
                return $"{failure}: {e.Message}";
            }
        }
        // The cut is committed; a submit that now fails shows on its own bubble, and the view already matches the gateway.
        await SubmitAsync(text, [], prompt.Attachments).ConfigureAwait(false);
        return null;
    }

    /// <summary>Runs a reply again: its prompt, unchanged, from that point (the reference client's Refresh).</summary>
    public Task<string?> RetryAsync(ChatMessage reply) =>
        PromptOf(reply) is { } prompt ? RewindAsync(prompt, prompt.PlainText, "Regenerate failed") : Task.FromResult<string?>("Regenerate failed");

    private static string? Reason(GatewayRpcException e) => (e.ErrorData?["reason"] as JsonValue)?.ToString() ?? e.Reason;

    /// <summary>The reference client's warning when a branch is asked for while a turn runs.</summary>
    public const string BranchStopCurrent = "Stop the current turn before branching this chat.";

    /// <summary>A reply not yet stored can't be branched from; the reference client's wording.</summary>
    public const string BranchNotSavedYet = "This message is not saved yet; wait for it to settle, then branch from it again";

    /// <summary>Whether a finished reply offers "Branch in new chat": an answer the gateway stored in this chat.</summary>
    public bool CanBranch(ChatMessage reply)
    {
        lock (_lock)
            return reply is { Role: ChatRole.Assistant, Pending: false, Command: null, Notice: null } && _messages.Contains(reply)
                && (RuntimeId ?? StoredId) is not null;
    }

    /// <summary>
    /// Starts a new chat holding this chat up to and including <paramref name="reply"/> (the reference client's "Branch in
    /// new chat"): <c>session.mutate {operation:"branch", payload:{through_message_id}}</c> on this chat, the reply's last
    /// stored row as the boundary (the owner pulls in the tool rows that answer it). This chat is left as it is.
    /// Returns the new chat's id, or what to tell the person.
    /// </summary>
    public async Task<(string? Child, string? Problem)> BranchAsync(ChatMessage reply)
    {
        var (child, problem, _) = await BranchCoreAsync(reply).ConfigureAwait(false);
        return (child, problem);
    }

    // The branch, with the gateway's refusal reason when it refused (Continue privately reads it).
    private async Task<(string? Child, string? Problem, string? Reason)> BranchCoreAsync(ChatMessage reply)
    {
        const string failure = "Branch failed";
        if (!CanBranch(reply)) return (null, failure, null);
        if (TurnLive) return (null, BranchStopCurrent, null);
        var rowId = reply.RowId ?? await FindRowIdAsync(reply).ConfigureAwait(false);
        if (rowId is null) return (null, BranchNotSavedYet, null);
        var fenceRetried = false;
        while (true)
        {
            long revision, generation;
            lock (_lock) (revision, generation) = (Revision, ExecutionGeneration);
            try
            {
                var result = await _rpc.RequestAsync("session.mutate", Scoped(new JsonObject
                {
                    ["session_id"] = RuntimeId ?? StoredId, ["request_id"] = Guid.NewGuid().ToString(), ["operation"] = "branch",
                    ["expected_revision"] = revision, ["expected_generation"] = generation,
                    ["payload"] = new JsonObject { ["through_message_id"] = rowId },
                }), TimeSpan.FromMinutes(1)).ConfigureAwait(false) as JsonObject;
                return Str(result, "branched_session_id") is { Length: > 0 } child ? (child, null, null) : (null, failure, null);
            }
            catch (GatewayRpcException e) when (Reason(e) is "revision_conflict" or "stale_generation" && !fenceRetried)
            {
                fenceRetried = true;
                Set(() =>
                {
                    if (Long(e.ErrorData?["revision"]) is { } rev && rev > Revision) Revision = rev;
                    if (Long(e.ErrorData?["execution_generation"]) is { } gen && gen > ExecutionGeneration) ExecutionGeneration = gen;
                });
            }
            catch (GatewayRpcException e)
            {
                var detail = (e.ErrorData?["detail"] as JsonValue)?.ToString() ?? "";
                return (null, Reason(e) == "session_busy" ? BranchStopCurrent : $"{failure}: {(detail.Length > 0 ? detail : Reason(e))}", Reason(e));
            }
            catch (Exception e) when (e is GatewayDisconnectedException or GatewayConnectException)
            {
                return (null, $"{failure}: {e.Message}", null);
            }
        }
    }

    // A bubble sent or answered in this window has no row id until the transcript is read again: find its stored row by
    // its place among the newest bubbles of its kind, checked against its text.
    private async Task<long?> FindRowIdAsync(ChatMessage prompt)
    {
        int fromEnd;
        var role = prompt.Role;
        lock (_lock)
        {
            var index = _messages.IndexOf(prompt);
            if (index < 0 || StoredId is null) return null;
            fromEnd = _messages.Skip(index + 1).Count(m => m.Role == role && m is { Command: null, Notice: null });
        }
        try
        {
            var (rows, _) = await ReadPageAsync(null).ConfigureAwait(false);
            var stored = TranscriptBuilder.Build(rows).Where(m => m.Role == role).ToList();
            var text = prompt.PlainText.Trim();
            var byPlace = stored.Count > fromEnd ? stored[^(fromEnd + 1)] : null;
            var found = byPlace?.PlainText.Trim() == text ? byPlace : stored.LastOrDefault(m => m.PlainText.Trim() == text);
            if (found?.RowId is { } id) lock (_lock) prompt.RowId = id;
            return found?.RowId;
        }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException)
        {
            return null;
        }
    }

    /// <summary>The tab closed: drop this subscription, leaving the session alive on the gateway (no end reason).</summary>
    public async Task DetachAsync()
    {
        StopProcessTimers();
        string? runtime, subscription;
        lock (_lock) (runtime, subscription) = (RuntimeId, SubscriptionId);
        if (runtime is null || subscription is null) return;
        await DropSubscriptionAsync(_rpc, runtime, subscription).ConfigureAwait(false);
    }

    /// <summary>Self-check seam: applies events as if the gateway had streamed them, to a chat that has no session to stream
    /// (the gateway won't produce a bridged tool call on demand). Never used by the app itself.</summary>
    public void ApplySynthetic(IEnumerable<GatewayEvent> events)
    {
        var change = TurnChange.None;
        lock (_lock)
            foreach (var e in events)
                if (ApplyLocked(e) is var c && c > change) change = c;
        if (change != TurnChange.None) Changed?.Invoke(change == TurnChange.Structure);
        FlushAttention();
    }

    /// <summary>An event for this session (routed by id). Events from before the snapshot wait for it.</summary>
    public void HandleEvent(GatewayEvent e)
    {
        TurnChange change;
        lock (_lock)
        {
            if (!_attached)
            {
                if (_early.Count < 4096) _early.Add(e);
                return;
            }
            change = ApplyLocked(e);
        }
        FlushPreviewEvents();
        FlushAttention();
        if (change != TurnChange.None) Changed?.Invoke(change == TurnChange.Structure);
    }

    private TurnChange ApplyLocked(GatewayEvent e)
    {
        if (e.Seq is { } seq)
        {
            if (seq <= _lastSeq) return TurnChange.None; // already in the snapshot, or a replay of a frame we applied
            _lastSeq = seq;
        }
        if (e.ExecutionGeneration is { } generation && generation > ExecutionGeneration) ExecutionGeneration = generation;
        if (e.Type == "session.info" && e.Payload?["execution_generation"] is { } g && Long(g) is { } gen && gen > ExecutionGeneration)
            ExecutionGeneration = gen;
        var routeMoved = e.Type == "session.info" && AdoptRouteLocked(e.Payload as JsonObject);
        if (Mercury.Core.Preview.PreviewGatewayEvents.IsPreviewEvent(e.Type)) _previewEvents.Add(e);
        if (e.Type == "session.updated" && Long(e.Payload?["revision"]) is { } rev && rev > Revision) Revision = rev;
        if (e.Type == "message.start" && Str(e.Payload as JsonObject, "display_kind") is var shown)
            _quietTurn = GatewayNotice.IsNotice(shown) || shown == GatewayNotice.Hidden;
        var wasLive = _reducer.TurnLive;
        var change = _reducer.Apply(e);
        if (e.Type == "message.complete" && wasLive && !_reducer.TurnLive) NoteTurnEndLocked(e.Payload as JsonObject);
        if (MayAffectProcessesLocked(e)) _ = Task.Run(RefreshProcessesAsync);
        StartInboundMergeLocked(e);
        if (e.Type.StartsWith("subagent.", StringComparison.Ordinal) && ApplySubagentLocked(e.Type, e.Payload as JsonObject)) change = TurnChange.Structure;
        if (routeMoved && change == TurnChange.None) change = TurnChange.Text;
        if (e.Type == "message.complete" && !_reducer.TurnLive)
        {
            _ = Task.Run(RefreshBusyModeAsync);
            _ = Task.Run(RefreshContextEstimateAsync);
        }
        // A turn invalidates the idle estimate: its streamed usage carries the gauge, and the next one is measured after it.
        if (_reducer.TurnLive) _estimate = null;
        var activityMoved = _activity.Apply(e.Type, e.Payload as JsonObject);
        if (ApplyPromptEventLocked(e)) change = TurnChange.Structure;
        var meter = _meter.Apply(e.Type, e.Payload as JsonObject);
        // A compaction outside a turn (a manual /compress, another window's) shrank the transcript: measure again.
        if (meter.Compressions != _meter.Compressions && !_reducer.TurnLive) _ = Task.Run(RefreshContextEstimateAsync);
        if (meter != _meter) { _meter = meter; if (change == TurnChange.None) change = TurnChange.Text; }
        if (e.Type == "session.info" && e.Payload?["pending"] is JsonArray pending && ApplyPendingLocked(pending)) change = TurnChange.Structure;
        if (!_reducer.TurnLive && _activity.Current is not null) { _activity.Clear(); activityMoved = true; }
        return change == TurnChange.None && activityMoved ? TurnChange.Text : change;
    }

    // The route fields of a session.info (or a snapshot's info); fields the frame leaves out keep their value.
    private bool AdoptRouteLocked(JsonObject? info)
    {
        if (info is null) return false;
        var before = (Model, Provider, Effort, EffortWire);
        // The chat's own report always wins over the listing's last-known model.
        if (Str(info, "model") is not null) _modelFromListing = false;
        Model = Str(info, "model") ?? Model;
        // A local chat's info names its source (desktop, gui …); a platform lane's may name its platform.
        _infoSource = Str(info, "source") ?? _infoSource;
        Provider = Str(info, "provider") ?? Provider;
        Cwd = Str(info, "cwd") ?? Cwd;
        Effort = Str(info, "reasoning_effort") ?? Effort;
        if (Long(info["revision"]) is { } revision && revision > Revision) Revision = revision;
        if (info.ContainsKey("reasoning_effort_wire") || info.ContainsKey("reasoning_effort")) EffortWire = Str(info, "reasoning_effort_wire");
        return before != (Model, Provider, Effort, EffortWire);
    }

    /// <summary>What this chat can switch to. Asked each time the picker opens: providers sign in and out.</summary>
    public async Task<ModelCatalog?> LoadModelsAsync()
    {
        var scope = new JsonObject();
        if (RuntimeId is { } id) scope["session_id"] = id;
        try { return ModelCatalog.Parse(await _rpc.RequestAsync("model.options", Scoped(scope), TimeSpan.FromSeconds(20)).ConfigureAwait(false) as JsonObject); }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException)
        {
            Set(() => Error = $"Couldn't list models: {e.Message}");
            return null;
        }
    }

    /// <summary>Switches this chat to <paramref name="model"/> (the CLI's <c>/model</c>, session scope). A chat not
    /// created yet keeps the pick and applies it when its first message creates it.</summary>
    public Task SwitchModelAsync(ModelChoice model)
    {
        var before = (Model, Provider);
        Set(() => { Model = model.Id; Provider = model.Provider; _modelFromListing = false; });
        if (RuntimeId is null) { _pendingModel = model; return Task.CompletedTask; }
        var payload = new JsonObject { ["model"] = model.Id, ["provider"] = model.Provider };
        // A new pick replaces any switch still waiting for an answer.
        Set(() => ModelConfirm = null);
        _confirm = null;
        return MutateAsync("model", payload, "switch model", () => (Model, Provider) = before, model);
    }

    /// <summary>A switch the gateway wants confirmed first (cost, data policy, large context); the composer asks
    /// with Cancel / Switch. Null when nothing is waiting.</summary>
    public ModelConfirmation? ModelConfirm { get; private set; }

    /// <summary>Sends the waiting switch again with the gateway's token, so it goes through.</summary>
    public Task ConfirmModelSwitchAsync()
    {
        if (_confirm is not { } c) return Task.CompletedTask;
        var before = (Model, Provider);
        Set(() => { ModelConfirm = null; Model = c.Model.Id; Provider = c.Model.Provider; _modelFromListing = false; });
        _confirm = null;
        var payload = new JsonObject { ["model"] = c.Model.Id, ["provider"] = c.Model.Provider, ["confirm"] = c.Token };
        return MutateAsync("model", payload, "switch model", () => (Model, Provider) = before, c.Model);
    }

    /// <summary>Drops the waiting switch; the chat keeps its current model.</summary>
    public void CancelModelSwitch()
    {
        _confirm = null;
        Set(() => ModelConfirm = null);
    }

    private (ModelChoice Model, string Token)? _confirm;

    // The owner's policy mutation for this chat, fenced on the revision and generation the pick was made against.
    // A pick during a running turn is held for the next one; the session.info that follows repaints the route.
    private async Task MutateAsync(string operation, JsonObject payload, string verb, Action restore, ModelChoice? model = null)
    {
        long revision, generation;
        lock (_lock) (revision, generation) = (Revision, ExecutionGeneration);
        try
        {
            // A sibling profile's chat needs its selector here too: without it the owner looks in the default profile.
            var result = await _rpc.RequestAsync("session.mutate", Scoped(new JsonObject
            {
                ["session_id"] = RuntimeId, ["request_id"] = Guid.NewGuid().ToString(), ["operation"] = operation,
                ["expected_revision"] = revision, ["expected_generation"] = generation, ["payload"] = payload,
            })).ConfigureAwait(false) as JsonObject;
            Set(() =>
            {
                // A committed policy change moves both fences; the next pick must name the new ones.
                if (Long(result?["revision"]) is { } rev && rev > Revision) Revision = rev;
                if (Long(result?["execution_generation"]) is { } gen && gen > ExecutionGeneration) ExecutionGeneration = gen;
                if (Str(result, "status") == "confirmation_required" && model is not null && Str(result, "confirm") is { } token)
                {
                    restore();
                    _confirm = (model, token);
                    ModelConfirm = ModelConfirmation.From(model, result!);
                }
            });
        }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException)
        {
            Set(() => { restore(); Error = $"Couldn't {verb}: {e.Message}"; });
        }
    }

    /// <summary>Sets this chat's effort level (the CLI's <c>/reasoning</c>, session scope).</summary>
    public Task SetEffortAsync(string effort)
    {
        var before = (Effort, EffortWire);
        Set(() => { Effort = effort; EffortWire = null; });
        if (RuntimeId is null) { _pendingEffort = effort; return Task.CompletedTask; }
        // config.set rather than session.mutate: the owner turns it into the fenced mutation itself, and it also
        // clears a typed /reasoning override that would otherwise shadow the pick.
        return RouteCommandAsync("config.set", new JsonObject { ["key"] = "reasoning", ["value"] = effort, ["scope"] = "session" },
            "change effort", () => (Effort, EffortWire) = before);
    }

    private ModelChoice? _pendingModel;
    private string? _pendingEffort;

    // The pick shows at once; a refusal puts the old pick back with the gateway's reason.
    private async Task RouteCommandAsync(string method, JsonObject args, string verb, Action restore)
    {
        args["session_id"] = RuntimeId;
        try { await _rpc.RequestAsync(method, Scoped(args)).ConfigureAwait(false); }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException)
        {
            Set(() => { restore(); Error = $"Couldn't {verb}: {e.Message}"; });
        }
    }

    // A chat created by its first message takes the model and effort picked before it existed.
    private async Task ApplyPendingRouteAsync()
    {
        if (Interlocked.Exchange(ref _pendingModel, null) is { } model) await SwitchModelAsync(model).ConfigureAwait(false);
        if (Interlocked.Exchange(ref _pendingEffort, null) is { } effort) await SetEffortAsync(effort).ConfigureAwait(false);
    }

    /// <summary>Your own messages in this chat, oldest first, for Up-arrow recall in the composer: loaded rows and
    /// this session's sends, blanks dropped, a message repeated back-to-back kept once.</summary>
    public IReadOnlyList<string> PromptHistory()
    {
        lock (_lock)
        {
            var history = new List<string>();
            // Commands typed in this session are recalled too, in the order they were run.
            foreach (var text in _messages.Select(m => m switch
                     {
                         { Command: { } command } => command,
                         { Role: ChatRole.User, Error: null } => m.PlainText.Trim(),
                         _ => "",
                     }))
                if (text.Length > 0 && (history.Count == 0 || history[^1] != text)) history.Add(text);
            return history;
        }
    }

    /// <summary>The owner's prompt history on this chat's machine, shared with the CLI and TUI; null leaves recall per-chat.</summary>
    public SharedPromptHistory? SharedHistory { get; init; }

    /// <summary>What Up-arrow recall reaches once this chat's own messages run out: the owner's shared prompt history
    /// (<c>prompt.history.list</c>), without what <see cref="PromptHistory"/> already holds, oldest first. Empty when the
    /// gateway predates it or this login isn't the machine's owner.</summary>
    public async Task<IReadOnlyList<string>> SharedPromptHistoryAsync()
    {
        if (SharedHistory is not { } shared) return [];
        var entries = await shared.EntriesAsync(_rpc, Profile, IsDefaultProfile).ConfigureAwait(false);
        return SharedPromptHistory.Older(entries, PromptHistory());
    }

    /// <summary>What was typed into the composer and sent (a message or a command, as the CLI keeps both) joins the owner's
    /// shared history (<c>prompt.history.add</c>), so the CLI, the TUI and other chats recall it. Nothing is added while the
    /// machine is reconnecting (the text stays in the box) or from a self-check's hidden chat.</summary>
    public Task RememberTypedAsync(string typed) =>
        SharedHistory is { } shared && ConnectionNote is null && !Hidden && typed.Trim().Length > 0
            ? shared.RememberAsync(_rpc, Profile, IsDefaultProfile, typed)
            : Task.CompletedTask;

    /// <summary>Completions for a partly typed command ("/co" → compress, compact, context …), for the composer's menu.</summary>
    public async Task<IReadOnlyList<SlashCompletion>> CompleteCommandAsync(string text)
    {
        var p = new JsonObject { ["text"] = text };
        if (RuntimeId is { } id) p["session_id"] = id;
        try { return SlashCommands.ParseCompletions(await _rpc.RequestAsync("complete.slash", Scoped(p), TimeSpan.FromSeconds(5)).ConfigureAwait(false)); }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException) { return []; }
    }

    /// <summary>
    /// The composer's <c>@</c> menu for what follows the <c>@</c> (the reference client's <c>use-at-completions</c>): the
    /// gateway's <c>complete.path</c> listing, rooted by the owner in this chat's own folder. A chat with no session yet,
    /// or a listing that fails or comes back empty, offers the starters (<c>@file:</c>, <c>@folder:</c>, …).
    /// </summary>
    public async Task<IReadOnlyList<AtCompletion>> CompletePathAsync(string query)
    {
        if (RuntimeId is not { } id) return ComposerRefs.StarterRows(query);
        try
        {
            var answer = await _rpc.RequestAsync("complete.path", Scoped(new JsonObject
            {
                ["session_id"] = id, ["word"] = ComposerRefs.Word(query),
            }), TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            return ComposerRefs.Rows(query, answer);
        }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException)
        {
            return ComposerRefs.StarterRows(query);
        }
    }

    /// <summary>
    /// Runs what was typed when it is a slash command (else sends it as a message). The answer lands as a local note
    /// under the command; a command that is the window's to act on (new chat, model picker) comes back as an outcome.
    /// </summary>
    public async Task<CommandOutcome> RunCommandAsync(string typed)
    {
        if (SlashCommands.Parse(typed) is not var (name, arg))
        {
            await SendAsync(SlashCommands.Unescape(typed)).ConfigureAwait(false);
            return CommandOutcome.Done;
        }
        // The reference client refuses a command with files waiting rather than drop them or send them unasked.
        if (DraftAttachments.Count > 0)
        {
            Set(() => Error = $"/{name} can't take attachments. Remove them first, or send them as a message.");
            return CommandOutcome.Done;
        }
        switch (name)
        {
            case "new" or "reset" or "clear":
                return CommandOutcome.NewChat;
            case "model" when arg.Length == 0:
                return CommandOutcome.OpenModelPicker;
            case "stop":
                await InterruptAsync().ConfigureAwait(false);
                return CommandOutcome.Stop;
        }
        var note = AddNote(typed.Trim());
        if (RuntimeId is null)
        {
            FinishNote(note, "This chat has no session yet: send a message first, then run commands in it.", failed: true);
            return CommandOutcome.Done;
        }
        try
        {
            switch (name)
            {
                case "compress" or "compact":
                    var result = await MutationAsync("compress", arg.Length > 0 ? new JsonObject { ["focus"] = arg } : []).ConfigureAwait(false);
                    var changed = Str(result, "status") is not ("preview" or "noop");
                    // The stored history was rewritten: the transcript is read again so it shows what the model now sees.
                    if (changed) await ReloadTranscriptAsync().ConfigureAwait(false);
                    FinishNote(note, SlashCommands.CompressReport(result));
                    break;
                case "title" when arg.Length > 0:
                    await _rpc.RequestAsync("session.title", Scoped(new JsonObject { ["session_id"] = RuntimeId, ["title"] = arg })).ConfigureAwait(false);
                    FinishNote(note, $"Title set to “{arg}”.");
                    break;
                case "model":
                    var catalog = await LoadModelsAsync().ConfigureAwait(false);
                    var matches = catalog?.Filter(arg).SelectMany(p => p.Models).ToList() ?? [];
                    // An exact id wins over the first fuzzy match ("/model claude-sonnet-5-5" vs "/model sonnet").
                    if ((matches.FirstOrDefault(m => m.Id.Equals(arg, StringComparison.OrdinalIgnoreCase)) ?? matches.FirstOrDefault()) is not { } model)
                    {
                        FinishNote(note, $"No model matches “{arg}”.", failed: true);
                        break;
                    }
                    await SwitchModelAsync(model).ConfigureAwait(false);
                    if (ModelConfirm is not null) FinishNote(note, $"Switching to {model.Label} needs your confirmation above the message box.");
                    else FinishNote(note, Error is { } err && Model != model.Id ? err : $"Switched to {model.Label}.", failed: Model != model.Id);
                    break;
                default:
                    var answer = await _rpc.RequestAsync("slash.exec", Scoped(new JsonObject
                    {
                        ["session_id"] = RuntimeId, ["command"] = typed.Trim()[1..],
                    })).ConfigureAwait(false) as JsonObject;
                    if (Str(answer, "type") == "send" && Str(answer, "message") is { } message)
                    {
                        // A command that becomes a prompt (/plan, a skill): its notice, then the prompt itself.
                        FinishNote(note, Str(answer, "notice") ?? $"Sending `{Str(answer, "display") ?? typed.Trim()}`…");
                        await SendAsync(message).ConfigureAwait(false);
                    }
                    else FinishNote(note, Str(answer, "output") ?? "Done.");
                    break;
            }
        }
        catch (GatewayRpcException e) when (e.Reason == "unsupported_command")
        {
            var hint = Str(e.ErrorData as JsonObject, "detail");
            FinishNote(note, $"`/{name}` isn't available here." + (hint is null ? "" : $" {hint}"), failed: true);
        }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException)
        {
            FinishNote(note, $"Couldn't run `/{name}`: {e.Message}", failed: true);
        }
        return CommandOutcome.Done;
    }

    private ChatMessage AddNote(string command)
    {
        var note = new ChatMessage { Id = $"note-{Guid.NewGuid():N}", Role = ChatRole.System, Command = command, Pending = true, Timestamp = DateTimeOffset.Now };
        Set(() => _messages.Add(note));
        return note;
    }

    private void FinishNote(ChatMessage note, string text, bool failed = false) => Set(() =>
    {
        note.Parts.Clear();
        note.Parts.Add(new TextPart { Text = text });
        note.Pending = false;
        if (failed) note.Error = "";
        note.Touch();
        // A reload may have replaced the list; the note stays the newest thing in it.
        if (!_messages.Contains(note)) _messages.Add(note);
    });

    // The owner's fenced mutation, returning its receipt; the fences it moves are adopted for the next one.
    private async Task<JsonObject?> MutationAsync(string operation, JsonObject payload)
    {
        long revision, generation;
        lock (_lock) (revision, generation) = (Revision, ExecutionGeneration);
        var result = await _rpc.RequestAsync("session.mutate", Scoped(new JsonObject
        {
            ["session_id"] = RuntimeId, ["request_id"] = Guid.NewGuid().ToString(), ["operation"] = operation,
            ["expected_revision"] = revision, ["expected_generation"] = generation, ["payload"] = payload,
        }), TimeSpan.FromMinutes(5)).ConfigureAwait(false) as JsonObject;
        lock (_lock)
        {
            if (Long(result?["revision"]) is { } rev && rev > Revision) Revision = rev;
            if (Long(result?["execution_generation"]) is { } gen && gen > ExecutionGeneration) ExecutionGeneration = gen;
        }
        return result;
    }

    // The gateway stores an inbound agent message as a user row but streams no event for it, so a turn this view did not
    // start reads the transcript once and merges the missing user rows in front of the turn's live bubble.
    private string? _inboundTurn;
    private ChatMessage? _inboundBubble;
    private bool _inboundFound, _inboundBackstopped, _inboundReading, _inboundAgain;

    private void StartInboundMergeLocked(GatewayEvent e)
    {
        if (e.Type == "message.start" && _reducer.UnpromptedStart)
        {
            var turn = Str(e.Payload as JsonObject, "turn_id");
            // A replayed start for the turn already merged must not read again.
            if (turn is not null && turn == _inboundTurn) return;
            _inboundTurn = turn;
            _inboundBubble = _messages.LastOrDefault(m => m is { Role: ChatRole.Assistant, Pending: true });
            _inboundFound = _inboundBackstopped = false;
            _ = Task.Run(MergeStoredUserRowsAsync);
        }
        else if (e.Type == "message.complete" && _inboundBubble is not null && !_inboundFound && !_inboundBackstopped)
        {
            // The start-time read failed or saw nothing yet: one more read once the turn has ended.
            _inboundBackstopped = true;
            _ = Task.Run(MergeStoredUserRowsAsync);
        }
    }

    private async Task MergeStoredUserRowsAsync()
    {
        lock (_lock)
        {
            // Overlapping reads collapse: the running one goes round again instead of a second one starting.
            if (_inboundReading) { _inboundAgain = true; return; }
            _inboundReading = true;
        }
        try
        {
            while (true)
            {
                lock (_lock) _inboundAgain = false;
                try
                {
                    var (rows, _) = await ReadPageAsync(null).ConfigureAwait(false);
                    int added;
                    lock (_lock)
                    {
                        added = MergeUserRowsLocked(TranscriptBuilder.Build(rows));
                        if (added > 0) _inboundFound = true;
                    }
                    // A read that adds nothing repaints nothing.
                    if (added > 0) Changed?.Invoke(true);
                }
                catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException)
                {
                    // The completion backstop reads again.
                }
                lock (_lock) if (!_inboundAgain) return;
            }
        }
        finally
        {
            lock (_lock) _inboundReading = false;
        }
    }

    // Stored user rows newer than anything shown and not already on screen go in before the turn's live bubble. A sent
    // prompt shown without a row id is matched by its text and takes the stored id.
    private int MergeUserRowsLocked(List<ChatMessage> stored)
    {
        var newest = _messages.Max(m => m.RowId) ?? long.MinValue;
        var missing = new List<ChatMessage>();
        foreach (var row in stored.Where(m => m is { Role: ChatRole.User, Notice: null }))
        {
            if (row.RowId <= newest) continue;
            var sent = _messages.FirstOrDefault(m => m is { Role: ChatRole.User, RowId: null, Command: null } && m.PlainText.Trim() == row.PlainText.Trim());
            if (sent is not null) { sent.RowId = row.RowId; continue; }
            missing.Add(row);
        }
        if (missing.Count == 0) return 0;
        TranscriptBuilder.MakeIdsUnique(missing, _messages);
        var at = _inboundBubble is null ? -1 : _messages.IndexOf(_inboundBubble);
        _messages.InsertRange(at < 0 ? _messages.Count : at, missing);
        AgentDelivery.Attach(_messages);
        return missing.Count;
    }

    // The newest page again, replacing what was loaded: after a compaction the old rows are no longer the history.
    private async Task ReloadTranscriptAsync()
    {
        var (rows, cursor) = await ReadPageAsync(null).ConfigureAwait(false);
        Set(() =>
        {
            var notes = _messages.Where(m => m.Command is not null).ToList();
            _messages.Clear();
            _messages.AddRange(TranscriptBuilder.Build(rows));
            TranscriptBuilder.MakeIdsUnique(notes, _messages);
            _messages.AddRange(notes);
            _olderCursor = cursor;
        });
    }

    /// <summary>What fills the context window now (<c>session.context_breakdown</c>); null without a session or on
    /// failure.</summary>
    public async Task<ContextBreakdown?> ContextBreakdownAsync()
    {
        if (RuntimeId is null) return null;
        try
        {
            var result = await _rpc.RequestAsync("session.context_breakdown", Scoped(new JsonObject { ["session_id"] = RuntimeId })).ConfigureAwait(false);
            return ContextBreakdown.Parse(result as JsonObject);
        }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException)
        {
            return null;
        }
    }

    /// <summary>Auto-compaction is running in this chat's turn (the activity line holds "Compacting…").</summary>
    public bool Compacting { get { lock (_lock) return _activity.Compacting; } }

    /// <summary>Sets the profile's approval mode (manual, smart, off). It is a profile setting: every chat of the
    /// profile follows, and the gateway re-sends <c>session.info</c> with the new mode.</summary>
    public async Task SetApprovalModeAsync(string mode)
    {
        if (RuntimeId is null) return;
        var before = Meter;
        Set(() => _meter = _meter with { ApprovalMode = mode });
        try
        {
            await _rpc.RequestAsync("config.set", Scoped(new JsonObject { ["session_id"] = RuntimeId, ["key"] = "approvals.mode", ["value"] = mode })).ConfigureAwait(false);
        }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException)
        {
            Set(() => { _meter = _meter with { ApprovalMode = before.ApprovalMode }; Error = $"Couldn't change approvals: {e.Message}"; });
        }
    }

    /// <summary>The window's answer to the agent's preview tools (<c>preview.act</c> / <c>preview.read</c> frames); unset, those frames are declined.</summary>
    public Mercury.Core.Preview.WindowBridge Bridge { get; } = new();

    private bool ClaimBridge(GatewayServerRequest request) => Bridge.Claim(request, _rpc);

    private void CancelBridge(string requestId) => Bridge.Cancel(requestId);

    /// <summary>A request frame the gateway sent this window for this session. True when it is a prompt this
    /// session shows (it will be answered through the frame); false leaves it for the caller to decline.</summary>
    public bool ClaimRequest(GatewayServerRequest request)
    {
        if (GatewayServerRequest.IsWindowBridge(request.Method)) return ClaimBridge(request);
        if (PendingPrompt.FromRequest(request) is not { } prompt) return false;
        lock (_lock)
        {
            // The same approval may already be here as an event; the frame is the copy the asker waits on.
            var copies = _prompts.RemoveAll(p => p.FrameId is null && (p.Answers(prompt.QueueId) || p.Answers(prompt.Id)));
            if (AddPromptLocked(prompt) && copies == 0) _needs.Add(SignalFor(prompt));
        }
        Changed?.Invoke(true);
        FlushAttention();
        return true;
    }

    /// <summary>Answers an approval with one of its <see cref="PendingPrompt.Choices"/>.</summary>
    public Task ApproveAsync(PendingPrompt prompt, string choice) =>
        SettleAsync(prompt, prompt.FrameId is { } frame
            ? () => _rpc.AnswerServerRequestAsync(frame, new JsonObject { ["choice"] = choice })
            : () => _rpc.RequestAsync("approval.respond", Scoped(new JsonObject
            {
                ["session_id"] = RuntimeId, ["execution_generation"] = PromptGeneration(prompt), ["prompt_id"] = prompt.Id, ["choice"] = choice,
            })));

    private readonly Dictionary<string, DateTimeOffset> _clarifyActivity = [];

    /// <summary>At most one report per this long: far below any clarify timeout, far above a keystroke (as the reference client).</summary>
    public static readonly TimeSpan ClarifyActivityEvery = TimeSpan.FromSeconds(5);

    /// <summary>Someone is filling in a question card (a pick, a keystroke): tells the gateway, so its wait starts again and the
    /// question isn't skipped under their hands (<c>clarify.activity</c>), and moves the card's deadline with it. An older gateway
    /// refuses the method; that is ignored and the wait stays as it was.</summary>
    public async Task ClarifyActivityAsync(PendingPrompt prompt)
    {
        if (prompt.Kind != PromptKind.Clarify) return;
        var now = DateTimeOffset.UtcNow;
        lock (_lock)
        {
            if (_clarifyActivity.TryGetValue(prompt.Id, out var last) && now - last < ClarifyActivityEvery) return;
            _clarifyActivity[prompt.Id] = now;
        }
        try
        {
            var answer = await _rpc.RequestAsync("clarify.activity", Scoped(new JsonObject { ["session_id"] = RuntimeId, ["request_id"] = prompt.Id })).ConfigureAwait(false);
            if (answer?["status"]?.ToString() != "ok" || prompt.TimeoutSeconds is not { } wait) return;
            lock (_lock)
            {
                var at = _prompts.FindIndex(p => p.Id == prompt.Id);
                if (at < 0) return;
                _prompts[at] = _prompts[at] with { Deadline = DateTimeOffset.Now.AddSeconds(wait) };
            }
            Changed?.Invoke(true);
        }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException or OperationCanceledException) { }
    }

    /// <summary>Answers a one-value prompt (sudo, secret, vault) through its frame; an empty value declines.</summary>
    public Task AnswerSecretAsync(PendingPrompt prompt, string value) =>
        prompt.FrameId is { } frame
            ? SettleAsync(prompt, () => _rpc.AnswerServerRequestAsync(frame, new JsonObject { ["value"] = value }))
            : Task.CompletedTask;

    /// <summary>Answers a clarify prompt: question id → answer (null or empty skips that question).</summary>
    public Task AnswerAsync(PendingPrompt prompt, IReadOnlyDictionary<string, string?> answers) =>
        SettleAsync(prompt, prompt.FrameId is { } frame
            ? () => _rpc.AnswerServerRequestAsync(frame, new JsonObject
            {
                ["answers"] = new JsonObject(prompt.Questions.Select(q => KeyValuePair.Create(q.Id,
                    (JsonNode?)(answers.TryGetValue(q.Id, out var a) && !string.IsNullOrWhiteSpace(a) ? JsonValue.Create(a) : null)))),
                ["outcome"] = "submitted",
            })
            : () => _rpc.RequestAsync("clarify.respond", Scoped(new JsonObject
            {
                ["session_id"] = RuntimeId, ["execution_generation"] = PromptGeneration(prompt), ["prompt_id"] = prompt.Id,
                // An empty answer is the gateway's documented skip.
                ["answer"] = answers.TryGetValue(prompt.Questions[0].Id, out var answer) ? answer ?? "" : "",
            })));

    private long PromptGeneration(PendingPrompt prompt) => prompt.ExecutionGeneration > 0 ? prompt.ExecutionGeneration : ExecutionGeneration;

    // The card goes at once (the answer is on its way); a refused answer puts it back with the reason.
    private async Task SettleAsync(PendingPrompt prompt, Func<Task> send)
    {
        Set(() => RemovePromptLocked(p => ReferenceEquals(p, prompt)));
        try { await send().ConfigureAwait(false); }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException)
        {
            Set(() => { AddPromptLocked(prompt); Error = $"Couldn't answer: {e.Message}"; });
        }
    }

    private bool ApplyPromptEventLocked(GatewayEvent e)
    {
        var p = e.Payload as JsonObject;
        switch (e.Type)
        {
            case "approval.request" or "clarify.request":
                if (PendingPrompt.FromEvent(p) is not { } prompt || !AddPromptLocked(prompt)) return false;
                _needs.Add(SignalFor(prompt));
                return true;
            case "approval.settled" or "clarify.settled":
                return Str(p, "prompt_id") is { } settled && RemovePromptLocked(x => x.Answers(settled));
            case "request.cancel":
                if (Str(p, "id") is { } cancelled) CancelBridge(cancelled);
                return Str(p, "id") is { } withdrawn && RemovePromptLocked(x => x.Answers(withdrawn));
            case "message.complete":
                // The turn ended: nothing it asked can still be waiting.
                return RemovePromptLocked(_ => true);
            default:
                return false;
        }
    }

    private bool AddPromptLocked(PendingPrompt prompt)
    {
        if (_prompts.Any(p => p.Answers(prompt.Id) || prompt.QueueId is { } q && p.Answers(q))) return false;
        _prompts.Add(prompt);
        _activity.AwaitingUser(prompt.Kind);
        return true;
    }

    private bool RemovePromptLocked(Predicate<PendingPrompt> match)
    {
        if (_prompts.RemoveAll(match) == 0) return false;
        if (_prompts.Count == 0) _activity.UserAnswered();
        else _activity.AwaitingUser(_prompts[0].Kind);
        return true;
    }

    /// <summary>What the working turn is doing right now; null when no turn is live.</summary>
    public TurnActivity? Activity { get { lock (_lock) return _activity.Current; } }

    /// <summary>When the live turn (or its send) began.</summary>
    public DateTimeOffset? ActivityStarted { get { lock (_lock) return _activity.Started; } }

    private void Set(Action change)
    {
        lock (_lock) change();
        Changed?.Invoke(true);
    }
}
