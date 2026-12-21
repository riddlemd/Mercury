using Mercury.Core.Groups;
using Mercury.Core.Groups.Store;

namespace Mercury.App;

/// <summary>
/// The group store's seam into the groups service: the store is the only source of groups, edits go through a group's home
/// (async: they cross the network), the rules pushed to a group's members name each one's board path on its own machine, and the
/// group's actions are written to its activity log. Rules: <c>docs/collab-groups.md</c> § Group store.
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
        GroupConnectionsService.Activity += Log;
    }

    private void DisposeStore()
    {
        GroupConnectionsService.Activity -= Log;
        if (_shared is { } shared) { shared.Changed -= Rebuild; shared.Dispose(); }
    }

    private IEnumerable<GroupEntry> AllEntries() => _shared?.Entries ?? [];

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

    /// <summary>The rules as pushed to one member: the group's rules, plus that member's board path on its machine, plus the
    /// group's task-board line (with the member's board username) when the group has a board.</summary>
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

    // ---- activity ----

    /// <summary>Adds a line to a group's activity log.</summary>
    public void Log(string key, string action, string detail) => _shared?.Log(key, action, detail);

    private void LogPush(GroupState state, IReadOnlyList<PushResult> results)
    {
        var changed = results.Where(r => r.Outcome is PushOutcome.Updated or PushOutcome.Added).Select(r => $"{r.Target.MemberName} on {r.Target.HostLabel}").ToList();
        var failed = results.Where(r => r.Outcome is PushOutcome.Failed or PushOutcome.SkippedOffline).Select(r => r.Target.MemberName).ToList();
        Log(state.Key, "rules-push", (changed.Count == 0 ? "Rules pushed: nothing changed" : $"Rules pushed to {string.Join(", ", changed)}")
            + (failed.Count > 0 ? $"; not reached: {string.Join(", ", failed)}" : ""));
    }

    private void LogSend(string key, string to, string text)
    {
        var first = text.Trim().Split('\n')[0];
        Log(key, "send", $"To {to}: {(first.Length > 80 ? first[..80] + "…" : first)}");
    }
}
