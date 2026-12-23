using System.Text.RegularExpressions;

namespace Mercury.Core.Groups.Board;

/// <summary>What the Board tab shows of a column: which cards, in which order, and which wait for the person.</summary>
public static class BoardLayout
{
    /// <summary>How many of a column's newest finished cards show before "Show all".</summary>
    public const int DoneShown = 3;

    /// <summary>The member filter's value for cards nobody holds (no username can contain a star).</summary>
    public const string Unassigned = "*unassigned";

    /// <summary>The column's cards for the member filter (null = everyone), the finished column newest first.</summary>
    public static IReadOnlyList<BoardCard> Cards(BoardColumn column, string? member)
    {
        var cards = member is null ? column.Cards
            : column.Cards.Where(c => member == Unassigned ? c.Assignees.Count == 0 : c.Assignees.Any(a => a.Username.Equals(member, StringComparison.OrdinalIgnoreCase))).ToList();
        return column.IsDone ? [.. cards.OrderByDescending(c => c.DoneAt ?? DateTimeOffset.MinValue)] : cards;
    }

    /// <summary>The cards drawn: the finished column folds to its newest few unless the person asked for all of them.</summary>
    public static IReadOnlyList<BoardCard> Shown(BoardColumn column, string? member, bool all)
    {
        var cards = Cards(column, member);
        return column.IsDone && !all ? [.. cards.Take(DoneShown)] : cards;
    }

    /// <summary>Cards in the Review column wait for the person: by the group's workflow only a person moves them on.</summary>
    public static bool Waiting(BoardColumn column) => column.IsReview;
}

/// <summary>The group's members as the board knows them: a board username maps to the member's plain name.</summary>
public sealed partial class BoardPeople(IEnumerable<(string Username, string Member)> members)
{
    private readonly Dictionary<string, string> _names = members
        .Where(m => m.Username.Trim().Length > 0)
        .GroupBy(m => m.Username.Trim(), StringComparer.OrdinalIgnoreCase)
        .ToDictionary(g => g.Key, g => Display(g.First().Member), StringComparer.OrdinalIgnoreCase);

    /// <summary>The group's members that have a board account: (username, name).</summary>
    public IReadOnlyList<(string Username, string Name)> Members => [.. _names.Select(kv => (kv.Key, kv.Value))];

    /// <summary>The member's name for the account, or the account's username when it is nobody in the group.</summary>
    public string NameOf(BoardAssignee assignee) => _names.TryGetValue(assignee.Username, out var name) ? name : assignee.Username;

    /// <summary>The line under a card's title: who holds it, and how many comments it has.</summary>
    public string Label(BoardCard card) =>
        (card.Assignees.Count == 0 ? "unassigned" : string.Join(", ", card.Assignees.Select(NameOf))) + (card.Comments > 0 ? $" · 💬 {card.Comments}" : "");

    /// <summary>A member's name as the board shows it: <c>Name (machine)</c> reads as <c>Name · machine</c>.</summary>
    public static string Display(string memberName)
    {
        var m = MachineSuffix().Match(memberName.Trim());
        return m.Success ? $"{m.Groups[1].Value} · {m.Groups[2].Value}" : memberName.Trim();
    }

    [GeneratedRegex(@"^(.+?)\s*\((.+)\)$")]
    private static partial Regex MachineSuffix();
}
