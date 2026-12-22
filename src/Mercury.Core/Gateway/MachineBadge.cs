namespace Mercury.Core.Gateway;

/// <summary>The footer's machine item for the active chat: the machine's name as the chats panel's group header shows
/// it, its connection state (the header's dot), and a tooltip naming machine and agent.</summary>
public sealed record MachineBadge(string Name, string State, string Tooltip)
{
    public const string Online = "online";
    public const string Connecting = "connecting";
    public const string Offline = "offline";

    /// <summary>The badge for a chat on <paramref name="host"/> with <paramref name="profile"/>; null when the chat's
    /// machine isn't known (no chat open).</summary>
    /// <paramref name="machineName"/> is the machine's own name (This device's host name), shown instead of the panel label
    /// so the footer reads the same machine name as tabs and cards do.
    public static MachineBadge? For(GatewayHost? host, string profile, string? machineName = null)
    {
        if (host is null) return null;
        var state = host switch
        {
            { Problem: not null } => Offline,
            // Dropped after being connected (sleep, network): reconnecting, unless its token was refused.
            { Chats.Catalog: not null, Service: { State: not GatewayState.Connected, AuthRejected: true } } => Offline,
            { Chats.Catalog: not null, Service: { State: not GatewayState.Connected } } => Connecting,
            { Chats.Catalog: not null } => Online,
            { Service.State: GatewayState.Failed or GatewayState.Disconnected } when !host.IsLocal => Offline,
            { IsLocal: false } => Connecting,
            _ => Online,
        };
        var agent = host.Chats?.Catalog?.Find(profile)?.Profile.Label ?? profile;
        var name = machineName is { Length: > 0 } own ? own : host.Label;
        return new MachineBadge(name, state, $"{name} · {agent}");
    }
}
