using Mercury.Core.Agents;
using Mercury.Core.Sessions;

namespace Mercury.Core.Schedules;

/// <summary>One agent's jobs on a machine, in the order the page lists them.</summary>
public sealed record AgentJobs(ProfileInfo Agent, IReadOnlyList<RoutineRow> Jobs);

public static class ScheduleGroups
{
    /// <summary>Groups follow the machine's agent roster (agents without jobs are left out, unless <paramref name="withResults"/>
    /// names them: a one-shot job is gone once it ran, its result is not); jobs of an agent the roster lacks follow under its
    /// own name. Within a group live jobs come by next run, then paused and finished ones by name.</summary>
    public static IReadOnlyList<AgentJobs> Build(IReadOnlyList<ProfileInfo> roster, IReadOnlyDictionary<string, IReadOnlyList<RoutineRow>> jobs,
        IReadOnlySet<string>? withResults = null)
    {
        var known = roster.Select(a => a.Name).ToHashSet();
        var agents = roster.Concat(jobs.Keys.Where(k => !known.Contains(k)).Order(StringComparer.Ordinal)
            .Select(k => new ProfileInfo(k, "", k, "", false, false)));
        return [.. agents.Where(a => jobs.TryGetValue(a.Name, out var list) && list.Count > 0 || withResults?.Contains(a.Name) == true)
            .Select(a => new AgentJobs(a, Sort(jobs.GetValueOrDefault(a.Name) ?? [])))];
    }

    private static IReadOnlyList<RoutineRow> Sort(IReadOnlyList<RoutineRow> jobs)
    {
        static bool Idle(RoutineRow j) => ScheduleWording.StateOf(j) is JobState.Paused or JobState.Done;
        // An idle job's next run is not shown, so it must not order it either.
        static DateTimeOffset? Next(RoutineRow j) => Idle(j) ? null : j.NextRunAt;
        return [.. jobs.OrderBy(j => Idle(j) ? 1 : 0)
            .ThenBy(j => Next(j) is null ? 1 : 0)
            .ThenBy(j => Next(j) ?? DateTimeOffset.MinValue)
            .ThenBy(j => j.Name, StringComparer.OrdinalIgnoreCase)];
    }
}
