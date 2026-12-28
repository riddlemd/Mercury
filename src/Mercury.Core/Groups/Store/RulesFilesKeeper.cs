namespace Mercury.Core.Groups.Store;

/// <summary>
/// Runs a group's rules-file passes one at a time and remembers what each machine already holds, so a burst of triggers (connects,
/// gate flips, sync ticks) writes each changed text once and a machine flapping online/offline writes nothing. Members that
/// aren't <see cref="MemberRulesItem.Ready"/> (their machine's home isn't known yet) are skipped, not pruned, and written once ready.
/// </summary>
public sealed class RulesFilesKeeper
{
    private sealed record Request(string GroupId, IReadOnlyList<MemberRulesItem> Items, IReadOnlyList<StoreMachine> Machines,
        IReadOnlyList<string> Prune, Func<IReadOnlyList<RulesFileResult>, Task>? After);

    private sealed class Group
    {
        public Request? Latest;
        public Task? Loop;
        public readonly Dictionary<string, string> Done = [];
        public string? PruneDone;
    }

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Group> _groups = [];

    /// <summary>Asks for a pass over the group's latest state. A pass already running picks the newest request up when it ends, so the
    /// returned task finishes once the group is settled.</summary>
    public Task RunAsync(string key, string groupId, IReadOnlyList<MemberRulesItem> items, IReadOnlyList<StoreMachine> machines,
        IReadOnlyList<string> prune, Func<IReadOnlyList<RulesFileResult>, Task>? after = null, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (!_groups.TryGetValue(key, out var group)) _groups[key] = group = new Group();
            group.Latest = new Request(groupId, items, machines, prune, after);
            return group.Loop ??= Task.Run(() => LoopAsync(group, ct), CancellationToken.None);
        }
    }

    private async Task LoopAsync(Group group, CancellationToken ct)
    {
        while (true)
        {
            Request request;
            lock (_lock)
            {
                if (group.Latest is not { } next) { group.Loop = null; return; }
                request = next;
                group.Latest = null;
            }
            try { await PassAsync(group, request, ct).ConfigureAwait(false); }
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { /* the next trigger tries again */ }
            catch (OperationCanceledException) { lock (_lock) group.Loop = null; return; }
        }
    }

    private static string Id(MemberRulesItem i) => $"{i.MachineId}/{i.Profile}";

    private async Task PassAsync(Group group, Request r, CancellationToken ct)
    {
        string[] online = [.. r.Machines.Where(m => m.Online).Select(m => m.Id)];
        var pending = r.Items.Where(i => i.Ready && online.Contains(i.MachineId)
            && !(group.Done.TryGetValue(Id(i), out var done) && done == i.Rules + "\0" + i.Meta)).ToList();
        var pruneIds = r.Prune.Distinct().Where(online.Contains).Order().ToList();
        var pruneSig = string.Join(",", pruneIds) + "|" + string.Join(",", r.Items.Select(Id).Order());
        var prune = pruneIds.Count > 0 && pruneSig != group.PruneDone;
        if (pending.Count == 0 && !prune) return;
        var results = await MemberRulesSync.RefreshAsync(r.GroupId, pending, r.Machines, prune ? pruneIds : [], ct, r.Items).ConfigureAwait(false);
        foreach (var gone in group.Done.Keys.Except(r.Items.Select(Id)).ToList()) group.Done.Remove(gone);
        foreach (var res in results.Where(x => x.Outcome is RulesFileOutcome.Written or RulesFileOutcome.Unchanged))
            if (pending.FirstOrDefault(i => i.MachineId == res.MachineId && i.Profile == res.Profile) is { } item) group.Done[Id(item)] = item.Rules + "\0" + item.Meta;
        // A failed prune is tried again on the next trigger.
        if (prune && !results.Any(x => x.Outcome == RulesFileOutcome.Failed)) group.PruneDone = pruneSig;
        if (r.After is not null) await r.After(results).ConfigureAwait(false);
    }
}
