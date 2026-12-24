namespace Mercury.Core.Groups.Store;

/// <summary>A machine the store can reach (or knows of): its id and label in Mercury, how group files name it
/// (<see cref="FileName"/>: a remote's label, this Mac's short host name), whether it answers now, and its files.</summary>
public sealed record StoreMachine(string Id, string Label, string FileName, bool IsLocal, bool Online, IMachineFiles Files, IReadOnlyList<string>? Names = null)
{
    /// <summary>The machine is to hold a read-only copy of every group (it runs the Mercury plugin, whose agents should know the groups exist),
    /// member or not. Set from the plugin's state; a machine without it holds copies only of the groups it has members in.</summary>
    public bool WantsCopies { get; init; }

    /// <summary>Does a group file's machine name (a member's <c>machine</c>, the <c>home</c>) mean this machine? As the member
    /// resolver matches: the label, the file name or (this Mac) a host name, case-insensitively, domains dropped.</summary>
    public bool Is(string? machine)
    {
        if (string.IsNullOrWhiteSpace(machine)) return false;
        var m = Short(machine);
        return Short(Label) == m || Short(FileName) == m || (Names ?? []).Any(n => Short(n) == m);
    }

    private static string Short(string name)
    {
        var t = name.Trim();
        var dot = t.IndexOf('.');
        return (dot > 0 ? t[..dot] : t).ToLowerInvariant();
    }
}

public enum StoreState { Ok, NoStore, Offline, Error }

/// <summary>What a machine's store looks like from here: ok (with how many groups), no store yet, offline, or the error.</summary>
public sealed record MachineStoreStatus(string MachineId, string Label, StoreState State, string? Detail, int Groups);

/// <summary>One machine's copy of a group: the text, its meta, and the stamps they were read at.</summary>
public sealed record StoreCopy(string MachineId, string MachineLabel, string Text, GroupMeta? Meta, string GroupStamp, string? MetaStamp, double MtimeMs)
{
    public int Rev => Meta?.Rev ?? 0;

    public string? ClaimedHome { get; } = GroupFileParser.Parse(Text, "group.md").Group?.Home;
}

/// <summary>
/// A group as the store resolved it: the copy shown (the home's when it answers, else the freshest mirror), the home, the
/// revision and who wrote it, and why it is read-only right now (null when it can be edited). <see cref="Key"/> is the key
/// the rest of Mercury uses (tabs, order, instructions blocks): the imported file's key for an imported group, else the id.
/// </summary>
public sealed record StoreGroup(string Id, string Key, string Text, GroupFile? Group, string? Error, string Home, string? HomeMachineId,
    int Rev, string? UpdatedBy, DateTimeOffset? UpdatedAt, string SourceMachineId, string SourceLabel, string? ReadOnly, string? SplitBrain,
    IReadOnlyList<string> CopyMachines, IReadOnlyList<string> StaleMachines, string? ImportedFrom)
{
    public bool Editable => ReadOnly is null;

    /// <summary>Machines whose copy also claims to be home and was edited after the home last moved (a split brain): a write
    /// never covers them; making one of them home settles it.</summary>
    public IReadOnlyList<string> Rivals { get; init; } = [];
}

/// <summary>A new group's outcome: its key and home machine, or why it wasn't made.</summary>
public sealed record NewStoreGroup(string? Key, string? Home, string? Error);

/// <summary>A refused write: who changed the home since this Mercury read it, and when.</summary>
public sealed record StoreConflict(string By, DateTimeOffset? At, string Message);

/// <summary>A write's outcome: null refusal = written.</summary>
public sealed record StoreWriteResult(string? Refusal, StoreConflict? Conflict = null)
{
    public bool Ok => Refusal is null;

    public static readonly StoreWriteResult Done = new((string?)null);
}

/// <summary>One picked group file as an import would write it: the id it gets, its home and the files on each machine.</summary>
public sealed record ImportItem(string Key, string Name, string Text, string Id, string? HomeMachineId, string HomeLabel,
    IReadOnlyList<(string Machine, string Path)> Writes, string? Problem);

/// <summary>
/// Mercury's own collab-group store, kept ON the Hermes machines through each one's dashboard file API (no extra service, no
/// shared drive). Each group has a home machine holding the authoritative copy; writes go to the home guarded by the file's
/// stamp and the meta's revision (compare and swap: a copy that moved since this Mercury read it refuses the write and says
/// who changed it), then are copied to every other member machine that answers (mirrors). Each member's bot edits only its
/// own board section, in the copy on its own machine; <see cref="BoardMerge"/> folds those sections into the home. When the
/// home is offline the freshest mirror is shown read-only; making another machine home moves it with a new revision.
/// Rules: <c>docs/collab-groups.md</c> § Group store; routes: <c>docs/group-store-protocol.md</c>.
/// </summary>
public sealed class HermesGroupStore(Func<IReadOnlyList<StoreMachine>> machines, Func<InstanceIdentity> me, Func<DateTimeOffset>? now = null)
{
    private readonly Func<DateTimeOffset> _now = now ?? (() => DateTimeOffset.UtcNow);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _lock = new();
    private readonly Dictionary<string, string> _homes = [];
    private readonly Dictionary<(string Id, string Machine), StoreCopy> _copies = [];
    private readonly Dictionary<string, StoreConflict> _conflicts = [];
    private readonly Dictionary<string, IReadOnlyList<MemberLink>> _links = [];
    private IReadOnlyList<StoreMachine> _machines = [];
    private IReadOnlyList<StoreGroup> _groups = [];
    private IReadOnlyList<MachineStoreStatus> _statuses = [];
    private string _signature = "";

    /// <summary>Raised (on any thread) when a group, a machine's store state or a conflict changed.</summary>
    public event Action? Changed;

