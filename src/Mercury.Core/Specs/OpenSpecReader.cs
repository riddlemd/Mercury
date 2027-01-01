using System.Text.RegularExpressions;
using Mercury.Core.Groups.Store;

namespace Mercury.Core.Specs;

/// <summary>One open change (<c>openspec/changes/&lt;name&gt;/</c>): its title and why, how far its tasks are, and which
/// capabilities' specs it changes.</summary>
public sealed record SpecChange(string Name, string Title, string? Why, int TasksDone, int TasksTotal, bool HasDesign, IReadOnlyList<string> Capabilities)
{
    public bool Finished => TasksTotal > 0 && TasksDone == TasksTotal;
}

/// <summary>One capability's current spec (<c>openspec/specs/&lt;name&gt;/spec.md</c>).</summary>
public sealed record SpecEntry(string Name, string? Purpose, int Requirements);

/// <summary>A change archived when it was done (<c>openspec/changes/archive/&lt;date&gt;-&lt;name&gt;/</c>).</summary>
public sealed record SpecArchived(string Folder, string Name, string? Date);

/// <summary>What a project's <c>openspec/</c> folder holds, or why it couldn't be read. <paramref name="Missing"/>: the project has no
/// <c>openspec/</c> folder (it isn't set up for OpenSpec yet).</summary>
public sealed record SpecsSnapshot(string Root, IReadOnlyList<SpecChange> Changes, IReadOnlyList<SpecEntry> Specs, IReadOnlyList<SpecArchived> Archived,
    bool Missing = false, string? Problem = null)
{
    public static SpecsSnapshot NotSetUp(string root) => new(root, [], [], [], Missing: true);
    public static SpecsSnapshot Failed(string root, string problem) => new(root, [], [], [], Problem: problem);
}

/// <summary>
/// Reads a project's OpenSpec files through its machine (Hermes' file routes), so a remote agent's project reads the same
/// as a local one. Everything comes from the files in git: the folder a change sits in says whether it is open or archived,
/// and its <c>tasks.md</c> checkboxes say how far along it is. Nothing is kept anywhere else, so every machine agrees.
/// </summary>
public static partial class OpenSpecReader
{
    [GeneratedRegex(@"^\s*[-*]\s+\[(?<mark>[ xX])\]", RegexOptions.Multiline)]
    private static partial Regex Checkbox();

    [GeneratedRegex(@"^###\s+Requirement:", RegexOptions.Multiline)]
    private static partial Regex Requirement();

    [GeneratedRegex(@"^(?<date>\d{4}-\d{2}-\d{2})-(?<name>.+)$")]
    private static partial Regex Dated();

    public static async Task<SpecsSnapshot> ReadAsync(IMachineFiles files, string projectFolder, CancellationToken ct = default)
    {
        var sep = projectFolder.Contains('\\') || (projectFolder.Length >= 2 && projectFolder[1] == ':') ? '\\' : '/';
        string P(params string[] parts) => string.Join(sep, [projectFolder.TrimEnd('/', '\\'), .. parts]);
        var root = P("openspec");
        try
        {
            if (await files.ListAsync(root, ct).ConfigureAwait(false) is null) return SpecsSnapshot.NotSetUp(root);

            var changeDirs = (await files.ListAsync(P("openspec", "changes"), ct).ConfigureAwait(false) ?? [])
                .Where(e => e.IsDirectory && e.Name != "archive").OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
            var changes = await Task.WhenAll(changeDirs.Select(d => ChangeAsync(files, d.Name, P("openspec", "changes", d.Name), sep, ct))).ConfigureAwait(false);

            var specDirs = (await files.ListAsync(P("openspec", "specs"), ct).ConfigureAwait(false) ?? [])
                .Where(e => e.IsDirectory).OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
            var specs = await Task.WhenAll(specDirs.Select(d => SpecAsync(files, d.Name, P("openspec", "specs", d.Name, "spec.md"), ct))).ConfigureAwait(false);

            var archived = (await files.ListAsync(P("openspec", "changes", "archive"), ct).ConfigureAwait(false) ?? [])
                .Where(e => e.IsDirectory)
                .Select(e => Dated().Match(e.Name) is { Success: true } m ? new SpecArchived(e.Name, m.Groups["name"].Value, m.Groups["date"].Value) : new SpecArchived(e.Name, e.Name, null))
                .OrderByDescending(a => a.Date ?? "").ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();

            return new SpecsSnapshot(root, changes, specs, archived);
        }
        catch (MachineFilesException e)
        {
            return SpecsSnapshot.Failed(root, $"Couldn't read the project's specs: {e.Message}");
        }
    }

