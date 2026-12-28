using System.Text.Json.Nodes;
using Mercury.Core.Agents;

namespace Mercury.Core.Schedules;

/// <summary>The job form's four fields, and the JSON the create and update routes take from them.</summary>
public sealed record ScheduleDraft(string Name, string Prompt, string Schedule, string Deliver)
{
    public static ScheduleDraft From(RoutineRow job) =>
        new(job.Name, job.Prompt, job.ScheduleText ?? job.Schedule, job.Deliver);

    public string? Problem() =>
        string.IsNullOrWhiteSpace(Prompt) ? "Give the job a prompt first."
        : string.IsNullOrWhiteSpace(Schedule) ? "Give the job a schedule first, for example “every 2h”."
        : null;

    public JsonObject CreateBody()
    {
        var body = new JsonObject { ["prompt"] = Prompt.Trim(), ["schedule"] = Schedule.Trim(), ["deliver"] = Target };
        if (Name.Trim().Length > 0) body["name"] = Name.Trim();
        return body;
    }

    /// <summary>Only the fields that differ from <paramref name="job"/>; null when nothing changed.</summary>
    public JsonObject? UpdateBody(RoutineRow job)
    {
        var before = From(job);
        var body = new JsonObject();
        if (Name.Trim() != before.Name.Trim()) body["name"] = Name.Trim();
        if (Prompt.Trim() != before.Prompt.Trim()) body["prompt"] = Prompt.Trim();
        if (Schedule.Trim() != before.Schedule.Trim()) body["schedule"] = Schedule.Trim();
        if (Target != before.Target) body["deliver"] = Target;
        return body.Count == 0 ? null : body;
    }

    private string Target => Deliver.Trim().Length == 0 ? "local" : Deliver.Trim();
}
