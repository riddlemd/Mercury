using Mercury.Core.Groups;
using Mercury.Core.Groups.Store;
using Mercury.Core.Peers;

namespace Mercury.App;

/// <summary>
/// The group store's seam into the groups service: the store is the only source of groups, edits go through a group's home
/// (async: they cross the network), each member's rules file names its board path on its own machine, and the group's actions are
/// written to its activity log. Rules: <c>docs/collab-groups.md</c> § Group store, <c>docs/mercury-plugin.md</c>.
/// </summary>
public sealed partial class GroupsService
{
    private GroupStoreService? _shared;

    /// <summary>The group store (on the Hermes machines).</summary>
    public GroupStoreService Shared => _shared ?? throw new InvalidOperationException("the group store isn't started");

    private void InitStore()
    {
        _shared = new GroupStoreService(_pool, _layout);
        _shared.Changed += Rebuild;
        _shared.HealthChanged += OnStoreHealth;
        GroupConnectionsService.Activity += Log;
    }

    private void DisposeStore()
    {
        GroupConnectionsService.Activity -= Log;
        if (_plugins is { } plugins) plugins.Changed -= Rebuild;
        if (_shared is { } shared) { shared.Changed -= Rebuild; shared.HealthChanged -= OnStoreHealth; shared.Dispose(); }
    }

    private IEnumerable<GroupEntry> AllEntries() => _shared?.Entries ?? [];

    /// <summary>The store's sync loop is stuck even after a restart, so the groups shown may be stale.</summary>
    public bool StoreStalled => _shared?.Stalled == true;

    private void OnStoreHealth() => Changed?.Invoke();

    /// <summary>The group is in the store (every listed group is; false once it was removed from every machine).</summary>
    public bool IsStoreGroup(string key) => _shared?.IsStore(key) == true;

    // ---- edits: through the group's home ----

    private Task<string?> EditAsync(string key, Func<string, string> edit, string action, string detail) => Shared.EditAsync(key, edit, action, detail);

    public Task<string?> SaveHeaderAsync(string key, string name, string? goal, string? repo) =>
        EditAsync(key, t => GroupFileEditor.SetHeader(t, name, goal, repo), "settings", "Name, goal or repo changed");

    public Task<string?> SaveRulesAsync(string key, string rules) => EditAsync(key, t => GroupFileEditor.SetRules(t, rules), "rules", "Rules changed");

    public Task<string?> SaveOptionsAsync(string key, GroupOptions options) => EditAsync(key, t => GroupFileEditor.SetOptions(t, options), "options", "Group options changed");

    public Task<string?> SetMemberTagsAsync(string key, MemberView view, IEnumerable<string> tags)
    {
        var list = tags.ToList();
        return EditAsync(key, t => GroupFileEditor.SetMemberTags(t, view.Member.Profile, view.Member.Machine, list), "tags", $"{view.Member.Label}'s tags: {string.Join(", ", list)}");
    }

    public Task<string?> RemoveMemberAsync(string key, MemberView view) =>
        EditAsync(key, t => GroupFileEditor.RemoveMember(t, view.Member.Profile, view.Member.Machine), "remove-member", $"Removed {view.Member.Label}");

    // ---- new groups ----

    /// <summary>Makes a new group in the store from the person's defaults (home: this machine, else the first connected one).
    /// Refused, with the reason, when no machine can hold the store.</summary>
    public async Task<NewStoreGroup> CreateGroupAsync(string name, string? goal, string? repo)
    {
        var made = await Shared.CreateGroupAsync(name, goal, repo, Defaults).ConfigureAwait(false);
        if (made.Key is not null) Rebuild();
        return made;
    }

    // ---- rules per member: each bot is told where its board is on its own machine ----

