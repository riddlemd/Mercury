using Mercury.Core.Groups;
using Mercury.Core.Groups.Store;

namespace Mercury.App;

/// <summary>
/// The self-check's group fixtures: ONE in-memory machine (this Mac's stand-in, labelled "This device") holding the group store,
/// so a check group is a store group whose files live in memory. Nothing reaches a real machine, a real folder or the real
/// layout. <see cref="PutAsync"/> adds a group under a fixed key (as an import does), <see cref="Text"/> reads the home's
/// current text, <see cref="RemoveAsync"/> takes it away again.
/// </summary>
internal sealed class SelfCheckGroups : IDisposable
{
    private readonly Func<IReadOnlyList<StoreMachine>>? _before = GroupStoreService.CheckMachines;
    private readonly bool _pausedBefore = GroupStoreService.Paused;
    private readonly GroupsService _groups;

    public SelfCheckGroups(GroupsService groups)
    {
        _groups = groups;
        GroupStoreService.Paused = true;
        GroupStoreService.SettingsSyncOff = true;
        GroupStoreService.CheckMachines = Machines;
    }

    /// <summary>The stand-in machine's files (the store's home on "This device").</summary>
    public MemoryMachineFiles Local { get; } = new("/home/check/.hermes");

    /// <summary>Flip it to stage "no machine can hold the store".</summary>
    public bool Online { get; set; } = true;

    public IReadOnlyList<StoreMachine> Machines() =>
        [new("local", "This device", GroupMembership.ShortHost(GroupsService.LocalNames[0]), true, Online, Local, GroupsService.LocalNames)];

    /// <summary>Adds a group to the store under <paramref name="key"/>. Returns why not, or null.</summary>
    public async Task<string?> PutAsync(string key, string text)
    {
        var engine = _groups.Shared.Engine;
        var plan = await engine.PlanImportAsync([(key, text)], () => "c0ffee").ConfigureAwait(false);
        var results = await engine.ImportAsync(plan).ConfigureAwait(false);
        return results.Select(r => r.Problem).FirstOrDefault(p => p is not null);
    }

    /// <summary>The group's text on its home right now (what a write landed as), or empty.</summary>
    public string Text(string key) =>
        _groups.Shared.Find(key) is { } g ? Local.Read(StorePaths.GroupFile(Local.Home, g.Id)) ?? "" : "";

    /// <summary>Takes the group out of the store (its folder on the home) and reads the store again.</summary>
    public async Task RemoveAsync(string key)
    {
        if (_groups.Shared.Find(key) is { } g) await Local.DeleteAsync(StorePaths.GroupDir(Local.Home, g.Id), true).ConfigureAwait(false);
        await _groups.Shared.RefreshAsync().ConfigureAwait(false);
    }

    /// <summary>Back to what the run had before: the loop on, its machines as they were.</summary>
    public void Dispose()
    {
        GroupStoreService.CheckMachines = _before;
        GroupStoreService.Paused = _pausedBefore;
        GroupStoreService.SettingsSyncOff = false;
    }
}
