namespace Mercury.Core.Groups;

/// <summary>
/// Whether the Collab Groups list is still waiting for its first real read after Mercury starts. Machines take a while to
/// connect, and until one has been read an empty list would look like "no groups".
/// </summary>
public sealed class GroupsLoadState(DateTimeOffset start, TimeSpan giveUp)
{
    private bool _read;

    /// <summary>Counts a finished store read. Returns true the first time a read with a machine online lands.</summary>
    public bool ReadFinished(bool anyMachineOnline)
    {
        if (_read || !anyMachineOnline) return false;
        _read = true;
        return true;
    }

    // A read with every machine offline proves nothing, so loading only ends on a real read, shown groups or the give-up time.
    public bool Loading(DateTimeOffset now, bool anyGroups) => !_read && !anyGroups && now - start < giveUp;
}
