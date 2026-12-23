using Mercury.Core;
using Mercury.Core.Agents;
using Mercury.Core.Gateway;
using Mercury.Core.Groups;
using Mercury.Core.Groups.Requests;
using Mercury.Core.Groups.Store;
using Mercury.Core.Peers;

namespace Mercury.App;

/// <summary>
/// Carries out an approved <c>collab_groups</c> request with the flows the Group page already uses: Add member
/// (<see cref="GroupsService.StartAdd"/>, which creates the agent when it is new and writes the member and its rules file), Remove
/// from group, and New group. Nothing here is a second path: it builds the same requests the dialogs build and waits for them.
/// The group, machine and names are looked up again against Mercury's own data, whatever the plugin checked.
/// </summary>
public sealed class CollabRequestRunner(GroupsService groups, GatewayPool pool, MercuryPluginService plugins) : ICollabRequestRunner
{
    public async Task<CollabRunResult> RunAsync(CollabRequest request, CancellationToken ct)
    {
        switch (request.Kind)
        {
            case CollabRequestKind.AddMemberNew:
            case CollabRequestKind.AddMemberExisting:
            {
                if (FindGroup(request) is not { Entry.Group: not null } state) return Fail($"No group “{request.Group}” in Mercury's store.");
                return await AddAsync(state, request.Member!, request.Instructions, ct).ConfigureAwait(false);
            }
            case CollabRequestKind.RemoveMember:
                return await RemoveAsync(request).ConfigureAwait(false);
            default:
                return await CreateGroupAsync(request, ct).ConfigureAwait(false);
        }
    }

    private static CollabRunResult Fail(string text) => new(false, text);

    private GroupState? FindGroup(CollabRequest request) =>
        groups.Groups.FirstOrDefault(g => request.GroupId is { Length: > 0 } id && groups.Shared.Find(g.Key)?.Id == id)
        ?? groups.Groups.FirstOrDefault(g => g.Key.Equals(request.Group, StringComparison.OrdinalIgnoreCase) || g.Entry.Name.Equals(request.Group, StringComparison.OrdinalIgnoreCase)
            || GroupMembership.Slug(g.Entry.Name) == GroupMembership.Slug(request.Group));

    private GatewayHost? FindHost(string machine) =>
        groups.Shared.Machines().FirstOrDefault(m => m.Is(machine)) is { } found ? pool.Find(found.Id) : null;

    private async Task<CollabRunResult> AddAsync(GroupState state, CollabMemberSpec spec, string? instructions, CancellationToken ct)
    {
        var group = state.Entry.Group!;
        if (FindHost(spec.Machine) is not { } host) return Fail($"Mercury doesn't know a machine called “{spec.Machine}”.");
        if (host.Service?.State != GatewayState.Connected || host.Chats?.Agents is not { } agents) return Fail($"{host.Label} isn't connected.");
        if (plugins.Blocks(host.Id)) return Fail($"{host.Label} needs the Mercury plugin first.");
        AgentDirectory directory;
        try { directory = await agents.ListAsync(ct).ConfigureAwait(false); }
        catch (Exception e) when (e is GatewayRpcException or GatewayConnectException or HttpRequestException or TaskCanceledException) { return Fail($"Couldn't read the agents on {host.Label}: {e.Message}"); }

        var machine = GroupsService.FileMachine(host);
        AddMemberRequest add;
        if (spec.Profile is { } profile)
        {
            if (directory.Agents.FirstOrDefault(a => a.Name.Equals(profile, StringComparison.OrdinalIgnoreCase)) is not { } agent) return Fail($"There is no agent “{profile}” on {host.Label}.");
            if (state.Members.Any(v => v.HostId == host.Id && v.Member.Profile.Equals(agent.Name, StringComparison.OrdinalIgnoreCase))) return Fail($"{agent.Label} is already in {group.Name}.");
            add = new AddMemberRequest(state.Key, group.Name, host.Id, host.Label, machine, agent.Name, agent.Label, spec.Tags, CreateNew: false, null, null, null, groups.Defaults.LeaderIfFirst);
        }
        else
        {
            var names = directory.Agents.Select(a => a.Name).ToList();
            var name = spec.Name ?? groups.Defaults.AgentName(state.Key, machine);
            if (GroupMembership.NameProblem(name, names, host.Label) is { } problem) return Fail(problem);
            var clone = spec.CloneFrom is { } wanted
                ? names.FirstOrDefault(n => n.Equals(wanted, StringComparison.OrdinalIgnoreCase)) ?? ""
                : GroupMembership.CloneSource(state.Members.Select(v => (v.HostId, v.ProfileName)), host.Id, names, groups.Defaults.CloneFrom);
            if (spec.CloneFrom is not null && clone.Length == 0) return Fail($"There is no agent “{spec.CloneFrom}” on {host.Label} to copy.");
            var label = directory.Agents.FirstOrDefault(a => a.Name == clone)?.Label;
            add = new AddMemberRequest(state.Key, group.Name, host.Id, host.Label, machine, name, name, spec.Tags, CreateNew: true, clone.Length == 0 ? null : clone, label,
                instructions ?? GroupMembership.Soul(group.Name, machine, groups.Defaults.Identity), groups.Defaults.LeaderIfFirst);
        }
        if (groups.StartAdd(add) is not { } run) return Fail($"“{add.Profile}” is already being added on {host.Label}.");
        await WaitAsync(run, ct).ConfigureAwait(false);
        return run.State == Core.Agents.CreationState.Done
            ? new CollabRunResult(true, add.CreateNew ? $"Created “{add.Profile}” on {host.Label} and added it to {group.Name}." : $"Added “{add.Profile}” on {host.Label} to {group.Name}.")
            : Fail(run.Error ?? "The member wasn't added.");
    }

