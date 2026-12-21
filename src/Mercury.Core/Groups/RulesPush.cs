namespace Mercury.Core.Groups;

public enum SoulBlockState { Current, Outdated, Missing, Unknown }

public enum PushOutcome { Updated, Added, AlreadyCurrent, SkippedOffline, Failed }

/// <summary>One member's agent: who, on which machine, and whether the machine answers.</summary>
public sealed record SoulTarget(string Key, string MemberName, string Profile, string HostId, string HostLabel, bool Online);

public sealed record SoulCheck(SoulTarget Target, SoulBlockState State, string? Note);

public sealed record PushResult(SoulTarget Target, PushOutcome Outcome, string? Note);

/// <summary>Reads and writes an agent's instructions (SOUL.md) on its machine; the app's is the machine's own soul route.</summary>
public interface ISoulStore
{
    Task<string> ReadAsync(string hostId, string profile, CancellationToken ct);

    Task WriteAsync(string hostId, string profile, string text, CancellationToken ct);
}

/// <summary>A group's block in an agent's instructions: <c>&lt;!-- collab-group:slug --&gt;</c> … <c>&lt;!-- /collab-group:slug --&gt;</c>.</summary>
public static class SoulBlocks
{
    private static string Norm(string text) => text.Replace("\r\n", "\n").Trim();

    private static (int Open, int Close)? Find(string soul, string groupKey)
    {
        var open = soul.IndexOf(GroupMembership.OpenMarker(groupKey), StringComparison.Ordinal);
        if (open < 0) return null;
        var close = soul.IndexOf(GroupMembership.CloseMarker(groupKey), open, StringComparison.Ordinal);
        return (open, close);
    }

    /// <summary>Whether the text between the markers is the current rules (line endings and edge blanks ignored).</summary>
    public static SoulBlockState State(string soul, string groupKey, string rules)
    {
        if (Find(soul, groupKey) is not { } at) return SoulBlockState.Missing;
        if (at.Close < 0) return SoulBlockState.Outdated;
        var start = at.Open + GroupMembership.OpenMarker(groupKey).Length;
        return Norm(soul[start..at.Close]) == Norm(rules) ? SoulBlockState.Current : SoulBlockState.Outdated;
    }

    /// <summary>The instructions with the group's block replaced by the current rules, or appended when there is none.
    /// A block opened but never closed is refused: replacing it could swallow the agent's own text.</summary>
    public static string Replace(string soul, string groupKey, string rules)
    {
        var block = GroupMembership.Block(groupKey, rules);
        if (Find(soul, groupKey) is not { } at) return GroupMembership.AppendBlock(soul, groupKey, rules)!;
        if (at.Close < 0) throw new InvalidOperationException("its group block has no closing marker; fix it in the agent's instructions");
        return soul[..at.Open] + block + soul[(at.Close + GroupMembership.CloseMarker(groupKey).Length)..];
    }
}

/// <summary>Checks and pushes a group's rules into its members' instructions, one member at a time.</summary>
public static class RulesPush
{
    public static Task<IReadOnlyList<SoulCheck>> CheckAsync(IReadOnlyList<SoulTarget> targets, ISoulStore store, string groupKey, string rules, CancellationToken ct = default) =>
        CheckAsync(targets, store, groupKey, _ => rules, ct);

    /// <summary>Checks each member against the rules rendered for it (a store group tells each bot where its board is on its own machine).</summary>
    public static async Task<IReadOnlyList<SoulCheck>> CheckAsync(IReadOnlyList<SoulTarget> targets, ISoulStore store, string groupKey, Func<SoulTarget, string> rulesFor, CancellationToken ct = default)
    {
        var checks = new List<SoulCheck>();
        foreach (var t in targets)
        {
            if (!t.Online) { checks.Add(new SoulCheck(t, SoulBlockState.Unknown, $"{t.HostLabel} is offline")); continue; }
            try { checks.Add(new SoulCheck(t, SoulBlocks.State(await store.ReadAsync(t.HostId, t.Profile, ct).ConfigureAwait(false), groupKey, rulesFor(t)), null)); }
            catch (Exception e) when (e is not OperationCanceledException) { checks.Add(new SoulCheck(t, SoulBlockState.Unknown, $"couldn't read its instructions: {e.Message}")); }
        }
        return checks;
    }

    /// <summary>The checks whose agent would be written: outdated or missing block.</summary>
    public static IReadOnlyList<SoulCheck> WillChange(IEnumerable<SoulCheck> checks) =>
        [.. checks.Where(c => c.Target.Online && c.State is SoulBlockState.Outdated or SoulBlockState.Missing).OrderBy(c => c.Target.HostLabel, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.Target.MemberName, StringComparer.OrdinalIgnoreCase)];

    /// <summary>Writes the rules into each member that needs them, reading its instructions again first. Offline members are skipped
    /// and named; one failing member never stops the others.</summary>
    public static Task<IReadOnlyList<PushResult>> ApplyAsync(IReadOnlyList<SoulCheck> checks, ISoulStore store, string groupKey, string rules,
        Action<PushResult>? progress = null, CancellationToken ct = default) =>
        ApplyAsync(checks, store, groupKey, _ => rules, progress, ct);

    /// <summary>As above, with the rules rendered for each member.</summary>
    public static async Task<IReadOnlyList<PushResult>> ApplyAsync(IReadOnlyList<SoulCheck> checks, ISoulStore store, string groupKey, Func<SoulTarget, string> rulesFor,
        Action<PushResult>? progress = null, CancellationToken ct = default)
    {
        var results = new List<PushResult>();
        foreach (var check in checks)
        {
            var t = check.Target;
            var rules = rulesFor(t);
            PushResult result;
            if (!t.Online) result = new(t, PushOutcome.SkippedOffline, $"Skipped {t.MemberName}: {t.HostLabel} is offline.");
            else if (check.State == SoulBlockState.Current) result = new(t, PushOutcome.AlreadyCurrent, null);
            else if (check.State == SoulBlockState.Unknown) result = new(t, PushOutcome.Failed, check.Note);
            else
            {
                try
                {
                    var soul = await store.ReadAsync(t.HostId, t.Profile, ct).ConfigureAwait(false);
                    var had = SoulBlocks.State(soul, groupKey, rules);
                    if (had == SoulBlockState.Current) result = new(t, PushOutcome.AlreadyCurrent, null);
                    else
                    {
                        await store.WriteAsync(t.HostId, t.Profile, SoulBlocks.Replace(soul, groupKey, rules), ct).ConfigureAwait(false);
                        result = new(t, had == SoulBlockState.Missing ? PushOutcome.Added : PushOutcome.Updated, null);
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    result = new(t, PushOutcome.Failed, e.Message);
                }
            }
            results.Add(result);
            progress?.Invoke(result);
        }
        return results;
    }
}
