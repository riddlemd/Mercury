using System.Text.RegularExpressions;

namespace Mercury.Core.Groups;

/// <summary>
/// The two modes a group tracks its work in, and the two texts that depend on the mode: the rules bullet that tells members
/// where to track their work, and the body of the group file's <c>## Board</c> section. File mode: each member keeps a
/// <c>### name</c> section in the group file, plus a Hand-offs log. Task-board mode (a board is set in the group): a generic
/// column workflow on the external board, with no member sections and no log. A group is in task-board mode exactly when its
/// board is set. Rules: <c>docs/collab-groups.md</c> § Board modes.
/// </summary>
public static partial class BoardModeText
{
    /// <summary>The template's bullet in file mode.</summary>
    public const string FileTrackRule = "- Keep your Board section below current: update it when you start, finish or get blocked.";

    /// <summary>The bullet in task-board mode.</summary>
    public const string TaskTrackRule = "- Track your work on the task board, not in the group file: move your card when you start, finish or get blocked, and post results as comments on it.";

    /// <summary>The Board section's text in file mode (the template's, below its <c>## Board</c> heading).</summary>
    public const string FileBoardBody = "Each member keeps its own section current: update it when you start, finish or get blocked on something the others should know. Keep it short; replace stale lines rather than appending a log.";

    /// <summary>The Board section's text in task-board mode: a workflow for any kanban board, naming no project. Backlog and Review
    /// columns are optional.</summary>
    public const string TaskBoardBody = """
        Work is tracked on the group's task board, not in the group file. Work through its columns like this:
        1. Pick up only the cards assigned to you from the to-do column; leave unassigned cards for the user to assign.
        2. Before starting a card, check you aren't already working on it in another chat. When you start a card, move it to the in-progress column.
        3. A card that stalls (waiting on the user, another member or an outside event) goes back to the to-do column with a comment saying what it waits on.
        4. If the board has a Backlog column, never pull from it: those cards are not ready to be worked on.
        5. If it has a Review column, every finished card goes there for a person to check; only a person moves a card from Review to Done, never you. Without a Review column, move your finished card to Done yourself.

        To hand work to a teammate, assign the card to their board account and comment on it. Post results as comments on the card.
        """;

    /// <summary>Added under <see cref="TaskBoardBody"/> when the file keeps member notes or a Hand-offs log from file mode (moved under <see cref="OldNotesHeading"/>).</summary>
    public const string OldNotesNote = "Notes from before the task board are kept under “Old notes” below: read-only, don't add to them.";

    /// <summary>The heading under which a task-board group keeps its file-tracked notes.</summary>
    public const string OldNotesHeading = "## Old notes (from before the task board; read-only)";

    /// <summary>The rules bullet for a mode.</summary>
    public static string TrackRule(bool taskBoard) => taskBoard ? TaskTrackRule : FileTrackRule;

    /// <summary>The Board section's text for a mode; <paramref name="oldNotes"/> adds the read-only note in task-board mode.</summary>
    public static string BoardBody(bool taskBoard, bool oldNotes) =>
        !taskBoard ? FileBoardBody : oldNotes ? TaskBoardBody.Replace("\r\n", "\n") + "\n\n" + OldNotesNote : TaskBoardBody.Replace("\r\n", "\n");

    /// <summary>Is this line a track-your-work bullet, in either mode or any wording after the opening words? Only a bullet at the
    /// start of the line counts.</summary>
    public static bool IsTrackRule(string line) => TrackStart().IsMatch(line);

    /// <summary>The rules with each track-your-work bullet (a whole line, any wording after its opening) replaced by the bullet for
    /// the mode. Other lines and line endings stay as they are; no bullet is added when there is none.</summary>
    public static string SwapTrackRule(string rules, bool taskBoard)
    {
        var bullet = TrackRule(taskBoard);
        return TrackLine().Replace(rules, bullet);
    }

    [GeneratedRegex(@"^- (Keep your Board section|Track your work on the task board)")]
    private static partial Regex TrackStart();

    // A whole line: up to (not including) its line ending.
    [GeneratedRegex(@"^- (Keep your Board section|Track your work on the task board)[^\r\n]*", RegexOptions.Multiline)]
    private static partial Regex TrackLine();
}
