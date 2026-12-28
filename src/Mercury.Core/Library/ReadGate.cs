namespace Mercury.Core.Library;

/// <summary>One read at a time per key; a request that arrives while one runs is remembered, so the owner reads once more when it ends.</summary>
public sealed class ReadGate
{
    private readonly object _lock = new();
    private readonly HashSet<string> _running = [];
    private readonly HashSet<string> _again = [];

    public bool Busy { get { lock (_lock) return _running.Count > 0; } }

    /// <summary>True if the caller may read now; false means a read is running and one more will follow it.</summary>
    public bool TryStart(string key)
    {
        lock (_lock)
        {
            if (_running.Add(key)) return true;
            _again.Add(key);
            return false;
        }
    }

    /// <summary>Ends the read; true when a request came in meanwhile and the caller must read again.</summary>
    public bool Finish(string key)
    {
        lock (_lock)
        {
            _running.Remove(key);
            return _again.Remove(key);
        }
    }
}
