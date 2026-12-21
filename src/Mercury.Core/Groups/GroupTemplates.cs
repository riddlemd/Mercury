using System.Text;

namespace Mercury.Core.Groups;

/// <summary>The outcome of making a group file: its key and path, or why not.</summary>
public sealed record NewGroupResult(string? Key, string? Path, string? Error);

/// <summary>The default rules, filling a template and making a new group's file.</summary>
public static class GroupTemplates
{
    /// <summary>The built-in rules template (the working rules of a group of bots that cover different things, with no names in it).</summary>
    public const string DefaultRules = """
        # Collaboration group: {group}

        You are a member of this group. The goal: {goal}. The other members work on the same project and cover different ground: each member's `tags` in this file's front matter say what it covers (operating system, architecture, hardware, environment).

        ## How to work together
        - Ask the member whose tags cover it directly for anything you can't run yourself: a test run, a repro, a fix that needs their OS, architecture or hardware, a review. Never do work that needs another member's tags yourself, and never offer to.
        - Reach a member with `message_agent`, target = their `reach` value in this file's front matter. If that target isn't reachable yet (no peer link to that machine), say so in your reply to the user; don't route around it through another bot.
        - One request per message: what changed (commit/branch), numbered steps, the check to run and the result to expect, what to send back, and where to send it (your own `reach`).
        - When a member asks you for work, send the result back to them with `message_agent` (target = their `reach`, `expects_reply=false`) as soon as you finish, however long it took, then end your turn with `NO_REPLY` so the result arrives once. Your answer in your own chat does not reach them: a long job outlasts their wait, and the reply stays with you.
        - When a result or an answer reaches you, don't acknowledge it: no thanks, no "sounds good", no sign-off. End your turn with `NO_REPLY` unless you have a new request or a question that blocks your work.
        - Every message carries a request, a result or a blocker; never a pleasantry on its own.
        - Keep your Board section below current: update it when you start, finish or get blocked.
        - Shared work lands in {repo}; refer to commits and branches, never local paths.
        """;

    private const string Board = """
        ## Board
        Each member keeps its own section current: update it when you start, finish or get blocked on something the others should know. Keep it short; replace stale lines rather than appending a log.

        ## Hand-offs
        <!-- Newest first. One line each: date, from → to, what, status. -->
        """;

    /// <summary>The template with <c>{group}</c>, <c>{goal}</c>, <c>{repo}</c> and <c>{members}</c> filled in.</summary>
    public static string Render(string template, string group, string? goal, string? repo, IReadOnlyList<string> members) => template
        .Replace("{group}", group.Trim(), StringComparison.Ordinal)
        .Replace("{goal}", string.IsNullOrWhiteSpace(goal) ? "(no goal yet)" : goal.Trim(), StringComparison.Ordinal)
        .Replace("{repo}", string.IsNullOrWhiteSpace(repo) ? "the group's repository" : repo.Trim(), StringComparison.Ordinal)
        .Replace("{members}", members.Count == 0 ? "(none yet)" : string.Join(", ", members), StringComparison.Ordinal);

    /// <summary>A new group file: front matter (no members yet), the rendered rules with the options block, the board and hand-offs.</summary>
    public static string NewFile(string name, string? goal, string? repo, string template, GroupOptions options)
    {
        var sb = new StringBuilder("---\n");
        sb.Append("group: ").Append(GroupFileEditor.ScalarText(name)).Append('\n');
        if (!string.IsNullOrWhiteSpace(goal)) sb.Append("goal: ").Append(GroupFileEditor.ScalarText(goal)).Append('\n');
        if (!string.IsNullOrWhiteSpace(repo)) sb.Append("repo: ").Append(GroupFileEditor.ScalarText(repo)).Append('\n');
        foreach (var line in GroupFileEditor.OptionLines(options)) sb.Append(line).Append('\n');
        sb.Append("members: []\n---\n\n");
        var rules = GroupRules.Compose(Render(template, name, goal, repo, []), options);
        sb.Append(rules).Append("\n\n").Append(Board.Replace("\r\n", "\n")).Append('\n');
        return sb.ToString();
    }

    /// <summary>Writes <c>&lt;slug&gt;.md</c> in the folder from the defaults. Never overwrites: an existing file is refused.</summary>
    public static NewGroupResult Create(string? folder, string name, string? goal, string? repo, CollabDefaults defaults)
    {
        if (string.IsNullOrWhiteSpace(folder)) return new(null, null, "Set the groups folder first (Settings › Collab Groups).");
        if (!Directory.Exists(folder)) return new(null, null, $"The groups folder doesn't exist: {folder}");
        var clean = string.Join(' ', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var key = GroupMembership.Slug(clean);
        if (clean.Length == 0 || key.Length == 0) return new(null, null, "Give the group a name with at least one letter or number.");
        var path = Path.Combine(folder, key + ".md");
        if (File.Exists(path)) return new(null, null, $"A group file named {key}.md already exists in the folder; pick another name.");
        var temp = Path.Combine(folder, $".{key}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(temp, new UTF8Encoding(false).GetBytes(NewFile(clean, goal, repo, defaults.Template, defaults.NewOptions())));
            File.Move(temp, path, overwrite: false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new(null, null, File.Exists(path) ? $"A group file named {key}.md already exists in the folder; pick another name." : $"Couldn't write the group file: {e.Message}");
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { }
        }
        return new(key, path, null);
    }
}
