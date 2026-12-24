using Mercury.Core;
using Mercury.Core.Agents;
using Mercury.Core.Chat;
using Mercury.Core.Gateway;
using Mercury.Core.Groups;
using Mercury.Core.Peers;
using Mercury.Core.Sessions;
using Mercury.Core.Shell;
using Mercury.Core.Tabs;

namespace Mercury.App;

/// <summary>Where to go on a group's page: its settings section (<c>settings</c>, <c>general</c>, <c>members</c>, <c>connections</c>, <c>rules</c>, <c>options</c>, <c>board</c>), with the Add member dialog or the Link machines confirm open.</summary>
public sealed record GroupRequest(string Section, bool AddMember = false, bool Link = false);

/// <summary>The outcome of a send to all members: why nothing was sent, or what was.</summary>
public sealed record BroadcastResult(string? Refusal, BroadcastRecord? Record);

/// <summary>A group as the panel and the group view draw it.</summary>
public sealed record GroupState(GroupEntry Entry, IReadOnlyList<MemberView> Members, IReadOnlyList<TimelineItem> Timeline, bool Loading, string? Problem, DateTimeOffset? Newest, IReadOnlySet<string>? Read = null)
{
    public string Key => Entry.Key;
}

/// <summary>
/// Collaboration groups for the window: lists the groups of the group store (on the Hermes machines), matches each
/// member to its machine and agent, and builds the conversation between members from their Bot Chats. Only the members'
/// own Bot Chats are read, and only when one of them moved (its last-active time or tip changed), one coalesced read
/// after a short pause; nothing polls. Rules: <c>docs/collab-groups.md</c>.
/// </summary>
public sealed partial class GroupsService : IDisposable
{
    private static readonly TimeSpan ReloadPause = TimeSpan.FromMilliseconds(700);

    /// <summary>A busy bot's chat moves every few seconds: a group re-reads its members at most this often.</summary>
    private static readonly TimeSpan ReloadSpacing = TimeSpan.FromSeconds(8);

    /// <summary>How much of each member's Bot Chat is read: the newest pages of 80 rows (tool rows count), about 480 rows.</summary>
    private const int TranscriptPages = 6;
    private readonly GatewayPool _pool;
    private readonly ShellLayoutStore _layout;
    private readonly TabStore _tabs;
    private readonly ChatHub _hub;
    private readonly ChatWindows _windows;
    private readonly Lock _lock = new();
    private readonly Dictionary<string, string> _signatures = [];
    private readonly Dictionary<string, CancellationTokenSource> _pending = [];
    private readonly Dictionary<string, (IReadOnlyList<TimelineItem> Items, string? Problem, DateTimeOffset? Newest, IReadOnlySet<string> Read)> _loaded = [];
    private readonly HashSet<string> _loading = [];
    private readonly Dictionary<string, IReadOnlyList<IReadOnlyList<ChatMessage>?>> _transcripts = [];
    private readonly Dictionary<string, List<BroadcastRecord>> _broadcasts = [];
    private readonly Dictionary<Guid, string> _choices = [];
    private readonly Dictionary<string, DateTimeOffset> _lastRead = [];
    private IReadOnlyList<GroupState> _groups = [];
    private int _stopped;

    public GroupsService(GatewayPool pool, ShellLayoutStore layout, TabStore tabs, ChatHub hub, ChatWindows windows)
    {
        (_pool, _layout, _tabs, _hub, _windows) = (pool, layout, tabs, hub, windows);
        layout.Changed += OnLayout;
        pool.Changed += Rebuild;
        // A remote's chat changes already reach pool.Changed; only this device's don't.
        foreach (var host in pool.Hosts)
            if (host.IsLocal && host.Chats is { } chats) chats.Changed += Rebuild;
        InitStore();
        Rebuild();
    }

    public GroupWatch Watch { get; } = new();

    /// <summary>Raised on any thread when a group's members, status or conversation changed.</summary>
    public event Action? Changed;

