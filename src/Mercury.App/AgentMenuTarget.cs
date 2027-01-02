using Mercury.Core.Gateway;
using Mercury.Core.Groups;
using Mercury.Core.Sessions;

namespace Mercury.App;

/// <summary>The agent header a right-click opened the actions menu on, as the panel saw it at that moment.</summary>
/// <param name="Key">The agent's key in the panel's saved state (bare on this device, <c>gateway/profile</c> on a remote).</param>
/// <param name="Expanded">Its card showed its chats.</param>
/// <param name="OtherOpenKeys">The keys of this machine's other agents whose cards showed chats.</param>
/// <param name="Searching">The panel's search was on.</param>
/// <param name="Host">The agent's machine; null for a collab group member whose machine Mercury doesn't know.</param>
/// <param name="Member">Set when a collab group's member row opened the menu; <paramref name="State"/> is then the machine's entry for the agent,
/// or a stand-in built from the row when <paramref name="Found"/> is false.</param>
public sealed record AgentMenuTarget(GatewayHost? Host, ProfileSessions State, string Key, bool Expanded, IReadOnlyList<string> OtherOpenKeys, bool Searching, bool ChatFolders = false,
    MemberView? Member = null, bool Found = true);
