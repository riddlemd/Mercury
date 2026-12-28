namespace Mercury.Core.Agents;

/// <summary>
/// Which of the agent page's reads are running or failed. A failed read is listed for a retry (the machine reconnecting, the
/// row's Retry), and a read already in flight never starts twice.
/// </summary>
public sealed class AgentPageReads
{
    private readonly Dictionary<string, string> _failed = [];
    private readonly HashSet<string> _running = [];

    /// <summary>Why each failed read failed; a row shows it until the read succeeds.</summary>
    public IReadOnlyDictionary<string, string> Failed => _failed;

    /// <summary>Marks the read running; false when it already is.</summary>
    public bool Start(string key) => _running.Add(key);

    /// <summary>The read ended: <paramref name="error"/> is why it failed, or null when it succeeded.</summary>
    public void Finish(string key, string? error)
    {
        _running.Remove(key);
        if (error is null) _failed.Remove(key);
        else _failed[key] = error;
    }

    /// <summary>The failed reads that are not running now.</summary>
    public IReadOnlyList<string> ToRetry() => [.. _failed.Keys.Where(k => !_running.Contains(k))];
}
