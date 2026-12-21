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

    /// <summary>The template's rule that sends progress to the member's section of the group file (file mode).</summary>
    public const string FileBoardRule = BoardModeText.FileTrackRule;

    /// <summary>What the track-your-work bullet is when the group has a task board (task-board mode).</summary>
    public const string TaskBoardRule = BoardModeText.TaskTrackRule;

    /// <summary>Replaces the group-file board line when the group has a task board: the file is for rules and members only.</summary>
    public static string FileNotForTasksLine(string? boardPath) =>
        (boardPath is { Length: > 0 } ? $"The group file `{boardPath}` (on your own machine)" : "The group's `group.md`")
        + " holds the rules and members only: don't write tasks, progress or hand-offs there. They go on the task board below.";

    /// <summary>As above, with the group's task-board line (<see cref="Board.BoardRules.Line"/>) last when a board is set, after the column
    /// workflow: the group file's own Board text when it has one (the Board section is not part of the pushed rules, so it travels
    /// here), else the shipped workflow. The track-your-work bullet (the template's, or any bullet that starts like it or like the
    /// task-board one) becomes the bullet for the group's mode, board or none.</summary>
    public static string For(string rules, string? boardPath, string memberName, string? taskBoardLine, string? boardText = null) =>
        taskBoardLine is { Length: > 0 } line
            ? BoardModeText.SwapTrackRule(rules, taskBoard: true).TrimEnd() + "\n\n" + FileNotForTasksLine(boardPath) + "\n\n"
              + (string.IsNullOrWhiteSpace(boardText) ? BoardModeText.TaskBoardBody.Replace("\r\n", "\n") : boardText.Replace("\r\n", "\n").Trim()) + "\n\n" + line
            : For(BoardModeText.SwapTrackRule(rules, taskBoard: false), boardPath, memberName);
}
