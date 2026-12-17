namespace Mercury.Core.Shell;

/// <summary>
/// A list in its hand-picked order (from a drag), with what the order doesn't know folded in by position, as the
/// reference client does: <paramref name="items"/> arrive in their natural order (recency for chats), so an unknown
/// item ahead of the first known one is genuinely newer and goes on top, and one behind it (an older page that just
/// loaded) goes below the hand-picked items instead of jumping them.
/// </summary>
public static class ManualOrder
{
    public static IReadOnlyList<T> Apply<T>(IReadOnlyList<T> items, Func<T, string> idOf, IReadOnlyList<string> order)
    {
        var rank = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var id in order) rank.TryAdd(id, rank.Count);

        var newer = new List<T>();
        var known = new List<(int Rank, T Item)>();
        var older = new List<T>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pastFirstKnown = false;
        foreach (var item in items)
        {
            var id = idOf(item);
            if (!seen.Add(id)) continue;
            if (rank.TryGetValue(id, out var r))
            {
                known.Add((r, item));
                pastFirstKnown = true;
            }
            else (pastFirstKnown ? older : newer).Add(item);
        }
        return [.. newer, .. known.OrderBy(k => k.Rank).Select(k => k.Item), .. older];
    }
}
