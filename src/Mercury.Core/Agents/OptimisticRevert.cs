using System.Reflection;

namespace Mercury.Core.Agents;

/// <summary>
/// Puts back what one refused change touched, on the state as it is now. The page shows each change at once, so by the time a
/// refusal arrives other changes may have landed: restoring the snapshot taken before the refused change would wipe them.
/// </summary>
public static class OptimisticRevert
{
    /// <summary>The list with the item <paramref name="isItem"/> picks taken from <paramref name="before"/>; every other item stays as it is now.
    /// An item that left the list stays gone, and a list that was cleared meanwhile comes back as it was.</summary>
    public static IReadOnlyList<T>? Item<T>(IReadOnlyList<T>? current, IReadOnlyList<T>? before, Func<T, bool> isItem)
    {
        if (current is null || before is null) return current ?? before;
        var old = before.Where(isItem).Cast<T?>().FirstOrDefault();
        if (old is null) return current;
        return [.. current.Select(x => isItem(x) ? old : x)];
    }

    /// <summary>The record <paramref name="current"/> with each property the change touched (<paramref name="applied"/> differs from
    /// <paramref name="before"/>) set back to its earlier value; the properties it didn't touch keep their current value.</summary>
    public static T Fields<T>(T current, T before, T applied) where T : class
    {
        var result = current;
        foreach (var p in typeof(T).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!p.CanRead || p.GetIndexParameters().Length > 0 || p.SetMethod is null) continue;
            if (Equals(p.GetValue(before), p.GetValue(applied))) continue;
            if (ReferenceEquals(result, current)) result = (T)typeof(T).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(current, null)!;
            p.SetValue(result, p.GetValue(before));
        }
        return result;
    }
}
