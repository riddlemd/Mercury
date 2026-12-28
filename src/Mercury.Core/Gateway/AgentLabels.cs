namespace Mercury.Core.Gateway;

/// <summary>One agent on one machine, as the chats panel lists it: <paramref name="MachineName"/> is the machine's own name
/// (This device's host name, not "This device"), <paramref name="Label"/> the agent's display name.</summary>
public sealed record AgentPlace(string MachineId, string MachineName, string Profile, string Label);

/// <summary>Agent names are plain ("Coder"); where an agent is shown outside its machine's section, the machine is added
/// ("Coder · Studio") only when an agent on another machine has the same name. Unique names never carry a machine.</summary>
public static class AgentLabels
{
    public const string Separator = " · ";

    /// <summary>The agent's display name, with its machine when another machine has an agent of the same name.</summary>
    public static string Distinct(string machineId, string profile, IReadOnlyList<AgentPlace> agents)
    {
        var self = agents.FirstOrDefault(a => a.MachineId == machineId && a.Profile == profile);
        if (self is null) return profile;
        return Shared(self.Label, machineId, agents) ? self.Label + Separator + self.MachineName : self.Label;
    }

    /// <summary>Another machine has an agent with the same name as this one (so anything of its, shown out of its machine's
    /// section, needs the machine).</summary>
    public static bool Shares(string machineId, string profile, IReadOnlyList<AgentPlace> agents) =>
        agents.FirstOrDefault(a => a.MachineId == machineId && a.Profile == profile) is { } self && Shared(self.Label, machineId, agents);

    /// <summary>The sender of an agent-to-agent message: its name, with the machine of the agent its handle names when the name
    /// is shared across machines. A handle may carry a connection (<c>coder-win@tower</c>); without a known handle, the name.</summary>
    public static string Sender(string name, string? handle, IReadOnlyList<AgentPlace> agents)
    {
        if (handle is not { Length: > 0 }) return name;
        var profile = handle.Split('@', 2)[0];
        if (agents.FirstOrDefault(a => a.Profile == profile) is not { } sender) return name;
        return Shared(name, sender.MachineId, agents) ? name + Separator + sender.MachineName : name;
    }

    // Compared as people read them: case and surrounding spaces don't make two names different.
    private static bool Shared(string label, string machineId, IReadOnlyList<AgentPlace> agents)
    {
        var key = label.Trim();
        return agents.Any(a => a.MachineId != machineId && string.Equals(a.Label.Trim(), key, StringComparison.OrdinalIgnoreCase));
    }
}