    /// <summary>The store holds at least one group: the panel shows its section.</summary>
    public bool Any => Groups.Count > 0;

    public IReadOnlyList<GroupState> Groups { get { lock (_lock) return _groups; } }

    public GroupState? Find(string key) => Groups.FirstOrDefault(g => g.Key == key);

    /// <summary>This Mac's own names, for matching a member's machine: its host name and, on macOS, its computer name.</summary>
    public static IReadOnlyList<string> LocalNames { get; } = ReadLocalNames();

    private static string[] ReadLocalNames()
    {
        var names = new List<string> { Environment.MachineName };
        try { names.Add(System.Net.Dns.GetHostName()); } catch (System.Net.Sockets.SocketException) { }
        return [.. names.Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    private (bool Fold, int After) _chatter;

    private void OnLayout()
    {
        // The two Conversation settings change what every thread shows: redraw the open group views and the panel's dots.
        var chatter = (_layout.Layout.Collab.FoldAcks, _layout.Layout.Collab.LoopAfterCount);
        if (chatter != _chatter) { _chatter = chatter; Changed?.Invoke(); }
    }

    private IReadOnlyList<HostFacts> Hosts() =>
    [
        .. _pool.Hosts.Select(h =>
        {
            var catalog = h.Chats?.Catalog;
            var connected = catalog is not null && h.Service?.State == GatewayState.Connected;
            IReadOnlyList<AgentFacts> agents = catalog is null ? [] :
            [
                .. catalog.Profiles.Select(p => new AgentFacts(p.Profile.Name, p.Profile.Label,
                    p.Profile.Color is { Length: > 0 } color ? color : ProfileInfo.FallbackColor(p.Profile.Name), p.WorkingCount > 0, p.Profile.BotChat)),
            ];
            return new HostFacts(h.Id, h.Label, h.IsLocal, connected, agents) { PluginMissing = connected && _plugins?.Blocks(h.Id) == true };
        }),
    ];

    /// <summary>The machine names the groups' files give the members Mercury resolved to this machine (its own spelling, one per name): what
    /// the machine must call itself for those agents to know they are members.</summary>
    public IReadOnlyList<string> MemberMachinesOn(string hostId) =>
        [.. Groups.SelectMany(g => g.Members).Where(v => v.HostId == hostId).Select(v => v.Member.Machine).Where(m => !string.IsNullOrWhiteSpace(m)).Distinct(StringComparer.OrdinalIgnoreCase)];

    private void Rebuild()
    {
        if (Volatile.Read(ref _stopped) == 1) return;
        var hosts = Hosts();
        var changed = false;
        var reload = new List<string>();
        lock (_lock)
        {
            var next = new List<GroupState>();
            foreach (var entry in AllEntries())
            {
                var views = entry.Group is null ? [] : entry.Group.Members.Select(m => GroupResolver.Resolve(m, hosts, LocalNames))
                    .Select(v => MemberMissing(entry.Key, v.Member) ? GroupResolver.NotFound(v) : v).ToList();
                var signature = string.Join('|', views.Select(v => $"{v.HostId}/{v.ProfileName}/{v.BotChat?.OpenId}/{v.BotChat?.LastActive.ToUnixTimeMilliseconds()}/{v.BotChat?.MessageCount}"));
                if (entry.Group is not null && (!_signatures.TryGetValue(entry.Key, out var old) || old != signature)) reload.Add(entry.Key);
                _signatures[entry.Key] = signature;
                var (items, problem, newest, read) = _loaded.TryGetValue(entry.Key, out var done) ? done : ([], null, null, new HashSet<string>());
                next.Add(new GroupState(entry, views, items, _loading.Contains(entry.Key), problem, newest, read));
            }
            foreach (var gone in _signatures.Keys.Except(next.Select(g => g.Key)).ToList()) { _signatures.Remove(gone); _loaded.Remove(gone); _transcripts.Remove(gone); _broadcasts.Remove(gone); }
            changed = _groups.Count != next.Count || _groups.Zip(next).Any(p => !SameState(p.First, p.Second));
            _groups = next;
        }
        foreach (var key in reload) ScheduleReload(key);
        ScheduleRulesFiles();
        if (changed) Changed?.Invoke();
    }

    // Members are rebuilt on every pass, so they compare by what the view shows; the entry and the timeline by identity.
    private static bool SameState(GroupState a, GroupState b) =>
        ReferenceEquals(a.Entry, b.Entry) && ReferenceEquals(a.Timeline, b.Timeline) && a.Loading == b.Loading && a.Problem == b.Problem
        && a.Newest == b.Newest && a.Members.SequenceEqual(b.Members);

    private void ScheduleReload(string key)
    {
        CancellationTokenSource cts;
        TimeSpan wait;
        lock (_lock)
        {
            if (_pending.Remove(key, out var old)) old.Cancel();
            _pending[key] = cts = new CancellationTokenSource();
            var due = _lastRead.TryGetValue(key, out var last) ? last + ReloadSpacing - DateTimeOffset.UtcNow : TimeSpan.Zero;
            wait = due > ReloadPause ? due : ReloadPause;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(wait, cts.Token).ConfigureAwait(false);
                await ReloadAsync(key).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
        });
    }

    /// <summary>Reads the members' Bot Chats now and rebuilds the group's conversation.</summary>
    public async Task ReloadAsync(string key)
    {
        GroupState? state;
        lock (_lock)
        {
            state = _groups.FirstOrDefault(g => g.Key == key);
            if (state?.Entry.Group is null || !_loading.Add(key)) return;
        }
        Rebuild();
        try
        {
            var transcripts = await Task.WhenAll(state.Members.Select(ReadAsync)).ConfigureAwait(false);
            var group = state.Entry.Group!;
            IReadOnlyList<IReadOnlyList<ChatMessage>?> messages = [.. transcripts.Select(t => t.Messages)];
            var items = BuildTimeline(key, group, state.Members, messages);
            var problem = transcripts.Select(t => t.Problem).FirstOrDefault(p => p is not null);
            var read = ReadMembers(group, messages);
            lock (_lock) { _transcripts[key] = messages; _loaded[key] = (items, problem, items.Select(i => i.At).Max(), read); _lastRead[key] = DateTimeOffset.UtcNow; }
        }
        finally
        {
            lock (_lock) _loading.Remove(key);
            Rebuild();
        }
    }

    // The members whose Bot Chat made it into this read; one on a machine not connected yet comes back null.
    private static HashSet<string> ReadMembers(GroupFile group, IReadOnlyList<IReadOnlyList<ChatMessage>?> messages) =>
        [.. group.Members.Select((m, i) => (Name: m.Label, Read: i < messages.Count && messages[i] is not null)).Where(p => p.Read).Select(p => p.Name)];

    private IReadOnlyList<TimelineItem> BuildTimeline(string key, GroupFile group, IReadOnlyList<MemberView> members, IReadOnlyList<IReadOnlyList<ChatMessage>?> messages)
    {
        var aliases = members.Select(m => (IReadOnlyList<string>)(m.AgentLabel is { Length: > 0 } label ? [label] : [])).ToList();
        List<BroadcastRecord> records;
        lock (_lock) records = _broadcasts.TryGetValue(key, out var r) ? [.. r] : [];
        return GroupTimeline.Build(group.Members, messages, aliases, group.Name, records);
    }

    // A send to all members changed (a member's copy went out or failed): redraw its card from what is already read.
    private void RefreshTimeline(string key)
    {
        GroupState? state;
        IReadOnlyList<IReadOnlyList<ChatMessage>?>? messages;
        lock (_lock) { state = _groups.FirstOrDefault(g => g.Key == key); _transcripts.TryGetValue(key, out messages); }
        if (state?.Entry.Group is not { } group) return;
        messages ??= [.. group.Members.Select(_ => (IReadOnlyList<ChatMessage>?)null)];
        var items = BuildTimeline(key, group, state.Members, messages);
        lock (_lock)
        {
            var (_, problem, _, _) = _loaded.TryGetValue(key, out var done) ? done : ([], null, null, new HashSet<string>());
            _loaded[key] = (items, problem, items.Select(i => i.At).Max(), ReadMembers(group, messages));
        }
        Rebuild();
    }

    private async Task<(IReadOnlyList<ChatMessage>? Messages, string? Problem)> ReadAsync(MemberView view)
    {
        if (CheckTranscripts is { } fake) return (await fake(view).ConfigureAwait(false), null);
        if (view.HostId is not { } hostId || view.ProfileName is not { } profile || view.BotChat?.OpenId is not { } chat) return (null, null);
        if (_pool.Find(hostId)?.Service?.Channel is not { } channel) return (null, null);
        try { return (await BotChatTranscript.ReadAsync(channel, profile, chat, TranscriptPages).ConfigureAwait(false), null); }
        catch (Exception e) when (e is GatewayRpcException or GatewayDisconnectedException or GatewayConnectException)
        {
            return (null, $"Couldn't read {view.Member.Label}'s Bot Chat: {e.Message}");
        }
    }

    /// <summary>Opens the member's Bot Chat in its tab (it is created on that machine when the agent has none yet).
    /// Null when the chat is in a window of its own and that window came forward; the tab otherwise.</summary>
    public async Task<ChatTab?> OpenBotChatAsync(MemberView view, CancellationToken ct = default, bool activate = true)
    {
        if (view.HostId is not { } hostId || view.ProfileName is not { } profile || _pool.Find(hostId)?.Chats is not { BotChats: { } client } chats)
            throw new BotChatException($"{view.Member.Label} isn't connected.");
        var opener = new BotChatOpener(client, _tabs, _windows.TryFocus, _hub.ReloadAsync);
        return await opener.OpenAsync(hostId, profile, chats.Catalog?.Find(profile)?.Profile.BotChat, ct, activate).ConfigureAwait(false);
    }

    /// <summary>Sends <paramref name="text"/> into the member's Bot Chat as the person's own message (the same send as typing
    /// there). Returns why it wasn't sent, or null. The chat's tab comes forward for an instant; <paramref name="backTo"/> is shown again.</summary>
    public async Task<string?> SendAsync(string groupKey, MemberView view, string text, Guid? backTo)
    {
        if (GroupComposer.CannotSend(view, text) is { } refusal) return refusal;
        var state = Find(groupKey);
        IReadOnlyList<MemberView> members = state?.Members ?? [view];
        var index = members.ToList().FindIndex(m => GroupComposer.KeyOf(m) == GroupComposer.KeyOf(view));
        if (index < 0) { members = [view]; index = 0; }
        var name = state?.Entry.Group?.Name ?? groupKey;
        Func<MemberView, string, Task<string?>> sender = CheckSender ?? ((v, sent) => DeliverAsync(v, sent, activate: true));
        try
        {
            // The send is a thread's root: it is on the conversation at once (Sending), then Sent or Failed.
            var record = await GroupBroadcast.SendOneAsync(name, members, index, text, Defaults.MarkBroadcast, sender, DateTimeOffset.Now, r => { Put(groupKey, r); RefreshTimeline(groupKey); }).ConfigureAwait(false);
            Put(groupKey, record);
            RefreshTimeline(groupKey);
            ScheduleReload(groupKey);
            LogSend(groupKey, view.Member.Label, text);
            return record.Outcomes[index] is { Kind: OutcomeKind.Failed } failed ? failed.Reason : null;
        }
        finally
        {
            if (backTo is { } id) _tabs.Activate(id);
        }
    }

    // ---- threads: which are open (kept for the session; a thread nobody touched follows its default) ----

    private readonly Dictionary<(string Group, string Thread), bool> _threadOpen = [];

    /// <summary>The person's choice for a thread (open or closed), or null when they never touched it.</summary>
    public bool? ThreadOpen(string groupKey, string threadId) { lock (_lock) return _threadOpen.TryGetValue((groupKey, threadId), out var open) ? open : null; }

    public void SetThreadOpen(string groupKey, string threadId, bool open) { lock (_lock) _threadOpen[(groupKey, threadId)] = open; }

    // ---- loops: threads where members trade acknowledgements (rules in docs/collab-groups.md § Conversation) ----

    /// <summary>Loops the person dismissed with "Not a loop", for this session.</summary>
    public LoopAlerts Alerts { get; } = new();

    private readonly Dictionary<string, (IReadOnlyList<TimelineItem> Items, int LoopAfter, int? Max, IReadOnlyList<(GroupThread Thread, ThreadWatch Watch)> Loops)> _loopCache = [];

    /// <summary>The group's threads that loop now and weren't dismissed (the red dot, the header pill). Cached per timeline and setting.</summary>
    public IReadOnlyList<(GroupThread Thread, ThreadWatch Watch)> LoopingThreads(string groupKey)
    {
        if (Find(groupKey) is not { Entry.Group: { } group } state) return [];
        var (max, after) = (group.Options.MaxExchanges, Defaults.LoopAfterCount);
        IReadOnlyList<(GroupThread Thread, ThreadWatch Watch)> loops;
        lock (_lock)
        {
            if (_loopCache.TryGetValue(groupKey, out var hit) && ReferenceEquals(hit.Items, state.Timeline) && hit.LoopAfter == after && hit.Max == max) loops = hit.Loops;
            else loops = null!;
        }
        if (loops is null)
        {
            var threads = GroupThreads.Build(state.Timeline);
            loops = [.. threads.Select(t => (Thread: t, Watch: ChatterWatch.Analyze(t, max, after))).Where(p => p.Watch.IsLoop)];
            lock (_lock) _loopCache[groupKey] = (state.Timeline, after, max, loops);
        }
        return [.. loops.Where(p => !Alerts.IsDismissed(groupKey, p.Thread.Id))];
    }

    /// <summary>"Not a loop": stop alerting about this thread for the session.</summary>
    public void DismissLoop(string groupKey, string threadId)
    {
        Alerts.Dismiss(groupKey, threadId);
        Changed?.Invoke();
    }

    private async Task<string?> DeliverAsync(MemberView view, string text, bool activate)
    {
        if (GroupComposer.CannotSend(view, text) is { } why) return why;
        try
        {
            var tab = await OpenBotChatAsync(view, activate: activate).ConfigureAwait(false);
            if (tab is null) return $"{view.Member.Label}'s Bot Chat is open in its own window: send from there.";
            var session = _hub.Get(tab.Id);
            if (session is null) return $"{view.HostLabel} isn't connected.";
            await session.OpenAsync().ConfigureAwait(false);
            if (session.State == ChatLoadState.Failed) return $"Couldn't open {view.Member.Label}'s Bot Chat: {session.Error}";
            await session.SendAsync(text.Trim()).ConfigureAwait(false);
            return null;
        }
        catch (Exception e) when (e is BotChatException or GatewayRpcException or GatewayDisconnectedException)
        {
            return e.Message;
        }
    }

    // ---- all members (rules in docs/collab-groups.md § Composer) ----

    /// <summary>The self-check's recording send for all members: never reaches a Bot Chat. Null sends through each member's own chat.</summary>
    internal static Func<MemberView, string, Task<string?>>? CheckSender { get; set; }

    /// <summary>The self-check's stand-in for reading a member's Bot Chat (what a member's chat holds, with its replies). Null reads the gateway.</summary>
    internal static Func<MemberView, Task<IReadOnlyList<ChatMessage>?>>? CheckTranscripts { get; set; }

    /// <summary>Self-check only: forgets this run's sends, so the cards come from the Bot Chats alone (what a restart leaves).</summary>
    internal void ForgetBroadcasts(string groupKey) { lock (_lock) _broadcasts.Remove(groupKey); }

    /// <summary>What the person picked in a group tab's composer, kept for the session.</summary>
    public string? Choice(Guid groupTab) { lock (_lock) return _choices.GetValueOrDefault(groupTab); }

    public void SetChoice(Guid groupTab, string key) { lock (_lock) _choices[groupTab] = key; }

    /// <summary>The records of this run's sends to all members, newest last.</summary>
    public IReadOnlyList<BroadcastRecord> Broadcasts(string groupKey) { lock (_lock) return _broadcasts.TryGetValue(groupKey, out var r) ? [.. r] : []; }

    private void Put(string key, BroadcastRecord record)
    {
        lock (_lock)
        {
            var list = _broadcasts.TryGetValue(key, out var l) ? l : _broadcasts[key] = [];
            var at = list.FindIndex(r => r.Id == record.Id);
            if (at >= 0) list[at] = record; else list.Add(record);
            if (list.Count > 30) list.RemoveAt(0);
        }
    }

    /// <summary>
    /// Sends <paramref name="text"/> to every online member's Bot Chat at once (each is the one-member send: the person's own
    /// message in that chat), skipping the others, and puts one broadcast card in the group's conversation. The group tab stays in
    /// front: no member's chat comes forward.
    /// </summary>
    public async Task<BroadcastResult> SendAllAsync(string groupKey, IReadOnlyList<MemberView> members, string text, Guid? backTo)
    {
        if (GroupBroadcast.CannotSend(members, text) is { } why) return new BroadcastResult(why, null);
        var name = Find(groupKey)?.Entry.Group?.Name ?? groupKey;
        Func<MemberView, string, Task<string?>> sender = CheckSender ?? ((view, sent) => DeliverAsync(view, sent, activate: false));
        try
        {
            var record = await GroupBroadcast.SendAsync(name, members, text, Defaults.MarkBroadcast, sender, DateTimeOffset.Now, r => { Put(groupKey, r); RefreshTimeline(groupKey); }).ConfigureAwait(false);
            Put(groupKey, record);
            RefreshTimeline(groupKey);
            ScheduleReload(groupKey);
            LogSend(groupKey, "all members", text);
            return new BroadcastResult(null, record);
        }
        finally
        {
            if (backTo is { } id) _tabs.Activate(id);
        }
    }

    // ---- members: add and remove (the group's front matter in the store; rules in docs/collab-groups.md) ----

    private readonly List<MemberAddition> _additions = [];

    /// <summary>Members being added to a group (or whose add ended badly and wasn't dismissed), oldest first.</summary>
    public IReadOnlyList<MemberAddition> AdditionsFor(string groupKey)
    {
        lock (_lock) return [.. _additions.Where(a => a.Request.GroupKey == groupKey)];
    }

    /// <summary>The machine as the group file writes it: its label, and for this Mac its short host name (the label "This
    /// device" means a different machine to every other reader of the file; the resolver matches this Mac by host name).</summary>
    public static string FileMachine(GatewayHost host) => host.IsLocal && LocalNames.Count > 0 ? GroupMembership.ShortHost(LocalNames[0]) : host.Label;

    /// <summary>Starts adding a member: it runs on without any dialog (creating an agent is slow). Null when that machine isn't
    /// connected or the same member is already being added.</summary>
    public MemberAddition? StartAdd(AddMemberRequest request)
    {
        if (_pool.Find(request.HostId) is not { Chats.Agents: { } agents } host) return null;
        if (_shared?.TextOf(request.GroupKey) is not { } text) return null;
        var addition = new MemberAddition(request, agents, () =>
        {
            _ = host.Chats?.ReloadAgentsAsync();
            return Task.CompletedTask;
        }, text, ct => WriteRulesAfterAddAsync(request, ct), ct => AgentIdOfAsync(request.HostId, request.Profile, ct));
        lock (_lock)
        {
            if (_additions.Any(a => a.State == CreationState.Running && a.Request.GroupKey == request.GroupKey && a.Request.HostId == request.HostId
                    && a.Request.Profile.Equals(request.Profile, StringComparison.OrdinalIgnoreCase))) return null;
            _additions.RemoveAll(a => a.Request.GroupKey == request.GroupKey && a.Request.HostId == request.HostId
                && a.Request.Profile.Equals(request.Profile, StringComparison.OrdinalIgnoreCase));
            _additions.Add(addition);
        }
        addition.Changed += () => Changed?.Invoke();
        Changed?.Invoke();
        _ = Task.Run(async () =>
        {
            try { await addition.RunAsync().ConfigureAwait(false); }
            finally
            {
                if (addition.State == CreationState.Done)
                    lock (_lock) _additions.Remove(addition);
                Changed?.Invoke();
            }
        });
        return addition;
    }

    /// <summary>Drops a failed or stopped add's note.</summary>
    public void Dismiss(MemberAddition addition)
    {
        lock (_lock) _additions.Remove(addition);
        Changed?.Invoke();
    }

    // ---- member tags (rules in docs/collab-groups.md § Member tags) ----

    private readonly Dictionary<string, IReadOnlyList<string>> _suggestedTags = [];

    /// <summary>Tags a machine's own report supports: this Mac from the runtime, a remote from <c>GET /api/system/stats</c> (a GET,
    /// kept once it answered). None for a machine that isn't connected or whose gateway doesn't answer.</summary>
    public async Task<IReadOnlyList<string>> SuggestTagsAsync(string? hostId)
    {
        if (hostId is null || _pool.Find(hostId) is not { } host) return [];
        if (host.IsLocal) return MemberTags.Suggest(HostSystem.Local());
        lock (_lock)
            if (_suggestedTags.TryGetValue(hostId, out var known)) return known;
        if (host.Service?.State != GatewayState.Connected || host.Chats?.Rest is not { } rest) return [];
        var system = await new HostInfoClient(rest).ReadAsync().ConfigureAwait(false);
        var tags = MemberTags.Suggest(system);
        if (system is not null) lock (_lock) _suggestedTags[hostId] = tags;
        return tags;
    }

    // ---- the group's page: header, rules, options, instructions; new groups (rules in docs/collab-groups.md) ----

    /// <summary>The self-check's recording souls (it never writes a real agent); null uses each machine's own soul route.</summary>
    internal static ISoulStore? CheckSouls { get; set; }

    /// <summary>The person's defaults (Settings › Collab Groups).</summary>
    public CollabDefaults Defaults => _layout.Layout.Collab;

    private ISoulStore Souls => CheckSouls ?? new PoolSouls(_pool);

    /// <summary>The agents the move out of SOUL.md would reach: members on machines that are connected and plugin-ready.</summary>
    public static IReadOnlyList<SoulTarget> SoulTargets(GroupState state) =>
        [.. state.Members.Select(v => new SoulTarget($"{v.Member.Profile}@{v.Member.Machine}", v.Member.Label, v.ProfileName ?? v.Member.Profile, v.HostId ?? "", v.HostLabel ?? v.Member.Machine, v.Online && v.HostId is not null))];

    // The options block is rewritten for the options as read, so an older file's block naming the leader by a display name reaches the bots as the reach.
    public static string RulesOf(GroupState state) =>
        GroupRules.Refresh(GroupMembership.Rules(state.Entry.Group?.Body ?? ""), state.Entry.Group?.Options ?? GroupOptions.None);

    // ---- the one-time move of rules out of SOUL.md (docs/mercury-plugin.md § Migration) ----

    private readonly Dictionary<string, IReadOnlyList<SoulTarget>> _leftovers = [];

    /// <summary>Members whose SOUL.md still carries this group's block (found on first contact with their plugin-ready machine).</summary>
    public IReadOnlyList<SoulTarget> SoulLeftovers(string key) { lock (_lock) return _leftovers.GetValueOrDefault(key) ?? []; }

    /// <summary>Reads the members' instructions (read only) and lists those still carrying the group's block.</summary>
    public async Task ScanLeftoversAsync(string key, CancellationToken ct = default)
    {
        if (Find(key) is not { } state) return;
        var found = await SoulMigration.FindAsync(SoulTargets(state), Souls, key, ct).ConfigureAwait(false);
        bool moved;
        lock (_lock)
        {
            moved = !(_leftovers.GetValueOrDefault(key) ?? []).SequenceEqual(found);
            _leftovers[key] = found;
        }
        if (moved) Changed?.Invoke();
    }

    /// <summary>The confirm's Move: each listed member's rules file first, then its SOUL.md block out; the list is read again after.</summary>
    public async Task<IReadOnlyList<MoveResult>> MoveLeftoversAsync(string key, CancellationToken ct = default)
    {
        if (Find(key) is not { } state || RulesFiles(state) is not { } files) return [];
        var results = await SoulMigration.MoveAsync(SoulLeftovers(key), Souls, key, t => RulesFor(state, t), files,
            r => PeerLog.Write(r.Target.HostLabel, $"rules-move {key} {r.Target.Profile} {r.Outcome}{(r.Note is { } n ? ": " + n : "")}"), ct).ConfigureAwait(false);
        var moved = results.Where(r => r.Outcome == MoveOutcome.Moved).Select(r => r.Target.MemberName).ToList();
        var missed = results.Where(r => r.Outcome != MoveOutcome.Moved).Select(r => r.Target.MemberName).ToList();
        Log(key, "rules-move", (moved.Count == 0 ? "Rules moved to the plugin: nobody" : $"Rules moved from SOUL.md to the plugin for {string.Join(", ", moved)}")
            + (missed.Count > 0 ? $"; not moved: {string.Join(", ", missed)}" : ""));
        await ScanLeftoversAsync(key, ct).ConfigureAwait(false);
        return results;
    }

    private sealed class PoolSouls(GatewayPool pool) : ISoulStore
    {
        private AgentsClient Agents(string hostId) =>
            pool.Find(hostId)?.Chats?.Agents ?? throw new InvalidOperationException("that machine isn't connected");

        public async Task<string> ReadAsync(string hostId, string profile, CancellationToken ct) => (await Agents(hostId).GetSoulAsync(profile, ct).ConfigureAwait(false)).Content;

        public Task WriteAsync(string hostId, string profile, string text, CancellationToken ct) => Agents(hostId).SaveSoulAsync(profile, text, ct);
    }

    // ---- going to a part of a group's page from outside it (the panel's menu, the composer's hint) ----

    private readonly Dictionary<string, GroupRequest> _requests = [];

    /// <summary>A part of a group's page was asked for (its tab may not be open yet).</summary>
    public event Action<string>? Requested;

    public void Request(string groupKey, GroupRequest request)
    {
        lock (_lock) _requests[groupKey] = request;
        Requested?.Invoke(groupKey);
    }

    public GroupRequest? TakeRequest(string groupKey)
    {
        lock (_lock) return _requests.Remove(groupKey, out var r) ? r : null;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 1) return;
        _layout.Changed -= OnLayout;
        _pool.Changed -= Rebuild;
        foreach (var host in _pool.Hosts)
            if (host.IsLocal && host.Chats is { } chats) chats.Changed -= Rebuild;
        lock (_lock) foreach (var cts in _pending.Values) cts.Cancel();
        DisposeStore();
    }
}
