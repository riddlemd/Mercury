namespace Mercury.Core.Updates;

/// <summary>The words of the update UI. Copied from Hermes desktop's <c>machine-version-copy.ts</c> (version lines, badges,
/// confirm), <c>en_update_wait.ts</c> (waiting, cancelling), <c>en.ts</c> <c>updates.applyStatus</c> (restarting, failed,
/// owed steps) and <c>en_update_channel.ts</c> (channels); the "too old" and "Couldn't check" lines are Mercury's own.</summary>
public static class UpdateWording
{
    public const string Checking = "Checking version…";
    public const string Unknown = "Version unknown";
    public const string UpToDate = "Up to date";
    public const string UpdateAvailable = "Update available";
    public const string Update = "Update";
    public const string UpdateHermes = "Update Hermes";
    public const string Updating = "Updating…";
    public const string Started = "Update started";
    public const string Starting = "Starting update…";
    public const string HeaderRestarting = "Restarting…";
    public const string WaitBody = "Live work is never interrupted. The update will continue automatically once these finish.";
    public const string WaitTitle = "Waiting for active work to finish";
    public const string NeedsAnswer = "Needs your answer";
    public const string UpdateNow = "Update now";
    public const string UpdateNowMenu = "Update now (stop waiting)";
    public const string ForceConfirmTitle = "Stop active work and update now?";
    public const string ForceConfirmAction = "Stop & update now";
    public const string KeepWaiting = "Keep waiting";
    public const string Forcing = "Stopping active work…";
    public const string ForceFailed = "Could not stop the wait; the update carries on.";
    public const string Unconfirmed = "Hermes didn’t answer for a while. Mercury will check the result once the machine is back.";
    public const string Failed = "Couldn’t update this machine";
    public const string ConfirmDescription = "Hermes updates and restarts on this machine. Chats running on it stop until it is back.";
    public const string CancelUpdate = "Cancel update";
    public const string Cancelling = "Cancelling…";
    public const string TimedOut = "the machine didn't answer in time";

    public const string CancelUnavailable = "The update has already started applying and can no longer be cancelled.";
    public const string Restarting = "Hermes restarting to load the update…";
    public const string NoReturn = "Hermes didn’t come back online. The update may not have completed — check the machine.";
    public const string UpdateFailed = "Hermes update failed.";
    public const string Cancelled = "Update cancelled.";
    public const string Keep = "Cancel";
    public const string ChannelTitle = "Update channel";
    public const string ChannelNote = "Stable installs published releases only. Canary tracks nightly preview builds. Every commit follows the main branch as changes land.";
    public const string ChannelFailed = "Could not change the update channel";
    public const string StableConfirmTitle = "Switch to stable releases?";
    public const string StableConfirmBody = "Hermes will move to the latest published release, which can be older than the code you run now. Data written by newer code may not read correctly, so back it up first.";
    public const string StableConfirm = "Switch to stable";

    public static string Version(string version) => $"v{version}";

    public static string AvailableMove(string from, string to) => $"Update available (v{from} → v{to})";

    // The local machine is named "This device" in the panel; mid-sentence it reads "this device".
    private static string Named(string machine) => machine == "This device" ? "this device" : machine;

    public static string ConfirmTitle(string machine) => $"Update {Named(machine)}?";

    public static string CheckFailed(string reason) => $"Couldn’t check: {reason}";

    public static string Waiting(int count, bool chats) =>
        chats ? (count == 1 ? "Waiting for 1 running chat…" : $"Waiting for {count} running chats…")
              : (count == 1 ? "Waiting for 1 running task…" : $"Waiting for {count} running tasks…");

    /// <summary>Hermes desktop's <c>forceConfirmBody</c>.</summary>
    public static string ForceConfirmBody(int count) => count == 1
        ? "This interrupts 1 running task so the backend can restart immediately."
        : $"This interrupts {count} running tasks so the backend can restart immediately.";

    /// <summary>Hermes desktop's <c>waitingCountdown</c> over <c>formatWaitDuration</c>.</summary>
    public static string WaitCountdown(int seconds) => $"Waiting window: {Duration(seconds)} left";