    // StartAdd runs on its own; the request is done when the addition ends.
    private static async Task WaitAsync(MemberAddition run, CancellationToken ct)
    {
        var ended = new TaskCompletionSource();
        void Check() { if (run.State != Core.Agents.CreationState.Running) ended.TrySetResult(); }
        run.Changed += Check;
        try
        {
            Check();
            await ended.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally { run.Changed -= Check; }
    }

    private async Task<CollabRunResult> RemoveAsync(CollabRequest request)
    {
        if (FindGroup(request) is not { } state) return Fail($"No group “{request.Group}” in Mercury's store.");
        var view = state.Members.FirstOrDefault(v => request.RemoveProfile is { } p && v.Member.Profile.Equals(p, StringComparison.OrdinalIgnoreCase)
                && (request.RemoveMachine is null || v.Member.Machine.Equals(request.RemoveMachine, StringComparison.OrdinalIgnoreCase)))
            ?? state.Members.FirstOrDefault(v => v.Member.Answers(request.RemoveName));
        if (view is null) return Fail($"“{request.RemoveName}” isn't a member of {state.Entry.Name}.");
        var refused = await groups.RemoveMemberAsync(state.Key, view).ConfigureAwait(false);
        return refused is null ? new CollabRunResult(true, $"Removed {view.Member.Name} from {state.Entry.Name}.") : Fail(refused);
    }

    private async Task<CollabRunResult> CreateGroupAsync(CollabRequest request, CancellationToken ct)
    {
        var made = await groups.CreateGroupAsync(request.Group, request.Goal, request.Repo).ConfigureAwait(false);
        if (made.Error is { } why || made.Key is null) return Fail(made.Error ?? "The group wasn't created.");
        var notes = new List<string> { $"Created the group “{request.Group}”." };
        foreach (var spec in request.Members)
        {
            if (groups.Find(made.Key) is not { Entry.Group: not null } state) { notes.Add("The new group isn't readable yet, so its members weren't added."); return new CollabRunResult(false, string.Join(" ", notes)); }
            var added = await AddAsync(state, spec, null, ct).ConfigureAwait(false);
            notes.Add(added.Text);
            if (!added.Ok) return new CollabRunResult(false, string.Join(" ", notes));
        }
        return new CollabRunResult(true, string.Join(" ", notes));
    }
}

/// <summary>
/// Keeps <see cref="CollabRequestEngine"/> fed: every few seconds it reads each connected machine's request folder (a listing, plus
/// the files that are new) so a card appears soon after an agent asks. A stuck loop is restarted once, then named in a notice (the
/// standing rule for background loops). Rules: <c>docs/mercury-plugin.md</c> § collab_groups.
/// </summary>
public sealed class CollabRequestService : IDisposable
{
    /// <summary>How often the machines' request folders are read.</summary>
    public static TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>A self-check or headless run reads no real machine: its steps call <see cref="CollabRequestEngine.RefreshAsync"/> on in-memory ones.</summary>
    internal static bool Off { get; set; }

