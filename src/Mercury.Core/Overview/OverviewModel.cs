using Mercury.Core.Agents;
using Mercury.Core.Chat;
using Mercury.Core.ChatItems;
using Mercury.Core.Schedules;

namespace Mercury.Core.Overview;

public enum OverviewStatus { Idle, Working, WaitingOnYou }

/// <summary>The wording of the Overview tab, after Hermes desktop's <c>overview-pane.tsx</c>.</summary>
public static class OverviewCopy
{
    public const string Title = "Overview";
    public const string NeedsYou = "Needs you";
    public const string Schedules = "Schedules";
    public const string Items = "Items";
    public const string SchedulesEmpty = "No schedules for this agent";
    public const string SchedulesLoading = "Loading…";
    public const string ItemsEmpty = "Files from this chat show up here";
    public const string OpenSchedules = "Open Schedules";
    public const string Review = "Review";
}

/// <summary>What the tab shows and in which order: the agent's status word and which sections are drawn.</summary>
public static class OverviewPlan
{
    /// <summary>Waiting on the person beats working: a turn that has stopped for an approval is not making progress.</summary>
    public static OverviewStatus StatusOf(bool busy, int pendingPrompts) =>
        pendingPrompts > 0 ? OverviewStatus.WaitingOnYou : busy ? OverviewStatus.Working : OverviewStatus.Idle;

    public static string Word(OverviewStatus status) => status switch
    {
        OverviewStatus.WaitingOnYou => "Waiting on you",
        OverviewStatus.Working => "Working",
        _ => "Idle",
    };

    /// <summary>The machine's name under the agent's, or null for this device: "This device" is noise on the machine you are at.</summary>
    public static string? MachineLine(bool isLocal, string machine) => isLocal ? null : machine;

    /// <summary>The <c>data-section</c> ids in drawing order; "needs" only while something waits.</summary>
    public static IReadOnlyList<string> Sections(int needs) =>
        needs > 0 ? ["agent", "needs", "schedules", "items"] : ["agent", "schedules", "items"];
}

/// <summary>One thing the chat is waiting on the person for.</summary>
/// <param name="PromptId">The id the card in the transcript carries (<c>data-prompt</c>).</param>
public sealed record NeedRow(string PromptId, string Label, string Text);

public static class OverviewNeeds
{
    public static IReadOnlyList<NeedRow> Rows(IEnumerable<PendingPrompt> prompts) =>
        [.. prompts.Select(p => p.Kind switch
        {
            PromptKind.Approval => new NeedRow(p.Id, "Approval", First(p.Description, p.Command) ?? "Approval needed"),
            PromptKind.Secret => new NeedRow(p.Id, p.Secret == SecretAsk.OneTimeCode ? "Code" : "Password", p.SecretTitle),
            _ => new NeedRow(p.Id, "Question", First(p.Questions.FirstOrDefault()?.Question) ?? "A question needs your answer"),
        })];

    private static string? First(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
}

public enum ItemFilter { All, Files, Links, Images }

public sealed record ItemChip(ItemFilter Filter, string Label, int Count);

public sealed record OverviewItemRow(string Id, ChatItem Item, ItemFilter Kind, string Title, string Tag);

/// <summary>The Items section: filter chips for the kinds the chat holds, and the rows they select.</summary>
public static class OverviewItems
{
    private static readonly ItemFilter[] s_order = [ItemFilter.Files, ItemFilter.Links, ItemFilter.Images];

    public static string Label(ItemFilter filter) => filter switch
    {
        ItemFilter.Files => "Files",
        ItemFilter.Links => "Links",
        ItemFilter.Images => "Images",
        _ => "All",
    };

    public static int Count(ChatItemsSnapshot snapshot, ItemFilter filter) => filter switch
    {
        ItemFilter.Files => snapshot.Files.Count(f => f.Kind != ChatItemKind.Image),
        ItemFilter.Images => snapshot.Files.Count(f => f.Kind == ChatItemKind.Image),
        ItemFilter.Links => snapshot.Links.Count,
        _ => snapshot.Files.Count + snapshot.Links.Count,
    };

