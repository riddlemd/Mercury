using Mercury.Core.Tabs;

namespace Mercury.Core.Agents;

/// <summary>What a right-click on an agent's header in the chats panel can do.</summary>
public enum AgentMenuAction
{
    NewChat, OpenSettings, EditInstructions, ModelAndReasoning, Rename, Color, Duplicate,
    ToggleChats, CollapseOthers, CopyPath, Delete, NewFolder,
}

/// <summary>One menu row. A row that can't run now stays listed, disabled, with <see cref="Reason"/> as its tooltip.</summary>
public sealed record AgentMenuItem(AgentMenuAction Action, string Label, int Group, bool Enabled, string? Reason = null)
{
    public bool Danger => Action == AgentMenuAction.Delete;
}

/// <summary>Where the menu was opened from. The chats panel's machine list owns the agent's card; a collab group's member row does not.</summary>
public enum AgentMenuSource { MachineList, GroupMember }

/// <summary>What the menu needs to know about the agent it opened on.</summary>
/// <param name="Online">Its machine is connected and can take agent calls.</param>
/// <param name="Path">The agent's folder on its machine.</param>
/// <param name="Expanded">Its card shows its chats now.</param>
/// <param name="OtherExpanded">Other agents of the same machine whose cards show chats.</param>
/// <param name="Searching">The panel's search is on, which opens every card.</param>
/// <param name="ChatFolders">Its machine's chat folders file can be read and written, so the menu offers New folder.</param>
/// <param name="Source">Where it opened. Expand/Collapse chats and Collapse other agents fold cards in the machine list, which a
/// group row isn't part of: folding a card the person isn't looking at reads as "nothing happened", so those rows are left out there.
/// New folder too: its name box opens in the agent's card in the machine list, which may be scrolled away or folded.</param>
/// <param name="Found">The agent is in its machine's list. False for a group member whose agent Mercury can't find.</param>
public sealed record AgentMenuContext(string Label, string Machine, bool IsDefault, bool IsLocal, bool Online, string? Path,
    bool Expanded, int OtherExpanded, bool Searching, bool ChatFolders = false,
    AgentMenuSource Source = AgentMenuSource.MachineList, bool Found = true);

/// <summary>The agent right-click menu's rows and the rules for which can run (reference client: the agent row's menu).</summary>
public static class AgentMenu
{
    public static IReadOnlyList<AgentMenuItem> Items(AgentMenuContext c)
    {
        var offline = !c.Online ? $"{c.Machine} is offline. This works again once it reconnects."
            : !c.Found ? $"{c.Label} isn't on {c.Machine} (agent not found)." : null;
        var runs = c.Online && c.Found;
        var searching = c.Searching ? "A search is open and shows every agent's chats. Clear it to fold them." : null;
        var pane = c.Source == AgentMenuSource.MachineList;
        return
        [
            new(AgentMenuAction.NewChat, "New chat", 0, runs, offline),
            .. (IEnumerable<AgentMenuItem>)(c.ChatFolders && runs && pane ? [new(AgentMenuAction.NewFolder, "New folder", 0, true)] : []),
            new(AgentMenuAction.OpenSettings, "Agent settings", 1, runs, offline),
            new(AgentMenuAction.EditInstructions, "Edit instructions…", 1, runs, offline),
            new(AgentMenuAction.ModelAndReasoning, "Model & reasoning…", 1, runs, offline),
            new(AgentMenuAction.Rename, "Rename…", 2, runs, offline),
            new(AgentMenuAction.Color, "Color", 2, runs, offline),
            new(AgentMenuAction.Duplicate, "Duplicate…", 2, runs, offline),
            .. (IEnumerable<AgentMenuItem>)(pane ?
            [
                new(AgentMenuAction.ToggleChats, c.Expanded ? "Collapse chats" : "Expand chats", 3, searching is null, searching),
                new(AgentMenuAction.CollapseOthers, "Collapse other agents", 3, searching is null && c.OtherExpanded > 0,
                    searching ?? (c.OtherExpanded > 0 ? null : "The other agents are already collapsed.")),
            ] : []),
            new(AgentMenuAction.CopyPath, "Copy agent folder path", 4, c.IsLocal && !string.IsNullOrEmpty(c.Path),
                !c.IsLocal ? $"The folder is on {c.Machine}, not on this device." : string.IsNullOrEmpty(c.Path) ? "The folder isn't known yet." : null),
            new(AgentMenuAction.Delete, "Delete agent…", 5, runs && !c.IsDefault,
                c.IsDefault ? "The default agent can't be deleted." : offline),
        ];
    }

    /// <summary>Why <paramref name="typed"/> can't be this agent's new name, as the agent page's Name row says it; null when it can.
    /// The default agent only changes its display name, so any non-empty text goes; others take an id.</summary>
    public static string? RenameProblem(string typed, bool isDefault, string machine, IEnumerable<string> existing)
    {
        var next = typed.Trim();
        if (isDefault) return next.Length == 0 ? "Name is required." : null;
        if (AgentNames.Problem(next) is { } problem) return problem;
        return existing.Contains(next) ? $"An agent named “{next}” already exists on {machine}." : null;
    }
}

/// <summary>Deleting an agent from the chats panel: the wording and what follows the gateway's answer.</summary>
public static class AgentDeletion
{
    /// <summary>What <c>DELETE /api/profiles/&lt;name&gt;</c> removes (Hermes <c>delete_profile</c>: config, keys, memories,
    /// sessions, skills, cron jobs, its folder and command alias; a running gateway for it is stopped).</summary>
    public static string Warning(string label, string machine, bool local = false) =>
        $"This permanently deletes “{label}” on {(local ? "this device" : machine)}: its folder with its settings, API keys, memory, chats, skills and routines. " +
        "If its gateway is running it is stopped. This can't be undone.";

    /// <summary>
    /// Deletes the agent on its machine. Only once the gateway has done it: its tabs close (their chats are gone, so they
    /// are not offered for reopening), the Agents page stops pointing at it, and <paramref name="refresh"/> re-reads the lists.
    /// A refused delete changes nothing.
    /// </summary>
    public static async Task RunAsync(AgentsClient client, TabStore tabs, AgentsPageState page, string gateway, string name, Func<Task> refresh)
    {
        // This device's per-agent routes need the agent's home, which the client learns from a list.
        await client.ListAsync().ConfigureAwait(false);
        await client.DeleteAsync(name).ConfigureAwait(false);
        tabs.CloseAgent(gateway, name);
        page.AgentGone(gateway, name);
        await refresh().ConfigureAwait(false);
    }
}

/// <summary>Renaming an agent from the chats panel.</summary>
public static class AgentRenaming
{
    /// <summary>Renames on the agent's machine; then (for an id change) its tabs and the agent page follow it.
    /// Returns the tabs that changed, whose chats reconnect under the new id. The default agent only gets a new display name.</summary>
    public static async Task<IReadOnlyList<Guid>> RunAsync(AgentsClient client, TabStore tabs, AgentsPageState page, string gateway, string from, string to, bool isDefault)
    {
        await client.ListAsync().ConfigureAwait(false);
        await client.RenameAsync(from, to).ConfigureAwait(false);
        if (isDefault) return [];
        var changed = tabs.RenameAgent(gateway, from, to);
        page.AgentRenamed(gateway, from, to);
        return changed;
    }
}