    public IReadOnlyList<StoreGroup> Groups { get { lock (_lock) return _groups; } }

    public IReadOnlyList<MachineStoreStatus> Machines { get { lock (_lock) return _statuses; } }

    public StoreGroup? Find(string idOrKey) => Groups.FirstOrDefault(g => g.Id == idOrKey) ?? Groups.FirstOrDefault(g => g.Key == idOrKey);

    /// <summary>The last refused write of a group (cleared by a reload or a write that lands).</summary>
    public StoreConflict? Conflict(string id) { lock (_lock) return _conflicts.GetValueOrDefault(id); }

    /// <summary>The file keys of imported group files (an imported group keeps its file's key).</summary>
    public IReadOnlySet<string> ImportedKeys => Groups.Select(g => g.ImportedFrom).OfType<string>().ToHashSet(StringComparer.Ordinal);

    /// <summary>A machine's root Hermes home, once the store has asked it.</summary>
    public string? HomeOf(string machineId) { lock (_lock) return _homes.GetValueOrDefault(machineId); }

    /// <summary>The board file of a group ON a given machine (each bot edits the copy on its own machine).</summary>
    public string? BoardPath(string id, string machineId) => HomeOf(machineId) is { } home ? StorePaths.GroupFile(home, id) : null;

    // ---- reading: discovery, resolution, upkeep ----

    /// <summary>Reads every machine's store (a stat per file; text only when a stamp moved), resolves each group, folds bots'
    /// board edits into the home and brings stale mirrors up to date. The sync loop runs this every ~2 min.</summary>
    public async Task RefreshAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await DiscoverAsync(ct).ConfigureAwait(false);
            foreach (var g in Groups.Where(g => g.Editable)) await UpkeepAsync(g, ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
        Announce();
    }

    /// <summary>Forgets a refused write and reads again (the conflict notice's Reload).</summary>
    public Task ReloadAsync(string id, CancellationToken ct = default)
    {
        lock (_lock) _conflicts.Remove(id);
        return RefreshAsync(ct);
    }

    private async Task DiscoverAsync(CancellationToken ct)
    {
        var list = machines();
        var statuses = new MachineStoreStatus[list.Count];
        var found = new List<StoreCopy>[list.Count];
        await Task.WhenAll(list.Select(async (m, i) =>
        {
            found[i] = [];
            if (!m.Online) { statuses[i] = new(m.Id, m.Label, StoreState.Offline, null, 0); return; }
            try
            {
                var home = await m.Files.HomeAsync(ct).ConfigureAwait(false);
                lock (_lock) _homes[m.Id] = home;
                var dirs = await m.Files.ListAsync(StorePaths.Groups(home), ct).ConfigureAwait(false);
                if (dirs is null) { statuses[i] = new(m.Id, m.Label, StoreState.NoStore, null, 0); return; }
                foreach (var dir in dirs.Where(d => d.IsDirectory && StorePaths.ValidId(d.Name)))
                    if (await ReadCopyAsync(m, home, dir.Name, ct).ConfigureAwait(false) is { } copy) found[i].Add(copy);
                statuses[i] = new(m.Id, m.Label, StoreState.Ok, null, found[i].Count);
            }
            catch (MachineFilesException e) { statuses[i] = new(m.Id, m.Label, StoreState.Error, e.Message, 0); }
        })).ConfigureAwait(false);
        lock (_lock)
        {
            _machines = list;
            _statuses = statuses;
            // A copy on a machine that answered and no longer has it is gone; copies on machines that didn't answer aren't shown.
            var answered = statuses.Where(s => s.State is StoreState.Ok or StoreState.NoStore).Select(s => s.MachineId).ToHashSet();
            foreach (var key in _copies.Keys.Where(k => answered.Contains(k.Machine)).ToList()) _copies.Remove(key);
            foreach (var copy in found.SelectMany(f => f)) _copies[(Id(copy), copy.MachineId)] = copy;
            _groups = Resolve();
        }
    }

    private static string Id(StoreCopy c) => c.Meta?.Id ?? GroupFileParser.Parse(c.Text, "group.md").Group?.Id ?? "";

    private async Task<StoreCopy?> ReadCopyAsync(StoreMachine m, string home, string id, CancellationToken ct)
    {
        var groupStat = await m.Files.StatAsync(StorePaths.GroupFile(home, id), ct).ConfigureAwait(false);
        if (groupStat is null) return null;
        var metaStat = await m.Files.StatAsync(StorePaths.Meta(home, id), ct).ConfigureAwait(false);
        StoreCopy? cached;
        lock (_lock) cached = _copies.GetValueOrDefault((id, m.Id));
        if (cached is not null && cached.GroupStamp == groupStat.Stamp && cached.MetaStamp == metaStat?.Stamp) return cached;
        var text = await m.Files.ReadTextAsync(StorePaths.GroupFile(home, id), ct).ConfigureAwait(false);
        if (text is null) return null;
        var meta = metaStat is null ? null : GroupMeta.Parse(await m.Files.ReadTextAsync(StorePaths.Meta(home, id), ct).ConfigureAwait(false));
        // A copy whose meta is missing or names another group counts as revision 0 of the folder's id.
        if (meta is null || meta.Id != id) meta = new GroupMeta(id, 0, "", "", null, null, new Dictionary<string, string>());
        return new StoreCopy(m.Id, m.Label, text, meta, groupStat.Stamp, metaStat?.Stamp, groupStat.MtimeMs);
    }

    private StoreMachine? Machine(string? machineIdOrName) =>
        _machines.FirstOrDefault(m => m.Id == machineIdOrName) ?? _machines.FirstOrDefault(m => m.Is(machineIdOrName));

    private bool Answers(string machineId) => _statuses.Any(s => s.MachineId == machineId && s.State is StoreState.Ok or StoreState.NoStore);

