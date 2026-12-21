namespace Mercury.Core.Groups;

/// <summary>One member's rendered rules for one group, on the machine and profile that reads them.</summary>
public sealed record RulesEntry(string Group, string Member, string MachineId, string Profile, string Rules);

/// <summary>A warning shown in Group settings › Rules, naming the member it is about.</summary>
public sealed record RulesWarning(string Member, string Text);

/// <summary>
/// Whether a member's rules fit what the Mercury plugin can serve (<c>plugins/mercury/rules.py</c>): Hermes skips a prompt section
/// longer than 4,000 characters, so the plugin cuts one group's rules past about <see cref="MemberLimit"/>, and all of one profile's
/// groups share two sections within <see cref="TotalChars"/>, so groups past that are left out.
/// </summary>
public static class RulesBudget
{
    /// <summary>One group's rules longer than this are cut by the plugin (its section, heading and lead stay under 4,000).</summary>
    public const int MemberLimit = 3800;

    /// <summary>The plugin's budget for both sections together (rules.py <c>TOTAL_CHARS</c>).</summary>
    public const int TotalChars = 7700;

    /// <summary>The line each section starts with (rules.py <c>LEAD</c>).</summary>
    public const string Lead = "Rules of the collaboration groups you belong to (kept by Mercury). Each applies to your work in that group.";

    // What one group takes in a section: its heading, its rules and the blank line after it, as the plugin packs it.
    private static int Cost(RulesEntry e) => $"### {e.Group}\n\n".Length + e.Rules.Length + 2;

    /// <summary>The warnings for <paramref name="group"/>'s members: rules that would be cut, and a profile whose groups together (across
    /// <paramref name="all"/> store groups, same machine and profile) don't fit.</summary>
    public static IReadOnlyList<RulesWarning> Check(IReadOnlyList<RulesEntry> group, IReadOnlyList<RulesEntry> all)
    {
        var warnings = new List<RulesWarning>();
        foreach (var e in group)
        {
            if (e.Rules.Length > MemberLimit)
                warnings.Add(new(e.Member, $"Would be cut for {e.Member}: its rules are {e.Rules.Length:N0} characters and about {MemberLimit:N0} fit."));
            var shared = all.Where(o => o.MachineId == e.MachineId && o.Profile.Equals(e.Profile, StringComparison.OrdinalIgnoreCase)).ToList();
            if (shared.Count < 2) continue;
            var total = shared.Sum(Cost) + 2 * (Lead.Length + 2);
            if (total > TotalChars)
                warnings.Add(new(e.Member, $"{e.Member}'s groups don't fit together ({string.Join(", ", shared.Select(s => s.Group).Order(StringComparer.OrdinalIgnoreCase))}): {total:N0} of {TotalChars:N0} characters; the last are left out."));
        }
        return warnings;
    }
}
