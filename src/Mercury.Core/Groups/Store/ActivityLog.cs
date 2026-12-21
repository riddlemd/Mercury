using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Mercury.Core.Groups.Store;

/// <summary>One line of a group's <c>activity.jsonl</c>: when, which Mercury, what (a short verb) and the detail.</summary>
public sealed record ActivityEntry(DateTimeOffset At, string Instance, string Action, string Detail)
{
    public string ToLine() => new JsonObject
    {
        ["at"] = At.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture), ["instance"] = Instance, ["action"] = Action, ["detail"] = Detail,
    }.ToJsonString();

    public static ActivityEntry? FromLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        try
        {
            if (JsonNode.Parse(line) is not JsonObject o) return null;
            if (!DateTimeOffset.TryParse(o["at"]?.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)) return null;
            return new ActivityEntry(at, o["instance"]?.ToString() ?? "", o["action"]?.ToString() ?? "", o["detail"]?.ToString() ?? "");
        }
        catch (System.Text.Json.JsonException) { return null; }
    }
}

/// <summary>
/// A group's activity log on its home machine. An append is a read-modify-write guarded by the file's stamp: when the stamp
/// moved between the read and the write (another Mercury appended), the append starts over from a fresh read, so both
/// lines stay. The log keeps its newest <see cref="Keep"/> lines (Hermes reads at most 512 KiB of text).
/// </summary>
public static class ActivityLog
{
    public const int Keep = 400;

    /// <summary>The entries, newest first; lines that don't parse are skipped.</summary>
    public static IReadOnlyList<ActivityEntry> Parse(string? text) =>
        [.. (text ?? "").Replace("\r\n", "\n").Split('\n').Select(ActivityEntry.FromLine).Select((e, i) => (e, i)).Where(p => p.e is not null)
            .OrderByDescending(p => p.e!.At).ThenByDescending(p => p.i).Select(p => p.e!)];

    /// <summary>Appends the entry. Returns null, or why it couldn't (the stamp kept moving, or the machine refused).</summary>
    public static async Task<string?> AppendAsync(IMachineFiles files, string path, ActivityEntry entry, int tries = 4, CancellationToken ct = default)
    {
        for (var attempt = 0; attempt < tries; attempt++)
        {
            try
            {
                var before = await files.StatAsync(path, ct).ConfigureAwait(false);
                var text = before is null ? "" : await files.ReadTextAsync(path, ct).ConfigureAwait(false) ?? "";
                var lines = text.Replace("\r\n", "\n").Split('\n').Where(l => l.Trim().Length > 0).ToList();
                lines.Add(entry.ToLine());
                if (lines.Count > Keep) lines.RemoveRange(0, lines.Count - Keep);
                var next = new StringBuilder();
                foreach (var l in lines) next.Append(l).Append('\n');
                // Compare and swap: write only over the copy this append read.
                var now = await files.StatAsync(path, ct).ConfigureAwait(false);
                if (now?.Stamp != before?.Stamp) continue;
                await files.WriteTextAsync(path, next.ToString(), ct).ConfigureAwait(false);
                return null;
            }
            catch (MachineFilesException e) { return e.Message; }
        }
        return "the activity log kept changing; the entry wasn't added";
    }
}
