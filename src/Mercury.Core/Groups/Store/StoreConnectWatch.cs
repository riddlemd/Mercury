namespace Mercury.Core.Groups.Store;

/// <summary>Says when the group store should be read because a machine came online: This device or a remote connecting (or
/// reconnecting) since the last look. Other changes on a connected machine (its chat list, a status flicker) don't count.</summary>
public sealed class StoreConnectWatch
{
    private readonly object _lock = new();
    private HashSet<string> _connected = new(StringComparer.Ordinal);

    /// <summary>Records which machines are connected now; true when one of them wasn't at the last call.</summary>
    public bool Update(IEnumerable<string> connected)
    {
        var now = new HashSet<string>(connected, StringComparer.Ordinal);
        lock (_lock)
        {
            var arrived = now.Any(id => !_connected.Contains(id));
            _connected = now;
            return arrived;
        }
    }
}
