using Mercury.Core.Gateway;
using Mercury.Core.Sessions;

namespace Mercury.App;

/// <summary>The agent header a right-click opened the actions menu on, as the panel saw it at that moment.</summary>
/// <param name="Key">The agent's key in the panel's saved state (bare on this device, <c>gateway/profile</c> on a remote).</param>
/// <param name="Expanded">Its card showed its chats.</param>
/// <param name="OtherOpenKeys">The keys of this machine's other agents whose cards showed chats.</param>
/// <param name="Searching">The panel's search was on.</param>
public sealed record AgentMenuTarget(GatewayHost Host, ProfileSessions State, string Key, bool Expanded, IReadOnlyList<string> OtherOpenKeys, bool Searching, bool ChatFolders = false);