    // Called under _lock: every group from the copies of the machines that answered.
    private List<StoreGroup> Resolve()
    {
        var groups = new List<StoreGroup>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var byId in _copies.Values.Where(c => Answers(c.MachineId)).GroupBy(Id).Where(g => g.Key.Length > 0).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var copies = byId.ToList();
            var id = byId.Key;
            bool Claims(StoreCopy c) => c.ClaimedHome is { } h && Machine(c.MachineId)?.Is(h) == true;
            var best = copies.OrderByDescending(c => c.Rev).ThenByDescending(Claims).ThenBy(c => c.Meta?.InstanceId ?? "", StringComparer.Ordinal)
                .ThenBy(c => c.MachineLabel, StringComparer.Ordinal).First();
            var home = best.ClaimedHome ?? best.MachineLabel;
            var homeMachine = Machine(home);
            var homeCopy = homeMachine is null ? null : copies.FirstOrDefault(c => c.MachineId == homeMachine.Id);
            var homeSince = best.Meta?.HomeSinceRev ?? 0;

            // Two machines that each hold a copy naming themselves home: the higher revision wins, a tie goes to the lower instance
            // id. A loser not edited since the home moved is just the old home coming back (a stale mirror); one edited after it
            // is a real split brain: it is shown, and left alone until the person makes one of them home.
            var rivals = copies.Where(c => Claims(c) && c.MachineId != homeMachine?.Id && (c.Rev == best.Rev || (homeSince > 0 && c.Rev >= homeSince))).ToList();
            string? split = null;
            if (rivals.Count > 0)
            {
                var all = rivals.Prepend(best).DistinctBy(c => c.MachineId).Select(c => $"{c.MachineLabel} (rev {c.Rev})");
                split = $"Two machines claim to be this group's home: {string.Join(" and ", all)}. Showing {home}'s copy (the higher revision; a tie goes to the lower instance id). Make one of them home to settle it.";
            }

            string? readOnly = null;
            if (homeMachine is null) readOnly = $"Home ({home}) isn't a machine Mercury is connected to: read-only. Make a connected machine home to edit.";
            else if (!homeMachine.Online || !Answers(homeMachine.Id)) readOnly = $"Home ({home}) offline: read-only until it is back, or make another machine home.";
            else if (homeCopy is null) readOnly = $"Home ({home}) has no copy of this group: read-only. Make a machine that has one home.";
            else if (homeCopy.Rev < best.Rev) readOnly = $"Home ({home}) holds an older copy (rev {homeCopy.Rev}) than {best.MachineLabel} (rev {best.Rev}): read-only. Make {best.MachineLabel} home to go on.";
            var source = readOnly is null ? homeCopy! : best;

            var importedFrom = copies.Select(c => c.Meta?.ImportedFrom).FirstOrDefault(k => !string.IsNullOrEmpty(k));
            var key = importedFrom is { } k2 && keys.Add(k2) ? k2 : id;
            if (key == id) keys.Add(id);
            var group = GroupFileParser.Parse(source.Text, key + ".md");
            var memberMachines = (group.Group?.Members ?? []).Select(m => Machine(m.Machine)).OfType<StoreMachine>();
            var stale = memberMachines.Concat(copies.Select(c => Machine(c.MachineId)).OfType<StoreMachine>()).Concat(_machines.Where(m => m.WantsCopies))
                .Where(m => m.Id != homeMachine?.Id && m.Online && Answers(m.Id)).DistinctBy(m => m.Id)
                .Where(m => copies.FirstOrDefault(c => c.MachineId == m.Id) is not { } c || (c.Rev < source.Rev && !rivals.Contains(c)))
                .Select(m => m.Id).ToList();
            groups.Add(new StoreGroup(id, key, source.Text, group.Group, group.Error, home, homeMachine?.Id, source.Rev,
                source.Meta?.InstanceName is { Length: > 0 } by ? by : null, source.Meta?.UpdatedAt, source.MachineId, source.MachineLabel,
                readOnly, split, [.. copies.Select(c => c.MachineId)], stale, importedFrom) { Rivals = [.. rivals.Select(c => c.MachineId)] });
        }
        return groups;
    }

    private void Announce()
    {
        string signature;
        lock (_lock)
            signature = string.Join('\n', _groups.Select(g => $"{g.Id}|{g.Rev}|{g.SourceMachineId}|{g.ReadOnly}|{g.SplitBrain}|{g.StaleMachines.Count}|{g.Text.GetHashCode()}|{g.UpdatedAt}"))
                + "#" + string.Join('\n', _statuses.Select(s => $"{s.MachineId}|{s.State}|{s.Groups}|{s.Detail}"))
                + "#" + string.Join('\n', _conflicts.Select(c => $"{c.Key}|{c.Value.Message}"))
                + "#" + string.Join('\n', _links.Select(l => $"{l.Key}|{string.Join(',', l.Value.Where(x => x.Kind == MemberLinkKind.NotFound).Select(x => x.Member.Label))}"));
        if (signature == _signature) return;
        _signature = signature;
        Changed?.Invoke();
    }

    // Bots' board edits on their mirrors go into the home (one write), else stale mirrors get the home's copy (no new revision).
    private async Task UpkeepAsync(StoreGroup g, CancellationToken ct)
    {
        if (g.Group is null || g.HomeMachineId is null) return;
        Dictionary<string, string> recorded;
        List<MirrorBoard> boards;
        bool direct;
        lock (_lock)
        {
            var homeCopy = _copies.GetValueOrDefault((g.Id, g.HomeMachineId));
            recorded = new(homeCopy?.Meta?.Boards ?? new Dictionary<string, string>());
            boards = [.. MirrorBoards(g, (id, machine) => _copies.GetValueOrDefault((id, machine))?.Text)];
            // The home's group.md moved since Mercury last wrote it (its own member's bot edited its section there, or a person):
            // that edit is copied to the mirrors as a new revision.
            direct = homeCopy?.Meta?.GroupStamp is { Length: > 0 } written && written != homeCopy.GroupStamp;
        }
        if (direct || BoardMerge.Merge(g.Text, boards, recorded).Changed)
        {
            await CommitCoreAsync(g.Id, t => t, "board", direct ? $"Edited on {g.Home} directly; copied to the mirrors" : null, ct, force: direct).ConfigureAwait(false);
            return;
        }
        if (g.StaleMachines.Count > 0) await RefreshMirrorsAsync(g, ct).ConfigureAwait(false);
    }

    // Each member on another machine than the home, with that machine's copy of the group.
    private IEnumerable<MirrorBoard> MirrorBoards(StoreGroup g, Func<string, string, string?> textOn)
    {
        foreach (var member in g.Group?.Members ?? [])
        {
            if (Machine(member.Machine) is not { } m || m.Id == g.HomeMachineId) continue;
            if (textOn(g.Id, m.Id) is { } text) yield return new MirrorBoard(MemberKey(member), BoardSections.NameIn(g.Text, member), text);
        }
    }

    public static string MemberKey(GroupMember m) => $"{m.Profile}@{m.Machine}";

    private async Task RefreshMirrorsAsync(StoreGroup g, CancellationToken ct)
    {
        var home = Machine(g.HomeMachineId)!;
        var homePath = HomeOf(home.Id)!;
        try
        {
            // The home is re-checked before every write: a commit that lands meanwhile makes this pass stale, and the next one redoes it.
            async Task<GroupMeta?> CurrentAsync()
            {
                if ((await home.Files.StatAsync(StorePaths.GroupFile(homePath, g.Id), ct).ConfigureAwait(false))?.Stamp != Seen(g)?.GroupStamp) return null;
                var m = GroupMeta.Parse(await home.Files.ReadTextAsync(StorePaths.Meta(homePath, g.Id), ct).ConfigureAwait(false));
                return m is null || m.Rev != g.Rev ? null : m;
            }
            if (await CurrentAsync().ConfigureAwait(false) is not { } meta) return;
            var targets = g.StaleMachines.Select(Machine).OfType<StoreMachine>().ToList();
            var (boards, _) = await MirrorAsync(g.Id, targets, g.Text, meta, g.Group, ct, async () => await CurrentAsync().ConfigureAwait(false) is not null, CachedStamps(g.Id)).ConfigureAwait(false);
            if (!boards.OrderBy(p => p.Key).SequenceEqual(meta.Boards.OrderBy(p => p.Key)) && await CurrentAsync().ConfigureAwait(false) is not null)
            {
                var updated = meta with { Boards = boards };
                await home.Files.WriteTextAsync(StorePaths.Meta(homePath, g.Id), updated.ToText(), ct).ConfigureAwait(false);
            }
            await DiscoverAsync(ct).ConfigureAwait(false);
        }
        catch (MachineFilesException) { }
    }

    // The group file stamp of each machine's copy as last read.
    private Dictionary<string, string> CachedStamps(string id)
    {
        lock (_lock) return _copies.Where(c => c.Key.Item1 == id).ToDictionary(c => c.Key.Item2, c => c.Value.GroupStamp);
    }

    private StoreCopy? Seen(StoreGroup g) { lock (_lock) return _copies.GetValueOrDefault((g.Id, g.SourceMachineId)); }

    // Writes the text and meta to each target machine; returns the boards map with the hashes of what landed, and the failures.
    private async Task<(Dictionary<string, string> Boards, List<string> Failed)> MirrorAsync(string id, IReadOnlyList<StoreMachine> targets, string text, GroupMeta meta, GroupFile? group, CancellationToken ct, Func<Task<bool>>? stillCurrent = null, IReadOnlyDictionary<string, string>? readStamps = null)
    {
        var boards = new Dictionary<string, string>(meta.Boards, StringComparer.Ordinal);
        var failed = new List<string>();
        foreach (var m in targets)
        {
            try
            {
                if (stillCurrent is not null && !await stillCurrent().ConfigureAwait(false)) return (boards, failed);
                var home = await m.Files.HomeAsync(ct).ConfigureAwait(false);
                lock (_lock) _homes[m.Id] = home;
                await m.Files.MkdirAsync(StorePaths.GroupDir(home, id), ct).ConfigureAwait(false);
                // A machine with no member in the group holds a read-only copy: the meta says so, and an edit made there is never merged
                // back or waited for, only overwritten.
                var readOnly = !(group?.Members ?? []).Any(member => Machine(member.Machine)?.Id == m.Id);
                // A mirror changed since it was read (its bot edited its section): left for the next merge pass, never overwritten.
                if (!readOnly && readStamps is not null && readStamps.TryGetValue(m.Id, out var readStamp)
                    && (await m.Files.StatAsync(StorePaths.GroupFile(home, id), ct).ConfigureAwait(false))?.Stamp != readStamp)
                {
                    failed.Add($"{m.Label} (edited there meanwhile; merged next pass)");
                    continue;
                }
                await m.Files.WriteTextAsync(StorePaths.GroupFile(home, id), text, ct).ConfigureAwait(false);
                await m.Files.WriteTextAsync(StorePaths.Meta(home, id), (readOnly ? meta with { ReadOnlyCopy = true } : meta).ToText(), ct).ConfigureAwait(false);
                // Only what really landed on a machine is recorded: a failed copy keeps the old hash, so the stale text
                // there is never mistaken for its bot's own edit.
                foreach (var member in group?.Members ?? [])
                    if (Machine(member.Machine)?.Id == m.Id) boards[MemberKey(member)] = BoardSections.Hash(BoardSections.Section(text, BoardSections.NameIn(text, member)));
            }
            catch (MachineFilesException e) { failed.Add($"{m.Label} ({e.Message})"); }
        }
        return (boards, failed);
    }

    // ---- writing through the home ----

    /// <summary>Applies <paramref name="change"/> to the group's text and writes it through its home: refused when the home is
    /// offline, or when the home's copy moved since this Mercury read it (another Mercury, or a direct edit), saying who and when.
    /// Bots' board edits on the mirrors are folded in, the result is copied to every member machine that answers, and the
    /// activity log gets a line.</summary>
    public async Task<StoreWriteResult> EditAsync(string id, Func<string, string> change, string action, string? detail = null, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        StoreWriteResult result;
        try { result = await CommitCoreAsync(id, change, action, detail, ct).ConfigureAwait(false); }
        finally { _gate.Release(); }
        Announce();
        return result;
    }

    private async Task<StoreWriteResult> CommitCoreAsync(string id, Func<string, string> change, string action, string? detail, CancellationToken ct, bool force = false)
    {
        if (Find(id) is not { } g) return new("This group is no longer in the store.");
        if (g.ReadOnly is { } why) return new(why);
        var home = Machine(g.HomeMachineId)!;
        var homePath = HomeOf(home.Id)!;
        var seen = Seen(g)!;
        var me1 = me();
        try
        {
            // Compare: the home's copy must be the one this Mercury read (same file stamp, same revision).
            var (meta, refused) = await CompareHomeAsync(home, homePath, id, seen, ct).ConfigureAwait(false);
            if (refused is not null) return refused;

            string changed;
            try { changed = change(seen.Text); }
            catch (GroupEditException e) { return new(e.Message); }
            // Fold in bots' own board sections from their machines (read now, so a write never covers one).
            var mirrors = new List<MirrorBoard>();
            var readStamps = CachedStamps(id);
            foreach (var member in g.Group?.Members ?? [])
            {
                if (Machine(member.Machine) is not { } m || m.Id == home.Id || !m.Online) continue;
                try
                {
                    var mHome = await m.Files.HomeAsync(ct).ConfigureAwait(false);
                    // Stat first: an edit landing after this read moves the stamp, and the copy below then skips this mirror.
                    if ((await m.Files.StatAsync(StorePaths.GroupFile(mHome, id), ct).ConfigureAwait(false))?.Stamp is { } stamp) readStamps[m.Id] = stamp;
                    if (await m.Files.ReadTextAsync(StorePaths.GroupFile(mHome, id), ct).ConfigureAwait(false) is { } t) mirrors.Add(new MirrorBoard(MemberKey(member), BoardSections.NameIn(changed, member), t));
                }
                catch (MachineFilesException) { }
            }
            // The mirror reads above are slow: compare again right before the write so an edit landing meanwhile is a conflict.
            (meta, refused) = await CompareHomeAsync(home, homePath, id, seen, ct).ConfigureAwait(false);
            if (refused is not null) return refused;
            var merged = BoardMerge.Merge(changed, mirrors, meta.Boards);
            var text = merged.Text;
            if (text == seen.Text && !force) return StoreWriteResult.Done;
            var parsed = GroupFileParser.Parse(text, "group.md");
            if (parsed.Group is null) return new($"The change would leave the group unreadable: {parsed.Error}");

            // Swap: group.md first, then the copies, then the meta that records the new revision.
            await home.Files.WriteTextAsync(StorePaths.GroupFile(homePath, id), text, ct).ConfigureAwait(false);
            var newStat = await home.Files.StatAsync(StorePaths.GroupFile(homePath, id), ct).ConfigureAwait(false);
            var next = new GroupMeta(id, meta.Rev + 1, me1.Id, me1.Name, _now(), newStat?.Stamp, meta.Boards, meta.HomeSinceRev, meta.ImportedFrom);
            var targets = MirrorTargets(g, parsed.Group, home.Id);
            var (boards, failed) = await MirrorAsync(id, targets, text, next, parsed.Group, ct, readStamps: readStamps).ConfigureAwait(false);
            next = next with { Boards = boards };
            await home.Files.WriteTextAsync(StorePaths.Meta(homePath, id), next.ToText(), ct).ConfigureAwait(false);
            lock (_lock) _conflicts.Remove(id);

            var said = detail ?? (merged.Changed ? $"Board: {string.Join(", ", merged.Taken)} (from their machines)" : "Changed the group");
            if (merged.Changed && detail is not null) said += $"; board: {string.Join(", ", merged.Taken)}";
            if (failed.Count > 0) said += $"; not copied to {string.Join(", ", failed)}";
            await ActivityLog.AppendAsync(home.Files, StorePaths.Activity(homePath, id), new ActivityEntry(_now(), me1.Name, action, said), ct: ct).ConfigureAwait(false);
            await DiscoverAsync(ct).ConfigureAwait(false);
            return StoreWriteResult.Done;
        }
        catch (MachineFilesException e)
        {
            return new($"Couldn't write to {home.Label}: {e.Message}");
        }
    }

    private async Task<(GroupMeta Meta, StoreWriteResult? Refused)> CompareHomeAsync(StoreMachine home, string homePath, string id, StoreCopy seen, CancellationToken ct)
    {
        var stat = await home.Files.StatAsync(StorePaths.GroupFile(homePath, id), ct).ConfigureAwait(false);
        var meta = GroupMeta.Parse(await home.Files.ReadTextAsync(StorePaths.Meta(homePath, id), ct).ConfigureAwait(false))
            ?? new GroupMeta(id, 0, "", "", null, null, new Dictionary<string, string>());
        if (stat?.Stamp == seen.GroupStamp && meta.Rev == seen.Rev) return (meta, null);
        var byOther = meta.Rev != seen.Rev && meta.InstanceName.Length > 0;
        var by = byOther ? meta.InstanceName : $"an edit on {home.Label} outside Mercury";
        DateTimeOffset? at = byOther ? meta.UpdatedAt : stat is { MtimeMs: > 0 } s ? DateTimeOffset.FromUnixTimeMilliseconds((long)s.MtimeMs) : null;
        var conflict = new StoreConflict(by, at, $"Changed by {by} {StoreText.Ago(at, _now())}: reload, then make your change again.".Replace("  ", " "));
        lock (_lock) _conflicts[id] = conflict;
        return (meta, new(conflict.Message, conflict));
    }

    // Every member machine and every machine that already holds a copy, except the home and split-brain rivals, that answers now.
    private List<StoreMachine> MirrorTargets(StoreGroup g, GroupFile group, string homeId) =>
    [
        .. group.Members.Select(m => Machine(m.Machine)).OfType<StoreMachine>()
            .Concat(g.CopyMachines.Select(Machine).OfType<StoreMachine>())
            .Concat(_machines.Where(m => m.WantsCopies))
            .Where(m => m.Id != homeId && m.Online && !g.Rivals.Contains(m.Id)).DistinctBy(m => m.Id),
    ];

    /// <summary>Moves the group's home to <paramref name="machineId"/>: the freshest copy (with members' board sections from their
    /// own machines) is written there with <c>home:</c> set and a revision above every copy's, then copied to the others.</summary>
    public async Task<StoreWriteResult> MakeHomeAsync(string id, string machineId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Find(id) is not { } g) return new("This group is no longer in the store.");
            if (Machine(machineId) is not { Online: true } target) return new("That machine isn't connected.");
            var me1 = me();
            List<StoreCopy> copies;
            lock (_lock) copies = [.. _copies.Values.Where(c => Id(c) == id && Answers(c.MachineId))];
            var source = copies.First(c => c.MachineId == g.SourceMachineId);
            var maxRev = copies.Max(c => c.Rev);
            var recorded = source.Meta?.Boards ?? new Dictionary<string, string>();
            var boards = new List<MirrorBoard>();
            foreach (var member in g.Group?.Members ?? [])
                if (Machine(member.Machine) is { } m && m.Id != g.SourceMachineId && copies.FirstOrDefault(c => c.MachineId == m.Id) is { } c)
                    boards.Add(new MirrorBoard(MemberKey(member), BoardSections.NameIn(source.Text, member), c.Text));
            string text;
            try { text = GroupFileEditor.SetStoreKeys(BoardMerge.Merge(source.Text, boards, recorded).Text, id, target.FileName); }
            catch (GroupEditException e) { return new(e.Message); }
            var group = GroupFileParser.Parse(text, "group.md").Group;
            var rev = maxRev + 1;
            var meta = new GroupMeta(id, rev, me1.Id, me1.Name, _now(), null, recorded, rev, source.Meta?.ImportedFrom);
            try
            {
                var targetHome = await target.Files.HomeAsync(ct).ConfigureAwait(false);
                await target.Files.MkdirAsync(StorePaths.GroupDir(targetHome, id), ct).ConfigureAwait(false);
                await target.Files.WriteTextAsync(StorePaths.GroupFile(targetHome, id), text, ct).ConfigureAwait(false);
                meta = meta with { GroupStamp = (await target.Files.StatAsync(StorePaths.GroupFile(targetHome, id), ct).ConfigureAwait(false))?.Stamp };
                var others = MirrorTargets(g with { CopyMachines = [.. copies.Select(c => c.MachineId)], Rivals = [] }, group!, target.Id);
                var (newBoards, failed) = await MirrorAsync(id, others, text, meta, group, ct).ConfigureAwait(false);
                meta = meta with { Boards = newBoards };
                await target.Files.WriteTextAsync(StorePaths.Meta(targetHome, id), meta.ToText(), ct).ConfigureAwait(false);
                var said = $"Home moved from {g.Home} to {target.FileName} (rev {rev})" + (failed.Count > 0 ? $"; not copied to {string.Join(", ", failed)}" : "");
                await ActivityLog.AppendAsync(target.Files, StorePaths.Activity(targetHome, id), new ActivityEntry(_now(), me1.Name, "make-home", said), ct: ct).ConfigureAwait(false);
                lock (_lock) _conflicts.Remove(id);
                await DiscoverAsync(ct).ConfigureAwait(false);
                return StoreWriteResult.Done;
            }
            catch (MachineFilesException e) { return new($"Couldn't write to {target.Label}: {e.Message}"); }
        }
        finally
        {
            _gate.Release();
            Announce();
        }
    }

    // ---- new groups and the import of picked group files ----

    /// <summary>Why a group can't be made: no connected machine can hold the store.</summary>
    public const string NoMachineForStore = "No machine can hold the group store yet. Connect a Hermes machine, then try again.";

    /// <summary>The home a group gets: its leader's machine, else its first member's, else this Mac.</summary>
    public StoreMachine? DefaultHome(GroupFile group)
    {
        var lead = group.Options.Leader is { } leader ? group.Members.FirstOrDefault(m => m.Means(leader)) : null;
        var member = lead ?? group.Members.FirstOrDefault();
        var list = machines();
        return (member is null ? null : list.FirstOrDefault(m => m.Is(member.Machine))) ?? (member is null ? list.FirstOrDefault(m => m.IsLocal) : null);
    }

    /// <summary>Where a new group goes: <see cref="DefaultHome"/> (its leader's machine, else its first member's, else this Mac) when
    /// that machine answers, else the first machine that does; null when none can hold a store.</summary>
    public StoreMachine? HomeForNew() => machines().FirstOrDefault(m => m.IsLocal && m.Online) ?? machines().FirstOrDefault(m => m.Online);

    /// <inheritdoc cref="HomeForNew()"/>
    public StoreMachine? HomeForNew(GroupFile group) =>
        DefaultHome(group) is { Online: true } home ? home : machines().FirstOrDefault(m => m.Online);

    /// <summary>Makes a new group from the person's defaults: its text from the rules template, its id from the name, its home from
    /// <see cref="HomeForNew"/>; written home first, then the mirrors, with a <c>create</c> activity entry. Refused (nothing written)
    /// with <see cref="NoMachineForStore"/> when no machine can hold the store.</summary>
    public async Task<NewStoreGroup> CreateNewAsync(string name, string? goal, string? repo, CollabDefaults defaults, Func<string>? random = null, CancellationToken ct = default)
    {
        var clean = string.Join(' ', name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (clean.Length == 0 || GroupMembership.Slug(clean).Length == 0) return new(null, null, "Give the group a name with at least one letter or number.");
        var text = GroupTemplates.NewFile(clean, goal, repo, defaults.Template, defaults.NewOptions());
        var parsed = GroupFileParser.Parse(text, "group.md");
        if (parsed.Group is null) return new(null, null, parsed.Error);
        if (HomeForNew(parsed.Group) is not { } home) return new(null, null, NoMachineForStore);
        var id = StorePaths.NewId(clean, random);
        string? problem;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_lock) _machines = machines();
            problem = await CreateCoreAsync(text, id, home.Id, null, "create", $"Created “{clean}”", ct).ConfigureAwait(false);
            if (problem is null) await DiscoverAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
            Announce();
        }
        return problem is null ? new(id, home.FileName, null) : new(null, null, problem);
    }

    /// <summary>What importing these group files would write where (read-only: nothing is written). A group already imported,
    /// one that can't be read and one whose home doesn't answer are listed with the reason and skipped.</summary>
    public async Task<IReadOnlyList<ImportItem>> PlanImportAsync(IEnumerable<(string Key, string Text)> files, Func<string>? random = null, CancellationToken ct = default)
    {
        var items = new List<ImportItem>();
        var imported = ImportedKeys;
        var list = machines();
        foreach (var (key, text) in files)
        {
            var parsed = GroupFileParser.Parse(text, key + ".md");
            var name = parsed.Group?.Name ?? key;
            var id = StorePaths.ValidId(parsed.Group?.Id) && Find(parsed.Group!.Id!) is null ? parsed.Group.Id! : StorePaths.NewId(name, random);
            if (imported.Contains(key)) { items.Add(new(key, name, text, id, null, "", [], "already imported")); continue; }
            if (parsed.Group is not { } group) { items.Add(new(key, name, text, id, null, "", [], $"can't be read: {parsed.Error}")); continue; }
            var home = DefaultHome(group);
            if (home is null) { items.Add(new(key, name, text, id, null, group.Members.FirstOrDefault()?.Machine ?? "", [], "its home machine isn't connected in Mercury")); continue; }
            if (!home.Online) { items.Add(new(key, name, text, id, home.Id, home.FileName, [], $"its home ({home.Label}) is offline")); continue; }
            var writes = new List<(string, string)>();
            foreach (var m in new[] { home }.Concat(group.Members.Select(x => list.FirstOrDefault(l => l.Is(x.Machine))).OfType<StoreMachine>().Where(x => x.Online && x.Id != home.Id)).DistinctBy(x => x.Id))
            {
                try { writes.Add((m.Label, StorePaths.GroupFile(await m.Files.HomeAsync(ct).ConfigureAwait(false), id))); }
                catch (MachineFilesException e) { writes.Add((m.Label, $"(unreachable: {e.Message})")); }
            }
            items.Add(new(key, name, text, id, home.Id, home.FileName, writes, null));
        }
        return items;
    }

    /// <summary>Writes each planned group (no problem listed) into the store: home first (revision 1), then the mirrors.</summary>
    public async Task<IReadOnlyList<(ImportItem Item, string? Problem)>> ImportAsync(IReadOnlyList<ImportItem> items, CancellationToken ct = default)
    {
        var results = new List<(ImportItem, string?)>();
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_lock) _machines = machines();
            foreach (var item in items)
            {
                if (item.Problem is not null) { results.Add((item, item.Problem)); continue; }
                results.Add((item, await CreateCoreAsync(item.Text, item.Id, item.HomeMachineId!, item.Key, "import", $"Imported from a group file ({item.Key}.md)", ct).ConfigureAwait(false)));
            }
            await DiscoverAsync(ct).ConfigureAwait(false);
        }
        finally { _gate.Release(); }
        Announce();
        return results;
    }

    /// <summary>Makes a new group in the store with its home on <paramref name="homeMachineId"/>. Returns why not, or null.</summary>
    public async Task<string?> CreateAsync(string text, string homeMachineId, Func<string>? random = null, CancellationToken ct = default)
    {
        var parsed = GroupFileParser.Parse(text, "group.md");
        if (parsed.Group is null) return parsed.Error;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_lock) _machines = machines();
            var result = await CreateCoreAsync(text, StorePaths.NewId(parsed.Group.Name, random), homeMachineId, null, "create", $"Created “{parsed.Group.Name}”", ct).ConfigureAwait(false);
            await DiscoverAsync(ct).ConfigureAwait(false);
            return result;
        }
        finally
        {
            _gate.Release();
            Announce();
        }
    }

    private async Task<string?> CreateCoreAsync(string text, string id, string homeMachineId, string? importedFrom, string action, string detail, CancellationToken ct)
    {
        if (Machine(homeMachineId) is not { Online: true } home) return "its home machine isn't connected";
        var me1 = me();
        string stored;
        try { stored = GroupFileEditor.SetStoreKeys(text, id, home.FileName); }
        catch (GroupEditException e) { return e.Message; }
        var group = GroupFileParser.Parse(stored, "group.md").Group;
        try
        {
            var homePath = await home.Files.HomeAsync(ct).ConfigureAwait(false);
            if (await home.Files.StatAsync(StorePaths.GroupFile(homePath, id), ct).ConfigureAwait(false) is not null) return $"{id} already exists on {home.Label}";
            await home.Files.MkdirAsync(StorePaths.GroupDir(homePath, id), ct).ConfigureAwait(false);
            await home.Files.WriteTextAsync(StorePaths.GroupFile(homePath, id), stored, ct).ConfigureAwait(false);
            var stamp = (await home.Files.StatAsync(StorePaths.GroupFile(homePath, id), ct).ConfigureAwait(false))?.Stamp;
            var meta = new GroupMeta(id, 1, me1.Id, me1.Name, _now(), stamp, new Dictionary<string, string>(), 1, importedFrom);
            var targets = (group?.Members ?? []).Select(m => Machine(m.Machine)).OfType<StoreMachine>().Concat(_machines.Where(m => m.WantsCopies))
                .Where(m => m.Id != home.Id && m.Online).DistinctBy(m => m.Id).ToList();
            var (boards, failed) = await MirrorAsync(id, targets, stored, meta, group, ct).ConfigureAwait(false);
            meta = meta with { Boards = boards };
            await home.Files.WriteTextAsync(StorePaths.Meta(homePath, id), meta.ToText(), ct).ConfigureAwait(false);
            await ActivityLog.AppendAsync(home.Files, StorePaths.Activity(homePath, id), new ActivityEntry(_now(), me1.Name, action,
                detail + (failed.Count > 0 ? $"; not copied to {string.Join(", ", failed)}" : "")), ct: ct).ConfigureAwait(false);
            return null;
        }
        catch (MachineFilesException e) { return $"Couldn't write to {home.Label}: {e.Message}"; }
    }

    // ---- members followed by their permanent agent id ----

    /// <summary>What the last member check found for each member of the group (empty before the first check).</summary>
    public IReadOnlyList<MemberLink> Links(string id) { lock (_lock) return _links.GetValueOrDefault(id) ?? []; }

    /// <summary>Is the member's agent missing from its machine, as the last member check found (its profile gone and its id nowhere)?</summary>
    public bool NotFound(string id, GroupMember member) =>
        Links(id).Any(l => l.Kind == MemberLinkKind.NotFound && l.Member.Profile.Equals(member.Profile, StringComparison.OrdinalIgnoreCase)
            && l.Member.Machine.Trim().Equals(member.Machine.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Checks every group's members against their machines' agents (<see cref="MemberLinks"/>) and writes, through the home and
    /// once per group, what it found: an id for each member that had none (its agent's, made if absent) and the new profile and reach of
    /// each member whose agent was renamed. An older file's display names are dropped in the same write. A group that is read-only (home
    /// offline) is checked but never written; machines that are offline are never concluded about. Activity gets one line per write.</summary>
    public async Task ReconcileMembersAsync(Func<string>? newId = null, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            foreach (var g in Groups.Where(g => g.Group is not null))
            {
                IReadOnlyList<StoreMachine> list;
                lock (_lock) list = _machines;
                var links = await MemberLinks.CheckAsync(g.Group!, list, newId, ct).ConfigureAwait(false);
                lock (_lock) _links[g.Id] = links;
                var writes = links.Where(l => l.Kind is MemberLinkKind.SetId or MemberLinkKind.Relink).ToList();
                if (writes.Count == 0 || !g.Editable) continue;
                string Change(string text)
                {
                    foreach (var w in writes) text = GroupFileEditor.SetMemberIdentity(text, w.Member.Profile, w.Member.Machine, w.Profile!, w.AgentId);
                    return GroupFileEditor.DropDisplayNames(text);
                }
                var renamed = writes.Where(w => w.Kind == MemberLinkKind.Relink).Select(w => $"{w.Member.Label} was renamed {GroupMembership.Reach(w.Member.Machine, w.Profile!)}; group updated").ToList();
                var given = writes.Where(w => w.Kind == MemberLinkKind.SetId).Select(w => w.Member.Label).ToList();
                var said = string.Join("; ", renamed.Concat(given.Count == 0 ? [] : [$"Gave {string.Join(", ", given)} {(given.Count == 1 ? "its" : "their")} permanent agent id"]));
                await CommitCoreAsync(g.Id, Change, renamed.Count > 0 ? "rename" : "agent-id", said, ct).ConfigureAwait(false);
            }
        }
        finally { _gate.Release(); }
        Announce();
    }

    // ---- the activity log ----

    /// <summary>Adds a line to the group's activity log on its home. Returns why not (home offline), or null.</summary>
    public async Task<string?> LogAsync(string id, string action, string detail, CancellationToken ct = default)
    {
        if (Find(id) is not { } g) return "not a store group";
        if (Machine(g.HomeMachineId) is not { Online: true } home || HomeOf(home.Id) is not { } homePath) return $"Home ({g.Home}) offline";
        var result = await ActivityLog.AppendAsync(home.Files, StorePaths.Activity(homePath, g.Id), new ActivityEntry(_now(), me().Name, action, detail), ct: ct).ConfigureAwait(false);
        return result;
    }

    /// <summary>The group's activity, newest first, read from its home (or the copy shown, when the home is offline).</summary>
    public async Task<IReadOnlyList<ActivityEntry>> ActivityAsync(string id, CancellationToken ct = default)
    {
        if (Find(id) is not { } g) return [];
        var at = Machine(g.Editable ? g.HomeMachineId : g.SourceMachineId);
        if (at is null || HomeOf(at.Id) is not { } home) return [];
        try { return ActivityLog.Parse(await at.Files.ReadTextAsync(StorePaths.Activity(home, g.Id), ct).ConfigureAwait(false)); }
        catch (MachineFilesException) { return []; }
    }
}
