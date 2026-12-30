using Mercury.Core.Updates;

namespace Mercury.Core.Gateway;

/// <summary>What the menu on a machine's header in the chats panel can do.</summary>
public enum MachineAction { Update, UpdateNow, CancelUpdate, Updating, NewChat, NewFolder, CopyUpdateCommand, CheckForUpdates, Reconnect, MachineSettings, MercuryPlugin }

/// <summary>One menu row. A row that can't run now stays listed, disabled, with <see cref="Reason"/> as its tooltip.</summary>
public sealed record MachineMenuItem(MachineAction Action, string Label, int Group, bool Enabled = true, string? Reason = null);

/// <summary>What the menu needs to know about the machine it opened on.</summary>
/// <param name="Online">Connected: its update routes and agents answer.</param>
/// <param name="CanNudge">Has a connection that is retrying on its own (so Reconnect can skip its pause): not a machine whose
/// registry entry is unusable. A refused token still retries (slowly), since a restarting gateway can refuse a good one.</param>
/// <param name="Connecting">An attempt is running now.</param>
/// <param name="HasAgent">The machine's agent list is in, so a new chat has an agent to start with.</param>
public sealed record MachineMenuContext(string Label, bool Online, bool CanNudge, bool Connecting, bool HasAgent,
    MachineVersionStatus Version, UpdateFlowState Flow)
{
    /// <summary>The Mercury plugin's row (install, update, or the installed version); null when its state isn't known.</summary>
    public Plugin.PluginMenuItem? Plugin { get; init; }

    /// <summary>The machine keeps agent folders (its folders file can be read and written): the menu offers New folder.</summary>
    public bool Folders { get; init; }

    /// <summary>Why the machine is gated (the plugin is missing, old or off), or null: a new chat waits for the plugin.</summary>
    public string? Gated { get; init; }
}

/// <summary>The machine menu's rows and which apply in which state (reference client: the machine heading's menu in
/// <c>simplified-gateway-header.tsx</c>; the update rows are Mercury's, from <c>MachineUpdate</c>).</summary>
public static class MachineActions
{
    public static IReadOnlyList<MachineMenuItem> Items(MachineMenuContext c)
    {
        var items = new List<MachineMenuItem>();
        var offline = $"{c.Label} is offline. This works again once it reconnects.";
        var (version, flow) = (c.Version, c.Flow);

        // The update, while it runs (what the header's "Updating…" says), else the one waiting.
        if (flow.Busy)
        {
            if (flow.Cancelling) items.Add(new(MachineAction.Updating, UpdateWording.Cancelling, 0, false));
            else
            {
                // Hermes pauses the update for running work: stop waiting (interrupts it), or cancel the update.
                if (flow.Forcing) items.Add(new(MachineAction.Updating, UpdateWording.Forcing, 0, false));
                else if (flow.Waiting) items.Add(new(MachineAction.UpdateNow, UpdateWording.UpdateNowMenu, 0));
                if (flow.CanCancel) items.Add(new(MachineAction.CancelUpdate, UpdateWording.CancelUpdate, 0));
                else if (!flow.Waiting) items.Add(new(MachineAction.Updating, UpdateWording.Updating, 0, false, "Cancel isn't offered now."));
            }
        }
        else if (version.CanUpdate)
            items.Add(new(MachineAction.Update, UpdateLabel(version), 0, c.Online, c.Online ? null : offline));

        items.Add(new(MachineAction.NewChat, $"New chat on {c.Label}", 1, c.Online && c.HasAgent && c.Gated is null,
            !c.Online ? offline : c.Gated ?? (c.HasAgent ? null : "Its agents haven't loaded yet.")));

        if (c.Folders && c.Online) items.Add(new(MachineAction.NewFolder, "New folder", 1));

        if (!flow.Busy)
        {
            if (version.State is VersionState.Manual or VersionState.TooOld && !string.IsNullOrWhiteSpace(version.Command))
                items.Add(new(MachineAction.CopyUpdateCommand, "Copy update command", 2));
            if (c.Online)
                items.Add(version.State == VersionState.Checking
                    ? new(MachineAction.CheckForUpdates, "Checking for updates…", 2, false)
                    : new(MachineAction.CheckForUpdates, "Check for updates", 2));
        }

        // An update's restart is the update, not a drop to repair.
        if (!c.Online && c.CanNudge && !flow.Busy)
            items.Add(new(MachineAction.Reconnect, "Reconnect", 2, !c.Connecting, c.Connecting ? "Already trying to connect." : null));

        // The plugin writes to the machine, so its row asks first in Settings › Machines (the update's pattern).
        if (c.Plugin is { } plugin)
            items.Add(!plugin.Actionable ? new(MachineAction.MercuryPlugin, plugin.Label, 2, false, "Installed and up to date.")
                : new(MachineAction.MercuryPlugin, plugin.Label, 2, c.Online, c.Online ? null : offline));

        items.Add(new(MachineAction.MachineSettings, "Machine settings", 3));
        return items;
    }

    /// <summary>"Update Hermes to v1.0.7"; a build known only as commits behind has no version to name.</summary>
    public static string UpdateLabel(MachineVersionStatus version) =>
        version.Latest is { Length: > 0 } latest ? $"Update Hermes to v{latest}" : "Update Hermes";
}
