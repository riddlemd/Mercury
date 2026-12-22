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
        return EditAsync(key, t => GroupFileEditor.SetMemberTags(t, view.Member.Profile, view.Member.Machine, list), "tags", $"{view.Member.Name}'s tags: {string.Join(", ", list)}");
    }

    public Task<string?> RemoveMemberAsync(string key, MemberView view) =>
        EditAsync(key, t => GroupFileEditor.RemoveMember(t, view.Member.Profile, view.Member.Machine), "remove-member", $"Removed {view.Member.Name} ({view.Member.Profile} on {view.Member.Machine})");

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
    public string RulesForMember(GroupState state, string? hostId, string memberName, string? memberKey = null)
    {
        var board = state.Entry.Group?.Board ?? Core.Groups.Board.BoardConfig.None;
        var user = memberKey is null ? null : board.Users.FirstOrDefault(kv => kv.Key.Equals(memberKey, StringComparison.OrdinalIgnoreCase)).Value;
        var accounts = board.IsSet
            ? state.Members.Select(m => (Member: m.Member.Name, User: board.UserFor(m.Member.Profile, m.Member.Machine))).Where(a => a.User is not null).Select(a => (a.Member, a.User!)).ToList()
            : [];
        return StoreRules.For(RulesOf(state), Shared.BoardPath(state.Key, hostId), memberName, Core.Groups.Board.BoardRules.Line(board, user, accounts),
            GroupFileEditor.BoardText(state.Entry.Group?.Body ?? ""));
    }

    private string RulesFor(GroupState state, SoulTarget target) => RulesForMember(state, target.HostId, target.MemberName, target.Key);

    // ---- the Mercury plugin's rules files (docs/mercury-plugin.md): the only way group rules reach the bots ----

    /// <summary>Off in a self-check unless a step turns it on: keeping rules files in step writes to the store machines.</summary>
    internal static bool RulesFilesOff { get; set; }

    private readonly Dictionary<string, string> _rulesFileSigs = [];
    private MercuryPluginService? _plugins;

    /// <summary>Follows the plugin gate: a gated machine's members read "no rules: plugin missing", get no rules files, and nothing is sent to them.</summary>
    public void WatchGate(MercuryPluginService plugins)
    {
        _plugins = plugins;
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
        return MemberRulesFiles.MetaJson(state.Entry.Group?.Name ?? state.Key, groupId, profile, board, user, GroupMembership.OpenMarker(state.Key));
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
            return new MemberRulesItem(v.HostId!, profile, RulesForMember(state, v.HostId, v.Member.Name, key), MetaFor(state, groupId, profile, key));
        }),
    ];

    // The store's machines as the rules files see them: a gated machine counts as unreachable (no rules written or pruned there).
    private IReadOnlyList<StoreMachine> RulesMachines() => [.. Shared.Machines().Select(m => Gated(m.Id) ? m with { Online = false } : m)];

    /// <summary>Warnings for Group settings › Rules: members whose rules the plugin would cut, and profiles whose groups together don't fit.</summary>
    public IReadOnlyList<RulesWarning> RulesWarnings(GroupState state)
    {
        IEnumerable<RulesEntry> EntriesOf(GroupState s) => s.Entry.Group is not { } g ? [] :
            s.Members.Where(v => v.HostId is not null).Select(v => new RulesEntry(g.Name, v.Member.Name, v.HostId!, v.ProfileName ?? v.Member.Profile,
                RulesForMember(s, v.HostId, v.Member.Name, $"{v.Member.Profile}@{v.Member.Machine}")));
        return RulesBudget.Check([.. EntriesOf(state)], [.. Groups.SelectMany(EntriesOf)]);
    }

    // Rules files follow every save and sync: written for every reachable member, removed for members gone; a machine reached for the first
    // time is then read for SOUL.md blocks left from before the plugin (the group view offers to move them). Only a change to what would be
    // written (or to which machines answer) starts a pass, so a sync tick costs nothing.
    private void ScheduleRulesFiles()
    {
        if (RulesFilesOff || _shared is null) return;
        var machines = RulesMachines();
        var online = string.Join(",", machines.Where(m => m.Online).Select(m => m.Id));
        foreach (var state in Groups)
        {
            if (state.Entry.Group is null || Shared.Find(state.Key) is not { } g) continue;
            var items = RulesItems(state, g.Id);
            var sig = $"{g.Id}|{online}|" + string.Join("\n", items.Select(i => $"{i.MachineId}/{i.Profile}/{i.Rules}/{i.Meta}"));
            lock (_lock)
            {
                if (_rulesFileSigs.TryGetValue(state.Key, out var old) && old == sig) continue;
                _rulesFileSigs[state.Key] = sig;
            }
            var prune = g.CopyMachines.Concat(items.Select(i => i.MachineId)).Distinct().ToList();
            var key = state.Key;
            _ = Task.Run(async () =>
            {
                var results = await MemberRulesSync.RefreshAsync(g.Id, items, machines, prune, CancellationToken.None).ConfigureAwait(false);
                foreach (var r in results.Where(r => r.Outcome is RulesFileOutcome.Written or RulesFileOutcome.Removed or RulesFileOutcome.Failed))
                    PeerLog.Write(machines.FirstOrDefault(m => m.Id == r.MachineId)?.Label ?? r.MachineId, $"rules-file {g.Id} {r.Profile} {r.Outcome}{(r.Note is { } n ? ": " + n : "")}");
                // A failed pass is tried again on the next change or sync tick.
                if (results.Any(r => r.Outcome == RulesFileOutcome.Failed)) lock (_lock) _rulesFileSigs.Remove(key);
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
            ?? throw new MachineFilesException($"{request.DisplayName} isn't reachable on {request.HostLabel}");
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
}
