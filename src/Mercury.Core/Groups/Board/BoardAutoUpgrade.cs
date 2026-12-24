namespace Mercury.Core.Groups.Board;

/// <summary>
/// Which members' board watches Mercury brings up to date by itself (an Outdated watch is treated as broken): the ones whose
/// update needs nothing from the person. A member is tried once while it stays Outdated, so an update that doesn't take never loops.
/// </summary>
public static class BoardAutoUpgrade
{
    /// <summary>The members to update now. <paramref name="tried"/> holds the members already tried: one that reads up to date (or
    /// paused, failing, not set up) leaves it, so a later change is updated again; offline and unreadable members say nothing either way.</summary>
    public static IReadOnlyList<string> Due(IReadOnlyList<BoardMemberStatus> statuses, ISet<string> tried)
    {
        foreach (var s in statuses)
            if (s.State is not (BoardWatchState.Outdated or BoardWatchState.Offline or BoardWatchState.Unknown)) tried.Remove(s.Target.Key);
        return [.. statuses.Where(s => s.State == BoardWatchState.Outdated && tried.Add(s.Target.Key)).Select(s => s.Target.Key)];
    }

    /// <summary>The part of a set-up plan that can run without the person: members with writes to make, no token to paste and no
    /// account warning to confirm. Null when nothing is left (or the plan failed).</summary>
    public static BoardPlan? Usable(BoardPlan plan)
    {
        if (plan.Error is not null || plan.Removal) return null;
        var members = plan.Members.Where(m => m.Skipped is null && m.Steps.Count > 0 && m.Warnings is not { Count: > 0 }
            && m.Steps.All(s => s.Kind != BoardStepKind.SetToken)).ToList();
        return members.Count == 0 ? null : plan with { Members = members };
    }
}
