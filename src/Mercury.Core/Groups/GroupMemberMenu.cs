using System.Collections.Immutable;
using Mercury.Core.Agents;
using Mercury.Core.Sessions;

namespace Mercury.Core.Groups;

/// <summary>What the agent menu needs when it opens on a collab group's member row: the member's agent as its machine lists it,
/// or what the row itself knows when the machine has no such agent (or no machine is known at all).</summary>
public static class GroupMemberMenu
{
    /// <summary>The agent the menu acts on: the machine's own entry when there is one, else a stand-in named from the row.</summary>
    public static ProfileSessions StateFor(MemberView view, ProfileSessions? found)
    {
        if (found is not null) return found;
        var name = First(view.ProfileName, view.Member.Profile);
        var label = First(view.AgentLabel, name);
        var color = view.Color is { Length: > 0 } c ? c : ProfileInfo.FallbackColor(name);
        var info = new ProfileInfo(name, "", label, color, string.Equals(name, "default", StringComparison.OrdinalIgnoreCase), false) { Glyph = view.Glyph };
        return new ProfileSessions(info, [], ImmutableDictionary<string, SessionStatus>.Empty, 0, false, null, false, null);
    }

    /// <summary>The menu's context for a member row. <paramref name="connected"/> is the member's machine answering agent calls now;
    /// <paramref name="found"/> is the agent's entry in that machine's list, null when there is none.</summary>
    public static AgentMenuContext Context(MemberView view, ProfileSessions? found, bool isLocal, bool connected, bool chatFolders)
    {
        var state = StateFor(view, found);
        var machine = First(view.HostLabel, view.Member.Machine, "an unknown machine");
        return new AgentMenuContext(state.Profile.Label, machine, state.Profile.IsDefault, isLocal, connected, state.Profile.Home,
            Expanded: false, OtherExpanded: 0, Searching: false, ChatFolders: chatFolders && found is not null,
            Source: AgentMenuSource.GroupMember, Found: found is not null);
    }

    private static string First(params string?[] options) => options.FirstOrDefault(o => !string.IsNullOrWhiteSpace(o))?.Trim() ?? "";
}
