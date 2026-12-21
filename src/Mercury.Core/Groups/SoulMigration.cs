namespace Mercury.Core.Groups;

/// <summary>One member's agent: who, on which machine, and whether the machine answers.</summary>
public sealed record SoulTarget(string Key, string MemberName, string Profile, string HostId, string HostLabel, bool Online);

/// <summary>Reads and writes an agent's instructions (SOUL.md) on its machine; the app's is the machine's own soul route.</summary>
public interface ISoulStore
{
    Task<string> ReadAsync(string hostId, string profile, CancellationToken ct);

    Task WriteAsync(string hostId, string profile, string text, CancellationToken ct);
}

/// <summary>A member's rules file for the Mercury plugin, in the group store on its own machine (<c>docs/mercury-plugin.md</c>).</summary>
public interface IRulesFiles
{
    Task WriteAsync(SoulTarget target, string rules, CancellationToken ct);
}

public enum MoveOutcome { Moved, Skipped, Failed }

public sealed record MoveResult(SoulTarget Target, MoveOutcome Outcome, string? Note);

/// <summary>A group's block in an agent's instructions from before the plugin: <c>&lt;!-- collab-group:slug --&gt;</c> …
/// <c>&lt;!-- /collab-group:slug --&gt;</c>. Mercury only reads it and removes it now.</summary>
public static class SoulBlocks
{
    /// <summary>The instructions without the group's block and the blank lines around it; unchanged when there is none. A block
    /// opened but never closed is refused: removing it could swallow the agent's own text.</summary>
    public static string Remove(string soul, string groupKey)
    {
        var open = soul.IndexOf(GroupMembership.OpenMarker(groupKey), StringComparison.Ordinal);
        if (open < 0) return soul;
        var close = soul.IndexOf(GroupMembership.CloseMarker(groupKey), open, StringComparison.Ordinal);
        if (close < 0) throw new InvalidOperationException("its group block has no closing marker; fix it in the agent's instructions");
        var before = soul[..open].TrimEnd();
        var after = soul[(close + GroupMembership.CloseMarker(groupKey).Length)..].TrimStart('\r', '\n', ' ', '\t');
        if (before.Length == 0) return after;
        return after.Length == 0 ? before + "\n" : before + "\n\n" + after;
    }
}

/// <summary>
/// The one-time move of a group's rules out of members' SOUL.md, onto machines that have the Mercury plugin: find which members still
/// carry the block (reads only), then, after the person's confirm, write each one's rules file first and remove the block second.
/// A block that can't be removed leaves the file in place: the plugin skips a group whose marker is still in the SOUL.md, so the bot
/// never reads the rules twice.
/// </summary>
public static class SoulMigration
{
    /// <summary>The online members whose instructions still carry the group's block. An unreadable member is left out (asked again next time).</summary>
    public static async Task<IReadOnlyList<SoulTarget>> FindAsync(IReadOnlyList<SoulTarget> targets, ISoulStore souls, string groupKey, CancellationToken ct = default)
    {
        var found = new List<SoulTarget>();
        foreach (var t in targets.Where(t => t.Online))
        {
            try
            {
                if (GroupMembership.HasBlock(await souls.ReadAsync(t.HostId, t.Profile, ct).ConfigureAwait(false), groupKey)) found.Add(t);
            }
            catch (Exception e) when (e is not OperationCanceledException) { }
        }
        return found;
    }

    /// <summary>Moves each member: rules file, then the block out of its instructions (read again first). Offline members are skipped
    /// and named; one failing member never stops the others.</summary>
    public static async Task<IReadOnlyList<MoveResult>> MoveAsync(IReadOnlyList<SoulTarget> targets, ISoulStore souls, string groupKey, Func<SoulTarget, string> rulesFor, IRulesFiles files,
        Action<MoveResult>? progress = null, CancellationToken ct = default)
    {
        var results = new List<MoveResult>();
        foreach (var t in targets)
        {
            var result = t.Online ? await MoveOneAsync(t, souls, groupKey, rulesFor, files, ct).ConfigureAwait(false)
                : new MoveResult(t, MoveOutcome.Skipped, $"Skipped {t.MemberName}: {t.HostLabel} is offline.");
            results.Add(result);
            progress?.Invoke(result);
        }
        return results;
    }

    private static async Task<MoveResult> MoveOneAsync(SoulTarget t, ISoulStore souls, string groupKey, Func<SoulTarget, string> rulesFor, IRulesFiles files, CancellationToken ct)
    {
        try { await files.WriteAsync(t, rulesFor(t), ct).ConfigureAwait(false); }
        catch (Exception e) when (e is not OperationCanceledException) { return new(t, MoveOutcome.Failed, $"couldn't write its rules file: {e.Message}"); }
        try
        {
            var soul = await souls.ReadAsync(t.HostId, t.Profile, ct).ConfigureAwait(false);
            if (GroupMembership.HasBlock(soul, groupKey)) await souls.WriteAsync(t.HostId, t.Profile, SoulBlocks.Remove(soul, groupKey), ct).ConfigureAwait(false);
            return new(t, MoveOutcome.Moved, null);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return new(t, MoveOutcome.Failed, $"{e.Message} (its rules file is written; the plugin waits until the block is gone)");
        }
    }
}
