namespace Mercury.Core.Groups;

/// <summary>How many of a group's members are reachable and how many are working, for the group row's end slot: a count
/// stays one width however large the group grows, where a face per member does not.</summary>
public sealed record GroupPresence(int Online, int Working, int Total)
{
    public static GroupPresence Of(IReadOnlyCollection<MemberView> members) =>
        new(members.Count(m => m.Online), members.Count(m => m.State == MemberState.Working), members.Count);

    public bool AnyOnline => Online > 0;

    public string Label => $"{Online}/{Total}";

    public string Description =>
        $"{Online} of {Total} member{(Total == 1 ? "" : "s")} online" + (Working > 0 ? $", {Working} working" : "");
}