    private readonly GroupsService _groups;
    private readonly GatewayPool _pool;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _nudge = new(0, 1);
    private readonly SupervisedLoop _loop;
    private readonly Timer _watchdog;

    public CollabRequestService(GroupsService groups, GatewayPool pool, MercuryPluginService plugins)
    {
        (_groups, _pool) = (groups, pool);
        Engine = new CollabRequestEngine(() => groups.Shared.Machines(), new CollabRequestRunner(groups, pool, plugins), () => groups.Shared.Identity);
        Engine.Changed += () => Changed?.Invoke();
        pool.Changed += Nudge;
        _loop = new SupervisedLoop(NewLoop, _stop.Token);
        if (!Off) _loop.Start();
        _watchdog = new Timer(_ => Watch(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    public CollabRequestEngine Engine { get; }

    public event Action? Changed;

    /// <summary>The loop is stuck even after one restart: new requests may not show until Mercury restarts.</summary>
    public bool Stalled { get; private set; }

    private BackgroundLoop NewLoop()
    {
        var loop = new BackgroundLoop(async ct =>
        {
            if (Stalled) SetStalled(false);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(45));
            await Engine.RefreshAsync(deadline.Token).ConfigureAwait(false);
        }, async ct => { if (await _nudge.WaitAsync(Interval, ct).ConfigureAwait(false)) await Task.Delay(1500, ct).ConfigureAwait(false); });
        loop.Failed += e => PeerLog.Write("collab-requests", $"poll step failed: {e.GetType().Name}: {e.Message}");
        return loop;
    }

    private void Nudge()
    {
        try { _nudge.Release(); } catch (SemaphoreFullException) { }
    }

    private void Watch()
    {
        if (_stop.IsCancellationRequested || Off) return;
        var (action, last) = _loop.Watch(DateTimeOffset.Now, Interval * 2 + TimeSpan.FromSeconds(75), Stalled);
        if (action == WatchAction.Restart) PeerLog.Write("collab-requests", $"poll loop stalled since {last.ToLocalTime():HH:mm:ss}; starting a new one");
        else if (action == WatchAction.Tell)
        {
            PeerLog.Write("collab-requests", "poll loop stalled again after a restart; asking for a Mercury restart");
            SetStalled(true);
        }
    }

    private void SetStalled(bool stalled)
    {
        Stalled = stalled;
        if (!stalled) _loop.ClearRestarted();
        Changed?.Invoke();
    }

    public async Task ApproveAsync(string id)
    {
        PeerLog.Write("collab-requests", $"{id} approved by the person");
        await Engine.ApproveAsync(id, _stop.Token).ConfigureAwait(false);
        if (Engine.Finished.FirstOrDefault(f => f.Request.Id == id) is { } done) PeerLog.Write("collab-requests", $"{id} {done.State.ToString().ToLowerInvariant()}: {done.Text}");
        _ = _groups.Shared.RefreshAsync();
    }

    public async Task DeclineAsync(string id, string? reason)
    {
        PeerLog.Write("collab-requests", $"{id} declined by the person");
        await Engine.DeclineAsync(id, reason, _stop.Token).ConfigureAwait(false);
    }

    /// <summary>Who asked, for the card: the agent's name on its machine and the chat it asked from.</summary>
    public (string Agent, string? Chat) Asker(PendingCollabRequest item)
    {
        var host = _pool.Find(item.MachineId);
        var profile = host?.Chats?.Catalog?.Find(item.Request.AskerProfile);
        var title = item.Request.AskerSession.Length > 0 ? profile?.FindRow(item.Request.AskerSession)?.DisplayTitle : null;
        return (profile?.Profile.Label ?? item.Request.AskerProfile, title);
    }

    /// <summary>The machine as the person knows it: Mercury's label for what the agent typed.</summary>
    public string MachineLabel(string typed) =>
        _groups.Shared.Machines().FirstOrDefault(m => m.Is(typed))?.Label ?? typed;

    public void Dispose()
    {
        _pool.Changed -= Nudge;
        _watchdog.Dispose();
        _stop.Cancel();
    }
}
