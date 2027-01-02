using Mercury.Core.Groups.Store;

namespace Mercury.Core.Agents;

/// <summary>What a picked folder resolved to: the agent's project folder and the branch checked out there, or why it isn't one.
/// <paramref name="Note"/> says something the person should know about a folder that was kept (not on main, no git).</summary>
public sealed record ProjectResolution(string? Folder, string? Branch, string? Problem = null, string? Note = null)
{
    public bool Ok => Folder is not null;
}

/// <summary>
/// An agent's project folder: one per agent, the checkout its specs are read from. A picked folder is turned into it by
/// the repository's layout, read through the agent's machine (so it works for a remote agent too):
/// <list type="bullet">
/// <item>no worktrees: the folder above <c>.git</c>, whatever it has checked out;</item>
/// <item>worktrees: the worktree on <c>main</c> (else <c>master</c>), wherever the pick was, since specs are always read from main.</item>
/// </list>
/// A folder outside any repository is kept as picked, with a note.
/// </summary>
public static class ProjectFolders
{
    private static readonly string[] s_mainBranches = ["main", "master"];

    public static async Task<ProjectResolution> ResolveAsync(IMachineFiles files, string picked, CancellationToken ct = default)
    {
        var start = picked.Trim().TrimEnd('/', '\\');
        if (start.Length == 0) return new(null, null, "Pick a folder.");
        if (start.Length == 2 && start[1] == ':') start += "\\";
        var sep = Sep(start);
        if (await files.ListAsync(start, ct).ConfigureAwait(false) is null)
            return new(null, null, $"{start} isn't a folder on the agent's machine.");

        // The nearest folder up from the pick that holds .git (a folder, or a linked worktree's file): the checkout the pick is inside.
        // It is asked for by name: Hermes leaves .git out of folder listings.
        string? checkout = null;
        bool? gitIsFolder = null;
        for (var dir = start; dir is not null; dir = Parent(dir, sep))
        {
            var git = Join(dir, ".git", sep);
            if (await files.ListAsync(git, ct).ConfigureAwait(false) is not null) { (checkout, gitIsFolder) = (dir, true); break; }
            if (await files.ReadTextAsync(git, ct).ConfigureAwait(false) is not null) { (checkout, gitIsFolder) = (dir, false); break; }
        }
        if (checkout is null || gitIsFolder is null) return new(start, null, Note: "Not in a git repository: specs are read from this folder as it is.");

        // The repository's own git folder: .git itself, or for a linked worktree the common folder its .git file leads to.
        string common;
        if (gitIsFolder == true) common = Join(checkout, ".git", sep);
        else
        {
            var gitdir = await GitdirAsync(files, Join(checkout, ".git", sep), checkout, sep, ct).ConfigureAwait(false);
            if (gitdir is null) return new(checkout, null, Note: "Its .git file couldn't be read: specs are read from this folder.");
            var commondir = (await files.ReadTextAsync(Join(gitdir, "commondir", sep), ct).ConfigureAwait(false))?.Trim();
            // Git writes commondir in a worktree's folder; without it, a folder under <git>/worktrees/ still names its repository.
            common = commondir is { Length: > 0 } ? Absolute(commondir, gitdir, sep)
                : Parent(gitdir, sep) is { } up && Name(up) == "worktrees" && Parent(up, sep) is { } repo ? repo : gitdir;
        }

        // Every checkout of the repository with its branch: the main one (when the repository isn't bare) and each linked worktree.
        var checkouts = new List<(string Folder, string? Branch)>();
        if (Name(common) == ".git") checkouts.Add((Parent(common, sep)!, await BranchAsync(files, common, sep, ct).ConfigureAwait(false)));
        foreach (var entry in await files.ListAsync(Join(common, "worktrees", sep), ct).ConfigureAwait(false) ?? [])
        {
            if (!entry.IsDirectory) continue;
            var admin = Join(common, "worktrees", entry.Name, sep);
            var pointer = (await files.ReadTextAsync(Join(admin, "gitdir", sep), ct).ConfigureAwait(false))?.Trim();
            if (pointer is not { Length: > 0 }) continue;
            var folder = Parent(Absolute(pointer, admin, sep), sep);
            if (folder is not null) checkouts.Add((Native(folder, sep), await BranchAsync(files, admin, sep, ct).ConfigureAwait(false)));
        }

        // Worktrees Hermes makes for a chat (<main checkout>/.worktrees/<name>, on hermes/<name> branches) are scratch copies, not
        // the repository's layout: they don't count, and a pick inside one still means the main checkout.
        var mainFolder = Name(common) == ".git" ? Parent(common, sep) : null;
        var hermesWorktrees = mainFolder is null ? null : Join(mainFolder, ".worktrees", sep) + sep;
        var counted = checkouts.Where(c => hermesWorktrees is null || !(c.Folder + sep).StartsWith(hermesWorktrees, StringComparison.OrdinalIgnoreCase)).ToList();

        if (counted.Count <= 1)
        {
            var folder = counted.Count == 1 ? counted[0].Folder : checkout;
            var branch = counted.Count == 1 ? counted[0].Branch : await BranchAsync(files, common, sep, ct).ConfigureAwait(false);
            var note = branch is null || s_mainBranches.Contains(branch) ? null : $"It has {branch} checked out, so its specs are {branch}'s until it is back on main.";
            return new(folder, branch, Note: note);
        }
        foreach (var wanted in s_mainBranches)
            if (counted.FirstOrDefault(c => c.Branch == wanted) is { Folder: not null } hit) return new(hit.Folder, hit.Branch);
        return new(null, null, "None of this repository's worktrees has main or master checked out, so there is nowhere to read its specs from.");
    }

