namespace Mercury.Core.Groups;

public enum GroupAction { Open, Settings, Members, Connections, Rules, Options, AddMember, LinkMachines, OpenFile, Reveal, MoveUp, MoveDown, NewGroup }

/// <summary>One row of a group's menu; <paramref name="Group"/> numbers the block it belongs to (a rule between blocks).</summary>
public sealed record GroupMenuItem(GroupAction Action, string Label, int Group, bool Enabled = true, string? Reason = null);

/// <summary>What decides a group row's menu: whether its file reads, whether Connections reports something unlinked, where it sits in the list.</summary>
public sealed record GroupMenuContext(bool Readable, bool Unlinked, bool CanMoveUp, bool CanMoveDown);

/// <summary>The menu on a group row in the chats panel: plain actions only, nothing destructive.</summary>
public static class GroupActions
{
    public static IReadOnlyList<GroupMenuItem> Items(GroupMenuContext c)
    {
        var items = new List<GroupMenuItem> { new(GroupAction.Open, "Open", 0) };
        if (c.Readable)
        {
            items.Add(new(GroupAction.Settings, "Group settings", 0));
            items.Add(new(GroupAction.Members, "Members", 1));
            items.Add(new(GroupAction.Connections, "Connections", 1));
            items.Add(new(GroupAction.Rules, "Rules", 1));
            items.Add(new(GroupAction.Options, "Group options", 1));
            items.Add(new(GroupAction.AddMember, "Add member…", 2));
            if (c.Unlinked) items.Add(new(GroupAction.LinkMachines, "Link machines…", 2));
        }
        items.Add(new(GroupAction.OpenFile, "Open group file", 3));
        items.Add(new(GroupAction.Reveal, "Reveal in Finder", 3));
        items.Add(new(GroupAction.MoveUp, "Move up", 4, c.CanMoveUp, c.CanMoveUp ? null : "Already first"));
        items.Add(new(GroupAction.MoveDown, "Move down", 4, c.CanMoveDown, c.CanMoveDown ? null : "Already last"));
        items.Add(new(GroupAction.NewGroup, "New group…", 4));
        return items;
    }
}

/// <summary>The hand-picked order of the groups list: saved keys first, the rest after in their natural order.</summary>
public static class GroupOrder
{
    public static IReadOnlyList<T> Apply<T>(IReadOnlyList<T> items, Func<T, string> keyOf, IReadOnlyList<string> saved)
    {
        var rank = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var key in saved) rank.TryAdd(key, rank.Count);
        return [.. items.Select((item, i) => (item, i)).OrderBy(p => rank.TryGetValue(keyOf(p.item), out var r) ? r : int.MaxValue).ThenBy(p => p.i).Select(p => p.item)];
    }

    /// <summary>The keys with <paramref name="key"/> traded one place up (-1) or down (+1); unchanged at an end.</summary>
    public static IReadOnlyList<string> Move(IReadOnlyList<string> keys, string key, int delta)
    {
        var list = keys.ToList();
        var from = list.IndexOf(key);
        var to = from + delta;
        if (from < 0 || to < 0 || to >= list.Count) return list;
        (list[from], list[to]) = (list[to], list[from]);
        return list;
    }
}