    /// <summary>The rules as one member's rules file holds them: the group's rules, plus that member's board path on its machine, plus
    /// the group's task-board line (with the member's board username) when the group has a board.</summary>
    public string RulesForMember(GroupState state, string? hostId, string sectionName, string? memberKey = null)
    {
        var board = state.Entry.Group?.Board ?? Core.Groups.Board.BoardConfig.None;
        var user = memberKey is null ? null : board.Users.FirstOrDefault(kv => kv.Key.Equals(memberKey, StringComparison.OrdinalIgnoreCase)).Value;
        var accounts = board.IsSet
            ? state.Members.Select(m => (Member: m.Member.Label, User: board.UserFor(m.Member.Profile, m.Member.Machine))).Where(a => a.User is not null).Select(a => (a.Member, a.User!)).ToList()
            : [];
        return StoreRules.For(RulesOf(state), Shared.BoardPath(state.Key, hostId), sectionName, Core.Groups.Board.BoardRules.Line(board, user, accounts),
            GroupFileEditor.BoardText(state.Entry.Group?.Body ?? ""));
    }

    // The heading of the member's own board section (file mode): its reach, or an older file's display-name heading still there.
    private static string SectionName(GroupState state, GroupMember member) => BoardSections.NameIn(state.Entry.Group?.Body ?? "", member);

    private string RulesFor(GroupState state, SoulTarget target) =>
        RulesForMember(state, target.HostId, state.Members.FirstOrDefault(v => $"{v.Member.Profile}@{v.Member.Machine}" == target.Key) is { } v ? SectionName(state, v.Member) : target.MemberName, target.Key);

    // ---- the Mercury plugin's rules files (docs/mercury-plugin.md): the only way group rules reach the bots ----

    /// <summary>Off in a self-check unless a step turns it on: keeping rules files in step writes to the store machines.</summary>
    internal static bool RulesFilesOff { get; set; }

    private readonly RulesFilesKeeper _rulesKeeper = new();
    private MercuryPluginService? _plugins;

    /// <summary>Follows the plugin gate: a gated machine's members read "no rules: plugin missing", get no rules files, and nothing is sent to them.</summary>
    public void WatchGate(MercuryPluginService plugins)
    {
        _plugins = plugins;
        Shared.CopiesWanted = id => plugins.Find(id) is { Gate: Core.Plugin.PluginGate.Open };
        plugins.Changed += Rebuild;
        Rebuild();
    }

    private bool Gated(string machineId) => _plugins?.Blocks(machineId) == true;

    /// <summary>The member's details file beside its rules file: the group, its board, the member's board username and the SOUL.md
    /// marker the plugin checks before serving (so a block not moved yet never doubles the rules).</summary>
    private string MetaFor(GroupState state, string groupId, string profile, string memberKey)
    {
        var board = state.Entry.Group?.Board ?? Core.Groups.Board.BoardConfig.None;
        var user = board.Users.FirstOrDefault(kv => kv.Key.Equals(memberKey, StringComparison.OrdinalIgnoreCase)).Value;
        var agentId = state.Members.FirstOrDefault(v => $"{v.Member.Profile}@{v.Member.Machine}".Equals(memberKey, StringComparison.OrdinalIgnoreCase))?.Member.AgentId;
        return MemberRulesFiles.MetaJson(state.Entry.Group?.Name ?? state.Key, groupId, profile, board, user, GroupMembership.OpenMarker(state.Key), agentId);
    }

    private IRulesFiles? RulesFiles(GroupState state) =>
        Shared.Find(state.Key) is { } g ? new StoreRulesFiles(this, state, g.Id) : null;

    // Every reachable member's rules as the plugin would serve them, on the machine each one resolves to (gated machines are skipped).
    private IReadOnlyList<MemberRulesItem> RulesItems(GroupState state, string groupId) =>
    [
        .. state.Members.Where(v => v.HostId is not null && v.State != MemberState.PluginMissing).Select(v =>
        {
            var key = $"{v.Member.Profile}@{v.Member.Machine}";
            var profile = v.ProfileName ?? v.Member.Profile;
            // Until the machine's home and the agent are known the text would be the generic wording under a guessed file name.
            var ready = v.ProfileName is not null && Shared.BoardPath(state.Key, v.HostId) is not null;
            return new MemberRulesItem(v.HostId!, profile, RulesForMember(state, v.HostId, SectionName(state, v.Member), key), MetaFor(state, groupId, profile, key), ready);
        }),
    ];

    // The store's machines as the rules files see them: a gated machine counts as unreachable (no rules written or pruned there).
    private IReadOnlyList<StoreMachine> RulesMachines() => [.. Shared.Machines().Select(m => Gated(m.Id) ? m with { Online = false } : m)];