    /// <summary>Hermes desktop's <c>formatWaitDuration</c>: 45s, 25m, 1h 15m.</summary>
    public static string Duration(int seconds)
    {
        var total = Math.Max(0, seconds);
        if (total < 60) return $"{total}s";
        var minutes = total / 60;
        if (minutes < 60) return $"{minutes}m";
        var hours = minutes / 60;
        return minutes % 60 > 0 ? $"{hours}h {minutes % 60}m" : $"{hours}h";
    }

    /// <summary>Hermes desktop's <c>kindFallbackLabel</c>.</summary>
    public static string KindLabel(string kind) => kind switch
    {
        "chat" or "managed" or "session" => "Active chat",
        "cron" => "Scheduled task",
        "delegation" => "Subagent",
        "process" => "Background command",
        _ => "Active task",
    };

    /// <summary>The machine header's state text and the dot's tooltip while an update runs.</summary>
    public static string HeaderState(UpdateFlowState flow) =>
        flow.Waiting ? HeaderWaiting(flow.Running)
        : flow.Phase == UpdatePhase.Reconnecting ? HeaderRestarting
        : Updating;

    /// <summary>The header's short form of the wait (Hermes desktop's <c>pillHint</c>, "waiting · 3"): the sidebar header has no room for a sentence.</summary>
    public static string HeaderWaiting(int count) => count > 0 ? $"Waiting · {count}" : "Waiting";

    /// <summary>Hermes desktop's <c>pillTooltip</c>.</summary>
    public static string WaitSummary(int count) => count switch { <= 0 => "Update waiting on active work", 1 => "Update waiting on 1 active task", _ => $"Update waiting on {count} active tasks" };

    /// <summary>The header's tooltip while Hermes waits: what it waits for, one unit per line.</summary>
    public static string WaitTooltip(UpdateFlowState flow)
    {
        var lines = flow.WaitUnits.Select(u => $"{u.Label} ({KindLabel(u.Kind)}{(u.WaitingForUser ? $", {NeedsAnswer.ToLowerInvariant()}" : "")})").ToList();
        var head = flow.WaitRemainingSeconds is { } s ? $"{WaitSummary(flow.Running)}. {WaitCountdown(s)}" : WaitSummary(flow.Running);
        return lines.Count == 0 ? head : head + "\n" + string.Join("\n", lines);
    }

    /// <summary>"Updated to v1.0.7, with warnings".</summary>
    public static string UpdatedWithWarnings(string? version) => version is null ? "Updated, with warnings" : $"Updated to v{version}, with warnings";

    /// <summary>One receipt step that did not go well, in words: the parked local change reads as what happened to it.</summary>
    public static string StepNote(ReceiptStep step)
    {
        var detail = step.Detail?.Trim();
        if (step.Name == "local_changes_stash")
        {
            // The updater records "parked: <stash ref> (<why>)".
            var body = detail is not null && detail.StartsWith("parked:", StringComparison.Ordinal) ? detail["parked:".Length..].Trim() : detail;
            if (string.IsNullOrEmpty(body)) return "a local change was set aside";
            var open = body.IndexOf(" (", StringComparison.Ordinal);
            var reference = open < 0 ? body : body[..open];
            var why = open < 0 || !body.EndsWith(')') ? null : body[(open + 2)..^1];
            return why is null ? $"a local change was set aside, stash {reference}" : $"a local change was set aside: {why}, stash {reference}";
        }
        var name = step.Name.Replace('_', ' ');
        return string.IsNullOrEmpty(detail) ? name : $"{name}: {detail}";
    }

    public static string Owed(string steps) => $"Updated, but still owed: {steps}. Re-run `hermes update` on the machine to finish them.";

    /// <summary>The dot's tooltip on a machine with an update waiting.</summary>
    public static string AvailableTooltip(string? current, string? latest, int? behind)
    {
        var cur = current is null ? "" : $"{current} → ";
        var to = latest ?? (behind is > 0 ? $"{behind} newer commit{(behind == 1 ? "" : "s")}" : "a newer build");
        return $"Hermes update available: {cur}{to}";
    }

    public static string TooOld(string machine, string feature, string minimum) =>
        $"Hermes on {Named(machine)} is too old for {feature}; update to ≥ {minimum}";

    public static string ChannelLabel(string channel) => channel switch
    {
        "stable" => "Stable releases",
        "canary" => "Canary",
        "main" => "Every commit",
        _ => channel,
    };
}
