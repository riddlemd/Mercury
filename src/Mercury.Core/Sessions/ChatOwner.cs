using Mercury.Core.Tabs;

namespace Mercury.Core.Sessions;

/// <summary>
/// The agent (profile) a chat belongs to, as the tab's orb and the footer show it: the same name, colour and
/// initial as the agent's card, and the machine it lives on. Resolved from the last roster the machine reported,
/// so a machine that has since gone offline still resolves.
/// </summary>
public sealed record ChatOwner(string Profile, string Label, string Color, string Initial, string MachineLabel, bool IsRemote)
{
    /// <summary>The owner of <paramref name="chat"/> among <paramref name="roster"/> (its machine's agents); null for no
    /// chat yet, no roster yet or a profile the roster doesn't list (the tab then shows no orb rather than a guess).</summary>
    public static ChatOwner? Resolve(SessionRef? chat, IReadOnlyList<ProfileInfo>? roster, string machineLabel, bool isRemote)
    {
        if (chat is null || roster?.FirstOrDefault(p => p.Name == chat.Profile) is not { } profile) return null;
        var label = profile.Label;
        var color = profile.Color is { Length: > 0 } c ? c : ProfileInfo.FallbackColor(profile.Name);
        var initial = label.Length > 0 ? char.ToUpperInvariant(label[0]).ToString() : "?";
        return new ChatOwner(profile.Name, label, color, initial, machineLabel, isRemote);
    }

    /// <summary>"Title — Agent on Machine" (the machine only when remote: the footer names it for every chat, and "on
    /// This device" is noise); the plain title with no owner. A Bot Chat keeps its "Agent · Bot Chat" wording.</summary>
    public static string TabTooltip(string title, ChatOwner? owner)
    {
        if (owner is null || BotChat.IsTitle(title)) return BotChat.TabTooltip(title, owner?.Label);
        return owner.IsRemote ? $"{title} — {owner.Label} on {owner.MachineLabel}" : $"{title} — {owner.Label}";
    }
}