    /// <summary>Warnings for Group settings › Rules: members whose rules the plugin would cut, and profiles whose groups together don't fit.</summary>
    public IReadOnlyList<RulesWarning> RulesWarnings(GroupState state)
    {
        IEnumerable<RulesEntry> EntriesOf(GroupState s) => s.Entry.Group is not { } g ? [] :
            s.Members.Where(v => v.HostId is not null).Select(v => new RulesEntry(g.Name, v.Member.Label, v.HostId!, v.ProfileName ?? v.Member.Profile,
                RulesForMember(s, v.HostId, SectionName(s, v.Member), $"{v.Member.Profile}@{v.Member.Machine}")));
        return RulesBudget.Check([.. EntriesOf(state)], [.. Groups.SelectMany(EntriesOf)]);
    }

    // Rules files follow every save and sync: written for every reachable member, removed for members gone; a machine reached for the first
    // time is then read for SOUL.md blocks left from before the plugin (the group view offers to move them). The keeper runs one pass per
    // group at a time and does nothing when every reachable member's file is already confirmed, so a sync tick costs nothing.
    private void ScheduleRulesFiles()
    {
        if (RulesFilesOff || _shared is null) return;
        var machines = RulesMachines();
        foreach (var state in Groups)
        {
            if (state.Entry.Group is null || Shared.Find(state.Key) is not { } g) continue;
            var items = RulesItems(state, g.Id);
            var prune = g.CopyMachines.Concat(items.Select(i => i.MachineId)).Distinct().ToList();
            var key = state.Key;
            _ = _rulesKeeper.RunAsync(key, g.Id, items, machines, prune, async results =>
            {
                foreach (var r in results.Where(r => r.Outcome is RulesFileOutcome.Written or RulesFileOutcome.Removed or RulesFileOutcome.Failed))
                    PeerLog.Write(machines.FirstOrDefault(m => m.Id == r.MachineId)?.Label ?? r.MachineId, $"rules-file {g.Id} {r.Profile} {r.Outcome}{(r.Note is { } n ? ": " + n : "")}");
                await ScanLeftoversAsync(key).ConfigureAwait(false);
            });
        }
    }

    // An added member's rules file, written as soon as the group file has it (the store is read again first, so its rules render).
    private async Task WriteRulesAfterAddAsync(AddMemberRequest request, CancellationToken ct)
    {
        if (RulesFilesOff) return;
        await Shared.RefreshAsync().ConfigureAwait(false);
        Rebuild();
        if (Find(request.GroupKey) is not { } state || Shared.Find(request.GroupKey) is not { } g) throw new MachineFilesException("the group isn't in the store");
        if (Gated(request.HostId)) throw new MachineFilesException(Core.Plugin.PluginWording.GateTitle(request.HostLabel));
        var item = RulesItems(state, g.Id).FirstOrDefault(i => i.MachineId == request.HostId && i.Profile.Equals(request.Profile, StringComparison.OrdinalIgnoreCase))
            ?? throw new MachineFilesException($"{request.Label} isn't reachable on {request.HostLabel}");
        if (RulesMachines().FirstOrDefault(m => m.Id == request.HostId) is not { Online: true } machine) throw new MachineFilesException($"{request.HostLabel} isn't connected");
        await MemberRulesSync.WriteAsync(machine.Files, g.Id, item, ct).ConfigureAwait(false);
    }

    /// <summary>A store group's rules files for the move out of SOUL.md: each agent's file on its own machine.</summary>
    private sealed class StoreRulesFiles(GroupsService groups, GroupState state, string groupId) : IRulesFiles
    {
        public Task WriteAsync(SoulTarget t, string rules, CancellationToken ct) =>
            groups.RulesMachines().FirstOrDefault(m => m.Id == t.HostId) is { Online: true } m
                ? MemberRulesSync.WriteAsync(m.Files, groupId, new MemberRulesItem(t.HostId, t.Profile, rules, groups.MetaFor(state, groupId, t.Profile, t.Key)), ct)
                : throw new MachineFilesException($"{t.HostLabel} isn't connected or lacks the Mercury plugin");
    }

