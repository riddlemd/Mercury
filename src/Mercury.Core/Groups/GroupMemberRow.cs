namespace Mercury.Core.Groups;

/// <summary>One member as the left pane's open group lists it: the agent's name over the machine it runs on.</summary>
public sealed record GroupMemberRow(MemberView View)
{
    /// <summary>The agent's name; an unresolved member has no agent label yet, so its profile (then its reach) stands in.</summary>
    public string Name => First(View.AgentLabel, View.Member.Profile, View.Member.Label);

    /// <summary>The machine's label when Mercury knows it, else what the group file says.</summary>
    public string Machine => First(View.HostLabel, View.Member.Machine, "Unknown machine");

    /// <summary>Only what differs from a healthy idle member is said: the row stays quiet when all is well.</summary>
    public string StateWord => View.State switch
    {
        MemberState.Idle => "",
        MemberState.Working => "Working",
        _ => "Offline",
    };

    /// <summary>Anything Mercury can't reach is dimmed, with the state also in words so colour is never the only cue.</summary>
    public bool Dimmed => !View.Online;

    public string Dot => View.Dot;

    public string Tooltip => $"{Name} on {Machine} · {View.StateText}";

    /// <summary>The same sentence for screen readers.</summary>
    public string Label => Tooltip;

    /// <summary>A Bot Chat can open only on a machine Mercury is connected to, for an agent it found there.</summary>
    public bool CanOpen => View.Online && View.HostId is not null && View.ProfileName is not null;

    /// <summary>The one-line note shown when a click can't open anything.</summary>
    public string CannotOpenNote => $"{Name} isn't connected, so its chat can't open.";

    private static string First(params string?[] options) => options.FirstOrDefault(o => !string.IsNullOrWhiteSpace(o))?.Trim() ?? "";
}

/// <summary>What a search does to one group in the left pane.</summary>
public sealed record GroupSearchResult(bool Shown, bool ForceOpen, IReadOnlyList<MemberView> Members);

public static class GroupSearch
{
    /// <summary>A group whose own name matches shows all its members and keeps the person's open state; one that matches only
    /// through members opens and lists just those, as a chat folder does for its matching chats.</summary>
    public static GroupSearchResult Of(string groupName, IReadOnlyList<MemberView> members, string filter)
    {
        if (Has(groupName, filter)) return new(true, false, members);
        var hits = members.Where(m => { var row = new GroupMemberRow(m); return Has(row.Name, filter) || Has(row.Machine, filter) || Has(m.Member.Label, filter); }).ToList();
        return new(hits.Count > 0, hits.Count > 0, hits);
    }

    private static bool Has(string text, string filter) => text.Contains(filter, StringComparison.CurrentCultureIgnoreCase);
}