    /// <summary>All, then each kind the chat has. No chips for an empty chat.</summary>
    public static IReadOnlyList<ItemChip> Chips(ChatItemsSnapshot snapshot)
    {
        var all = Count(snapshot, ItemFilter.All);
        if (all == 0) return [];
        return [new(ItemFilter.All, Label(ItemFilter.All), all),
            .. s_order.Where(f => Count(snapshot, f) > 0).Select(f => new ItemChip(f, Label(f), Count(snapshot, f)))];
    }

    /// <summary>The chosen chip, or All once its kind is gone (items change as the chat goes on).</summary>
    public static ItemFilter Effective(ChatItemsSnapshot snapshot, ItemFilter chosen) =>
        chosen == ItemFilter.All || Count(snapshot, chosen) == 0 ? ItemFilter.All : chosen;

    public static IReadOnlyList<OverviewItemRow> Rows(ChatItemsSnapshot snapshot, ItemFilter chosen)
    {
        var filter = Effective(snapshot, chosen);
        return [.. snapshot.Files.Concat(snapshot.Links)
            .Select(i => (Item: i, Kind: KindOf(i)))
            .Where(x => filter == ItemFilter.All || x.Kind == filter)
            .OrderByDescending(x => x.Item.Time)
            .Select(x => new OverviewItemRow(x.Item.Id, x.Item, x.Kind,
                x.Kind == ItemFilter.Links ? ChatItemLabels.SlugTitle(x.Item.Value) : x.Item.Label,
                ChatItemLabels.TypeTag(x.Item).ToUpperInvariant()))];
    }

    private static ItemFilter KindOf(ChatItem item) => item.Kind switch
    {
        ChatItemKind.Link => ItemFilter.Links,
        ChatItemKind.Image => ItemFilter.Images,
        _ => ItemFilter.Files,
    };
}

public enum SchedulePhase { Loading, Unavailable, Empty, Rows }

/// <param name="ToggleAction">The cron action the switch sends: pause for a running job, resume for a paused one.</param>
public sealed record ScheduleRow(string Id, string Name, string When, bool Paused, bool Failing, bool CanToggle, string ToggleAction, string ToggleLabel);

public sealed record ScheduleSection(SchedulePhase Phase, IReadOnlyList<ScheduleRow> Rows, string? Note);

/// <summary>The Schedules section: this agent's jobs from the Schedules page's own source, in the page's words.</summary>
public static class OverviewSchedules
{
    public static ScheduleRow Row(RoutineRow job, DateTimeOffset now)
    {
        var state = ScheduleWording.StateOf(job);
        var next = ScheduleWording.NextRun(job, now);
        var when = state switch
        {
            JobState.Paused => "Paused",
            JobState.Done => "Done",
            _ => (next.Length > 0 ? $"Next {next}" : job.Schedule) + (state == JobState.Failing ? " · last run failed" : ""),
        };
        var name = ScheduleWording.DisplayName(job);
        var paused = state == JobState.Paused;
        return new ScheduleRow(job.Id, name, when, paused, state == JobState.Failing, ScheduleWording.CanToggle(job),
            paused ? "resume" : "pause", $"{(paused ? "Resume" : "Pause")} {name}");
    }

    /// <summary>A machine that can't answer gets one short note naming it; the reason stays in the log, not on the page.</summary>
    public static ScheduleSection Describe(bool online, bool loaded, bool failed, IReadOnlyList<RoutineRow> jobs, string machine, DateTimeOffset now)
    {
        if (!online) return new(SchedulePhase.Unavailable, [], $"Schedules aren't available while {machine} is offline");
        if (failed) return new(SchedulePhase.Unavailable, [], $"Couldn't read schedules from {machine}");
        if (!loaded) return new(SchedulePhase.Loading, [], OverviewCopy.SchedulesLoading);
        if (jobs.Count == 0) return new(SchedulePhase.Empty, [], OverviewCopy.SchedulesEmpty);
        return new(SchedulePhase.Rows, [.. jobs.Select(j => Row(j, now))], null);
    }
}