    // ---- activity ----

    /// <summary>Adds a line to a group's activity log.</summary>
    public void Log(string key, string action, string detail) => _shared?.Log(key, action, detail);

    private void LogSend(string key, string to, string text)
    {
        var first = text.Trim().Split('\n')[0];
        Log(key, "send", $"To {to}: {(first.Length > 80 ? first[..80] + "…" : first)}");
    }

    // ---- members followed by their permanent agent id (docs/collab-groups.md § Agent ids) ----

    // The member check found the member's agent nowhere on its machine (profile gone or another agent's, id nowhere).
    private bool MemberMissing(string key, GroupMember member) => _shared?.Find(key) is { } g && _shared.Engine.NotFound(g.Id, member);

    private StoreMachine? OnlineMachine(string? hostId) => hostId is null ? null : Shared.Machines().FirstOrDefault(m => m.Id == hostId && m.Online);

    /// <summary>A new member's agent id: the one in its home, else one made there. Null when its machine can't say where the agent lives.</summary>
    private async Task<string?> AgentIdOfAsync(string hostId, string profile, CancellationToken ct)
    {
        if (OnlineMachine(hostId) is not { } machine) return null;
        var agents = await machine.Files.AgentsAsync(ct).ConfigureAwait(false);
        if (agents?.FirstOrDefault(a => a.Profile.Equals(profile, StringComparison.OrdinalIgnoreCase)) is not { } agent) return null;
        var (id, created) = await AgentIdFile.EnsureAsync(machine.Files, agent.Home, ct: ct).ConfigureAwait(false);
        if (created) PeerLog.Write(machine.Label, $"agent-id {profile} created");
        return id;
    }

    /// <summary>The agents on the member's machine it could be re-linked to: every agent there that isn't another member of the group on
    /// that machine. Null when the machine isn't connected or can't say.</summary>
    public async Task<IReadOnlyList<string>?> RelinkChoicesAsync(GroupState state, MemberView view)
    {
        if (OnlineMachine(view.HostId) is not { } machine) return null;
        try
        {
            var agents = await machine.Files.AgentsAsync().ConfigureAwait(false);
            if (agents is null) return null;
            var taken = state.Members.Where(v => !ReferenceEquals(v, view) && v.HostId == view.HostId).Select(v => v.Member.Profile).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return [.. agents.Select(a => a.Profile).Where(p => !taken.Contains(p)).Order(StringComparer.OrdinalIgnoreCase)];
        }
        catch (MachineFilesException) { return null; }
    }

    /// <summary>Re-links a member whose agent wasn't found to <paramref name="profile"/> on its machine: that agent's id is read (or made) in
    /// its home and the member follows it (profile, reach, id, board account, leader) in one write through the home. Returns why not, or null.</summary>
    public async Task<string?> RelinkAsync(string key, MemberView view, string profile)
    {
        if (OnlineMachine(view.HostId) is not { } machine) return $"{view.HostLabel ?? view.Member.Machine} isn't connected.";
        try
        {
            var agents = await machine.Files.AgentsAsync().ConfigureAwait(false);
            if (agents?.FirstOrDefault(a => a.Profile.Equals(profile, StringComparison.OrdinalIgnoreCase)) is not { } agent) return $"There is no agent “{profile}” on {machine.Label}.";
            var (id, _) = await AgentIdFile.EnsureAsync(machine.Files, agent.Home).ConfigureAwait(false);
            if (id is null) return $"{AgentIdFile.Path(agent.Home)} on {machine.Label} isn't an id file Mercury can read; fix or remove it, then try again.";
            var to = GroupMembership.Reach(view.Member.Machine, agent.Profile);
            var refused = await EditAsync(key, t => GroupFileEditor.DropDisplayNames(GroupFileEditor.SetMemberIdentity(t, view.Member.Profile, view.Member.Machine, agent.Profile, id)),
                "relink", $"{view.Member.Label} re-linked to {to}").ConfigureAwait(false);
            if (refused is null) await Shared.RefreshAsync().ConfigureAwait(false);
            return refused;
        }
        catch (MachineFilesException e) { return $"Couldn't reach {machine.Label}: {e.Message}"; }
    }
}
