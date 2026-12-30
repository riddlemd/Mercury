namespace Mercury.Core.Agents.Folders;

/// <summary>What a folder's row shows: how many agents it holds (beside its name), how many are mid-turn (the working pill at the
/// end), and whether something inside needs attention (a problem mark or a chat waiting on the person).</summary>
public sealed record FolderBadge(int Count, int Working, bool Attention)
{
    public static FolderBadge Of(IReadOnlyList<(bool Working, bool Attention)> agents) =>
        new(agents.Count, agents.Count(a => a.Working), agents.Any(a => a.Attention));
}
