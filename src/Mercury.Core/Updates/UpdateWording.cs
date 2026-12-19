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
    public const string Updating = "Updating…";
    public const string Started = "Update started";
    public const string Failed = "Couldn’t update this machine";
    public const string ConfirmDescription = "Hermes updates and restarts on this machine. Chats running on it stop until it is back.";
    public const string CancelUpdate = "Cancel update";
    public const string Cancelling = "Cancelling…";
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
