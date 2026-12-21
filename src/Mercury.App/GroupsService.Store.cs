using Mercury.Core.Groups;
using Mercury.Core.Groups.Store;

namespace Mercury.App;

/// <summary>
/// The group store's seam into the groups service: store groups are listed beside the old folder's (a folder group already
/// imported is no longer shown), edits of a store group go through its home (async: they cross the network), the rules pushed
/// to a store group's members name each one's board path on its own machine, and the group's actions are written to its
/// activity log. Rules: <c>docs/collab-groups.md</c> § Group store.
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

    // Store groups first-class; an old-folder file is shown until it is imported (and never twice under one key).
    private IEnumerable<GroupEntry> AllEntries()
    {
        if (_shared is null) return Store.Entries;
        var store = _shared.Entries;
        var imported = _shared.ImportedKeys;
        var keys = store.Select(e => e.Key).ToHashSet(StringComparer.Ordinal);
        return [.. store, .. Store.Entries.Where(e => !imported.Contains(e.Key) && !keys.Contains(e.Key))];
    }

    /// <summary>A group from the store (on the Hermes machines), not a file in the old folder.</summary>
    public bool IsStoreGroup(string key) => _shared?.IsStore(key) == true;

    /// <summary>A group read from the old groups folder (labelled "Legacy folder" until it is imported).</summary>
    public bool IsLegacy(string key) => !IsStoreGroup(key) && Store.Find(key) is not null;

    // ---- edits: through the home for a store group, the file for a folder group ----

    private Task<string?> EditAsync(string key, Func<string, string> edit, string action, string detail) =>
        IsStoreGroup(key) ? Shared.EditAsync(key, edit, action, detail) : Task.FromResult(EditFile(key, edit));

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
        IsStoreGroup(key)
            ? Shared.EditAsync(key, t => GroupFileEditor.RemoveMember(t, view.Member.Profile, view.Member.Machine), "remove-member", $"Removed {view.Member.Name} ({view.Member.Profile} on {view.Member.Machine})")
            : Task.FromResult(RemoveMember(key, view));

    // ---- rules per member: a store group tells each bot where its board is on its own machine ----

    /// <summary>The rules as pushed to one member: the group's rules, plus (store group) that member's board path on its machine.</summary>
    public string RulesForMember(GroupState state, string? hostId, string memberName) =>
        IsStoreGroup(state.Key) ? StoreRules.For(RulesOf(state), Shared.BoardPath(state.Key, hostId), memberName) : RulesOf(state);

    private string RulesFor(GroupState state, SoulTarget target) => RulesForMember(state, target.HostId, target.MemberName);

    // ---- activity ----

    /// <summary>Adds a line to a store group's activity log (a folder group has none).</summary>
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