    private static async Task<SpecChange> ChangeAsync(IMachineFiles files, string name, string dir, char sep, CancellationToken ct)
    {
        var proposal = await files.ReadTextAsync(dir + sep + "proposal.md", ct).ConfigureAwait(false);
        var tasks = await files.ReadTextAsync(dir + sep + "tasks.md", ct).ConfigureAwait(false);
        var entries = await files.ListAsync(dir, ct).ConfigureAwait(false) ?? [];
        var capabilities = (await files.ListAsync(dir + sep + "specs", ct).ConfigureAwait(false) ?? []).Where(e => e.IsDirectory).Select(e => e.Name)
            .Order(StringComparer.OrdinalIgnoreCase).ToList();
        var (done, total) = Tasks(tasks);
        return new SpecChange(name, Heading(proposal) ?? Humanize(name), Section(proposal, "Why"), done, total,
            entries.Any(e => !e.IsDirectory && e.Name.Equals("design.md", StringComparison.OrdinalIgnoreCase)), capabilities);
    }

    private static async Task<SpecEntry> SpecAsync(IMachineFiles files, string name, string path, CancellationToken ct)
    {
        var text = await files.ReadTextAsync(path, ct).ConfigureAwait(false);
        return new SpecEntry(name, Section(text, "Purpose"), text is null ? 0 : Requirement().Count(text));
    }

    /// <summary>Done and total of a tasks list's checkboxes (<c>- [x]</c> and <c>- [ ]</c>).</summary>
    public static (int Done, int Total) Tasks(string? text)
    {
        if (string.IsNullOrEmpty(text)) return (0, 0);
        var marks = Checkbox().Matches(text).Select(m => m.Groups["mark"].Value).ToList();
        return (marks.Count(m => m is "x" or "X"), marks.Count);
    }

    /// <summary>The first <c># </c> heading of a document, without a leading "Proposal:" or "Change:".</summary>
    public static string? Heading(string? text)
    {
        var line = text?.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("# ", StringComparison.Ordinal));
        if (line is null) return null;
        var title = Regex.Replace(line[2..].Trim(), @"^(Proposal|Change)\s*:\s*", "", RegexOptions.IgnoreCase);
        // A bare "# Proposal" names the document, not the change: the change's folder name says more.
        return title.Length == 0 || Regex.IsMatch(title, @"^(change\s+)?proposal$", RegexOptions.IgnoreCase) ? null : title;
    }

    /// <summary>The first paragraph under a <c>## </c> heading (e.g. "Why", "Purpose"), as one line; null when there isn't one.</summary>
    public static string? Section(string? text, string heading)
    {
        if (text is null) return null;
        var lines = text.Replace("\r", "").Split('\n');
        var at = Array.FindIndex(lines, l => Regex.IsMatch(l.Trim(), $@"^##\s+{Regex.Escape(heading)}\b", RegexOptions.IgnoreCase));
        if (at < 0) return null;
        var para = new List<string>();
        foreach (var raw in lines.Skip(at + 1))
        {
            var l = raw.Trim();
            if (l.StartsWith('#')) break;
            if (l.Length == 0) { if (para.Count > 0) break; continue; }
            para.Add(l.TrimStart('-', '*', ' '));
        }
        var joined = string.Join(' ', para);
        return joined.Length == 0 ? null : joined.Length > 280 ? joined[..277].TrimEnd() + "…" : joined;
    }

    private static string Humanize(string name) => name.Replace('-', ' ').Replace('_', ' ') is var s && s.Length > 0 ? char.ToUpperInvariant(s[0]) + s[1..] : name;
}
