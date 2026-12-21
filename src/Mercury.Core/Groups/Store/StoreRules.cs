namespace Mercury.Core.Groups.Store;

/// <summary>What a store group's rules tell each bot about its board: the path of the group file ON THAT BOT'S OWN machine
/// (the mirror Mercury keeps there), and that only its own section is its to edit.</summary>
public static class StoreRules
{
    /// <summary>The line appended to the rules pushed to one member.</summary>
    public static string BoardLine(string? boardPath, string memberName) => boardPath is { Length: > 0 }
        ? $"Your board is `{boardPath}` (on your own machine). Edit only your own section there (`### {memberName}`); Mercury copies it to the rest of the group. Don't edit the group's other copies."
        : $"Your board is the group's `group.md` under `mercury/groups/` in your machine's Hermes home. Edit only your own section there (`### {memberName}`); Mercury copies it to the rest of the group.";

    /// <summary>The rules as pushed to one member of a store group: the group's rules, then that member's board line.</summary>
    public static string For(string rules, string? boardPath, string memberName) =>
        rules.TrimEnd() + "\n\n" + BoardLine(boardPath, memberName);

    /// <summary>As above, with the group's task-board line (<see cref="Board.BoardRules.Line"/>) last when a board is set.</summary>
    public static string For(string rules, string? boardPath, string memberName, string? taskBoardLine) =>
        taskBoardLine is { Length: > 0 } line ? For(rules, boardPath, memberName) + "\n\n" + line : For(rules, boardPath, memberName);
}
