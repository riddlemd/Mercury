namespace Mercury.Core.Agents;

/// <summary>Tells a page which machines came online since it last looked, so a machine that dropped and came back is read again.</summary>
public sealed class ReconnectWatch
{
    private readonly HashSet<string> _online = [];

    /// <summary>Records who is online now; returns the machines that were not online at the last call (new, or back after a drop).</summary>
    public IReadOnlyList<string> Update(IEnumerable<(string Id, bool Online)> machines)
    {
        var now = machines.Where(m => m.Online).Select(m => m.Id).ToHashSet();
        var came = now.Where(id => !_online.Contains(id)).ToList();
        _online.Clear();
        _online.UnionWith(now);
        return came;
    }
}
