using Mercury.Core.Agents;

namespace Mercury.Core.Schedules;

/// <summary>What a job's chip says; the order of the checks in <see cref="ScheduleWording.StateOf"/> is the priority.</summary>
public enum JobState { Scheduled, Paused, Failing, Done }

/// <summary>The words the Scheduled jobs page shows for a job: state chip, next and last run, what it allows.</summary>
public static class ScheduleWording
{
    public static JobState StateOf(RoutineRow job) =>
        job.State == "completed" ? JobState.Done
        : job.Paused ? JobState.Paused
        : job.Failing ? JobState.Failing
        : JobState.Scheduled;

    public static string Label(JobState state) => state switch
    {
        JobState.Paused => "Paused",
        JobState.Failing => "Failing",
        JobState.Done => "Done",
        _ => "Scheduled",
    };

    /// <summary>The chip's hover text: why a job is failing.</summary>
    public static string? Title(RoutineRow job) =>
        StateOf(job) == JobState.Failing ? (string.IsNullOrWhiteSpace(job.LastError) ? "The last run failed." : job.LastError) : null;

    /// <summary>"in 2h" / "5m ago": the coarsest whole unit, so a row never flickers between "in 2h 3m" and "in 2h 2m".</summary>
    public static string Relative(DateTimeOffset when, DateTimeOffset now)
    {
        var span = when - now;
        var seconds = (long)Math.Abs(span.TotalSeconds);
        if (seconds < 60) return span > TimeSpan.Zero ? "in <1m" : "just now";
        var text = seconds < 3600 ? $"{seconds / 60}m" : seconds < 86400 ? $"{seconds / 3600}h" : $"{seconds / 86400}d";
        return span > TimeSpan.Zero ? $"in {text}" : $"{text} ago";
    }

    /// <summary>Empty unless the job is going to run: a paused or finished job has no next run to show.</summary>
    public static string NextRun(RoutineRow job, DateTimeOffset now) =>
        StateOf(job) is JobState.Scheduled or JobState.Failing && job.NextRunAt is { } next ? Relative(next, now) : "";

    public static string LastRun(RoutineRow job, DateTimeOffset now) =>
        job.LastRunAt is not { } last ? "never run"
        : $"{Relative(last, now)}{(job.LastStatus switch { "ok" => " · ok", "error" => " · failed", _ => "" })}";

    /// <summary>A script job has no prompt to edit; it can still be paused, run and deleted.</summary>
    public static bool CanEdit(RoutineRow job) => !job.NoAgent;

    public static bool CanToggle(RoutineRow job) => StateOf(job) != JobState.Done;
}
