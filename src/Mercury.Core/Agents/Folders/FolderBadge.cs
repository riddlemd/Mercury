namespace Mercury.Core.Agents.Folders;

/// <summary>What a folder's row shows beside its name: how many agents it holds, how many are mid-turn (the working pill replaces
/// the count), whether something inside needs attention (a problem mark or a chat waiting on the person), and how many small faces
/// a closed folder shows.</summary>
public sealed record FolderBadge(int Count, int Working, bool Attention, int Faces)
{
    public const int MaxFaces = 4;

    public static FolderBadge Of(IReadOnlyList<(bool Working, bool Attention)> agents) =>
        new(agents.Count, agents.Count(a => a.Working), agents.Any(a => a.Attention), Math.Min(agents.Count, MaxFaces));
}
