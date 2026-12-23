using System.Text;

namespace Mercury.Core.Groups;

/// <summary>The default rules, filling a template and making a new group's text.</summary>
public static class GroupTemplates
{
    /// <summary>The built-in rules template (the working rules of a group of bots that cover different things, with no names in it).</summary>
    public const string DefaultRules = """
        # Collaboration group: {group}

        You are a member of this group. The goal: {goal}. The other members work on the same project and cover different ground: each member's `tags` in this file's front matter say what it covers (operating system, architecture, hardware, environment).

        ## How to work together
        - Ask the member whose tags cover it directly for anything you can't run yourself: a test run, a repro, a fix that needs their OS, architecture or hardware, a review. Never do work that needs another member's tags yourself, and never offer to.
        - Reach a member with `agent_message` in an ordinary chat and with `message_agent` in your Bot Chat, target = their `reach` value in this file's front matter; never relay it through `default`, another bot or Matrix. If that target isn't reachable yet (no peer link to that machine), say so in your reply to the user.
        - One request per message: what changed (commit/branch), numbered steps, the check to run and the result to expect, what to send back, and where to send it (your own `reach`).
        - When a member asks you for work and their message ends with `(ref am-…)` (sent with `agent_message`), answer in your final reply: it goes back to them however long you take. Otherwise send the result back to them with `message_agent` (target = their `reach`, `expects_reply=false`) as soon as you finish, however long it took, then end your turn with `NO_REPLY` so the result arrives once. Your answer in your own chat does not reach them: a long job outlasts their wait, and the reply stays with you.
        - When a result or an answer reaches you, don't acknowledge it: no thanks, no "sounds good", no sign-off. End your turn with `NO_REPLY` unless you have a new request or a question that blocks your work.
        - Every message carries a request, a result or a blocker; never a pleasantry on its own.
        - To change the group itself (add or remove a member, make a new group), call the `collab_groups` tool: it only asks, and Mercury asks the user to confirm and does it. Never edit the group's file or Mercury's store by hand.
        - Keep your Board section below current: update it when you start, finish or get blocked.
        - Shared work lands in {repo}; refer to commits and branches, never local paths.
        """;

    internal const string HandOffs = """
        ## Hand-offs
        <!-- Newest first. One line each: date, from → to, what, status. -->
        """;

    /// <summary>The template with <c>{group}</c>, <c>{goal}</c>, <c>{repo}</c> and <c>{members}</c> filled in.</summary>
    public static string Render(string template, string group, string? goal, string? repo, IReadOnlyList<string> members) => template
        .Replace("{group}", group.Trim(), StringComparison.Ordinal)
        .Replace("{goal}", string.IsNullOrWhiteSpace(goal) ? "(no goal yet)" : goal.Trim(), StringComparison.Ordinal)
        .Replace("{repo}", string.IsNullOrWhiteSpace(repo) ? "the group's repository" : repo.Trim(), StringComparison.Ordinal)
        .Replace("{members}", members.Count == 0 ? "(none yet)" : string.Join(", ", members), StringComparison.Ordinal);

    /// <summary>A new group file: front matter (no members yet), the rendered rules with the options block, the board and hand-offs.
    /// With a board set it starts in task-board mode: the board in the front matter, the task-board track rule and Board text, and
    /// no hand-offs log.</summary>
    public static string NewFile(string name, string? goal, string? repo, string template, GroupOptions options, Board.BoardConfig? board = null)
    {
        var taskBoard = board is { IsSet: true };
        var sb = new StringBuilder("---\n");
        sb.Append("group: ").Append(GroupFileEditor.ScalarText(name)).Append('\n');
        if (!string.IsNullOrWhiteSpace(goal)) sb.Append("goal: ").Append(GroupFileEditor.ScalarText(goal)).Append('\n');
        if (!string.IsNullOrWhiteSpace(repo)) sb.Append("repo: ").Append(GroupFileEditor.ScalarText(repo)).Append('\n');
        foreach (var line in GroupFileEditor.OptionLines(options)) sb.Append(line).Append('\n');
        sb.Append("members: []\n---\n\n");
        var rendered = Render(template, name, goal, repo, []);
        var rules = GroupRules.Compose(taskBoard ? BoardModeText.SwapTrackRule(rendered, taskBoard: true) : rendered, options);
        sb.Append(rules).Append("\n\n## Board\n").Append(BoardModeText.BoardBody(taskBoard, oldNotes: false)).Append('\n');
        if (!taskBoard) sb.Append('\n').Append(HandOffs.Replace("\r\n", "\n")).Append('\n');
        var text = sb.ToString();
        return taskBoard ? GroupFileEditor.SetBoard(text, board!) : text;
    }
}