    // "gitdir: <path>" in a linked worktree's .git file, made absolute.
    private static async Task<string?> GitdirAsync(IMachineFiles files, string dotGitFile, string checkout, char sep, CancellationToken ct)
    {
        var text = await files.ReadTextAsync(dotGitFile, ct).ConfigureAwait(false);
        var line = text?.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("gitdir:", StringComparison.Ordinal));
        return line is null ? null : Absolute(line["gitdir:".Length..].Trim(), checkout, sep);
    }

    // The branch a HEAD file names ("ref: refs/heads/main"), or null for a detached head.
    private static async Task<string?> BranchAsync(IMachineFiles files, string gitFolder, char sep, CancellationToken ct)
    {
        var head = (await files.ReadTextAsync(Join(gitFolder, "HEAD", sep), ct).ConfigureAwait(false))?.Trim();
        const string prefix = "ref: refs/heads/";
        return head is not null && head.StartsWith(prefix, StringComparison.Ordinal) ? head[prefix.Length..] : null;
    }

    // Git writes forward slashes even on Windows; a relative path is against the folder that holds it.
    private static string Absolute(string path, string against, char sep)
    {
        var p = path.Replace('/', sep).Replace('\\', sep);
        var rooted = p.StartsWith(sep) || (p.Length >= 2 && p[1] == ':');
        return Normalize(rooted ? p : Join(against, p, sep), sep);
    }

    private static string Normalize(string path, char sep)
    {
        var root = path.Length >= 2 && path[1] == ':' ? path[..2] + sep : path.StartsWith(sep) ? sep.ToString() : "";
        var parts = new List<string>();
        foreach (var part in path[root.Length..].Split(sep))
        {
            if (part is "" or ".") continue;
            if (part == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); continue; }
            parts.Add(part);
        }
        return root + string.Join(sep, parts);
    }

    private static string Native(string path, char sep) => Normalize(path.Replace('/', sep).Replace('\\', sep), sep);

    private static char Sep(string path) => path.Contains('\\') || (path.Length >= 2 && path[1] == ':') ? '\\' : '/';

    private static string Join(string a, string b, char sep) => a.TrimEnd('/', '\\') + sep + b;

    private static string Join(string a, string b, string c, char sep) => Join(Join(a, b, sep), c, sep);

    private static string Name(string path) => path.TrimEnd('/', '\\') is var t && t.LastIndexOfAny(['/', '\\']) is var i and >= 0 ? t[(i + 1)..] : path;

    private static string? Parent(string path, char sep)
    {
        var t = path.TrimEnd('/', '\\');
        var i = t.LastIndexOfAny(['/', '\\']);
        if (i < 0) return null;
        if (i == 0) return t.Length > 1 ? sep.ToString() : null;
        if (i == 2 && t[1] == ':') return t.Length > 3 ? t[..3] : null;
        return t[..i];
    }
}
