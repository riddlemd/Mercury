using Mercury.Core.Groups.Store;

namespace Mercury.Core.Groups.Requests;

/// <summary>What carrying out an approved request came to: the one line the asking agent and the card show.</summary>
public sealed record CollabRunResult(bool Ok, string Text);

/// <summary>Carries out an approved request with the flows Mercury already has (add member, remove member, new group).</summary>
public interface ICollabRequestRunner
{
    Task<CollabRunResult> RunAsync(CollabRequest request, CancellationToken ct);
}

public enum CollabRequestPhase { Waiting, Running }

/// <summary>A request waiting for the person (or being carried out), with the machine whose folder it was found in.</summary>
public sealed record PendingCollabRequest(CollabRequest Request, string MachineId, string MachineLabel, string Home, CollabRequestPhase Phase, string? Problem);

/// <summary>A request that was answered, kept on screen until dismissed.</summary>
public sealed record FinishedCollabRequest(CollabRequest Request, string MachineLabel, CollabRequestState State, string Text);

/// <summary>
/// Reads the request folders of every online machine, keeps what is waiting for the person, and writes the answer back.
/// Never approves on its own: the work runs only from <see cref="ApproveAsync"/>, which the card's button calls. Before it acts it
/// reads the result file again, so a second Mercury that already answered wins and nothing runs twice.
/// </summary>
public sealed class CollabRequestEngine(Func<IReadOnlyList<StoreMachine>> machines, ICollabRequestRunner runner, Func<InstanceIdentity> identity, Func<DateTimeOffset>? now = null)
{
    /// <summary>A request older than this is never asked about: its agent stopped waiting long ago.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(2);

    private readonly Lock _lock = new();
    private readonly Dictionary<string, PendingCollabRequest> _pending = [];
    private readonly List<FinishedCollabRequest> _finished = [];
    private readonly HashSet<string> _answered = [];
    private readonly Func<DateTimeOffset> _now = now ?? (() => DateTimeOffset.UtcNow);

    public event Action? Changed;

    public IReadOnlyList<PendingCollabRequest> Pending { get { lock (_lock) return [.. _pending.Values.OrderBy(p => p.Request.CreatedAt).ThenBy(p => p.Request.Id, StringComparer.Ordinal)]; } }

    public IReadOnlyList<FinishedCollabRequest> Finished { get { lock (_lock) return [.. _finished]; } }

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        var changed = false;
        foreach (var machine in machines())
        {
            if (!machine.Online) continue;
            try { changed |= await ReadMachineAsync(machine, ct).ConfigureAwait(false); }
            // One machine that doesn't answer (or answers oddly) must not hide another machine's requests.
            catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { }
        }
        if (changed) Changed?.Invoke();
    }

    private async Task<bool> ReadMachineAsync(StoreMachine machine, CancellationToken ct)
    {
        var home = await machine.Files.HomeAsync(ct).ConfigureAwait(false);
        var entries = await machine.Files.ListAsync(CollabRequestFiles.Folder(home), ct).ConfigureAwait(false) ?? [];
        var names = entries.Where(e => !e.IsDirectory).Select(e => e.Name).ToHashSet(StringComparer.Ordinal);
        var waiting = names.Where(n => n.EndsWith(".json", StringComparison.Ordinal) && !n.EndsWith(".result.json", StringComparison.Ordinal))
            .Select(n => n[..^5]).Where(id => CollabRequestFiles.ValidId(id) && !names.Contains(id + ".result.json")).ToList();
        var changed = false;
        foreach (var id in waiting)
        {
            lock (_lock) if (_pending.ContainsKey(id) || _answered.Contains(id)) continue;
            var request = CollabRequestFiles.Parse(await machine.Files.ReadTextAsync(CollabRequestFiles.Request(home, id), ct).ConfigureAwait(false));
            if (request is null || (request.CreatedAt != DateTimeOffset.MinValue && _now() - request.CreatedAt > MaxAge)) continue;
            lock (_lock) _pending[id] = new PendingCollabRequest(request, machine.Id, machine.Label, home, CollabRequestPhase.Waiting, null);
            changed = true;
        }
        // A request whose file is gone, or that someone else answered, is no longer ours to ask about (unless it is running now).
        List<string> gone;
        lock (_lock) gone = [.. _pending.Values.Where(p => p.MachineId == machine.Id && p.Phase == CollabRequestPhase.Waiting && !waiting.Contains(p.Request.Id)).Select(p => p.Request.Id)];
        foreach (var id in gone) lock (_lock) { _pending.Remove(id); changed = true; }
        return changed;
    }

    /// <summary>The person approved: write "approved", run the request, write how it went.</summary>
    public async Task ApproveAsync(string id, CancellationToken ct = default)
    {
        if (!Begin(id, out var item)) return;
        var machine = machines().FirstOrDefault(m => m.Id == item.MachineId);
        if (machine is null || !machine.Online) { Fail(id, $"{item.MachineLabel} isn't connected, so Mercury can't answer the agent there."); return; }
        var resultPath = CollabRequestFiles.Result(item.Home, id);
        try
        {
            if (CollabRequestFiles.ParseResult(await machine.Files.ReadTextAsync(resultPath, ct).ConfigureAwait(false)) is { } already)
            {
                Finish(item, already.State, $"Already answered by {already.By ?? "another Mercury"} ({already.State.ToString().ToLowerInvariant()}).");
                return;
            }
            await Write(machine, item, CollabRequestState.Approved, null, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Fail(id, $"Couldn't answer on {item.MachineLabel}: {e.Message}");
            return;
        }

        CollabRunResult run;
        try { run = await runner.RunAsync(item.Request, ct).ConfigureAwait(false); }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) { run = new CollabRunResult(false, e.Message); }

        var state = run.Ok ? CollabRequestState.Done : CollabRequestState.Failed;
        var text = run.Text;
        try { await Write(machine, item, state, run.Text, ct).ConfigureAwait(false); }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            text = $"{run.Text} Mercury couldn't tell the asking agent ({e.Message}).";
        }
        Finish(item, state, text);
    }

    /// <summary>The person declined: write "declined" with the reason (a default when none was typed). Nothing runs.</summary>
    public async Task DeclineAsync(string id, string? reason, CancellationToken ct = default)
    {
        if (!Begin(id, out var item)) return;
        var machine = machines().FirstOrDefault(m => m.Id == item.MachineId);
        try
        {
            if (machine is null || !machine.Online) throw new MachineFilesException($"{item.MachineLabel} isn't connected");
            await Write(machine, item, CollabRequestState.Declined, string.IsNullOrWhiteSpace(reason) ? "The user declined it." : reason.Trim(), ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Fail(id, $"Couldn't answer on {item.MachineLabel}: {e.Message}");
            return;
        }
        lock (_lock) { _pending.Remove(id); _answered.Add(id); }
        Changed?.Invoke();
    }

    /// <summary>Drops a finished card.</summary>
    public void Dismiss(string id)
    {
        lock (_lock) _finished.RemoveAll(f => f.Request.Id == id);
        Changed?.Invoke();
    }

    // Moves a waiting request to Running (once: a second press finds it running and does nothing).
    private bool Begin(string id, out PendingCollabRequest item)
    {
        lock (_lock)
        {
            if (!_pending.TryGetValue(id, out var found) || found.Phase != CollabRequestPhase.Waiting) { item = null!; return false; }
            item = _pending[id] = found with { Phase = CollabRequestPhase.Running, Problem = null };
        }
        Changed?.Invoke();
        return true;
    }

    private void Fail(string id, string problem)
    {
        lock (_lock) if (_pending.TryGetValue(id, out var p)) _pending[id] = p with { Phase = CollabRequestPhase.Waiting, Problem = problem };
        Changed?.Invoke();
    }

    private void Finish(PendingCollabRequest item, CollabRequestState state, string text)
    {
        lock (_lock)
        {
            _pending.Remove(item.Request.Id);
            _answered.Add(item.Request.Id);
            _finished.Add(new FinishedCollabRequest(item.Request, item.MachineLabel, state, text));
            if (_finished.Count > 5) _finished.RemoveAt(0);
        }
        Changed?.Invoke();
    }

    private Task Write(StoreMachine machine, PendingCollabRequest item, CollabRequestState state, string? reason, CancellationToken ct) =>
        machine.Files.WriteTextAsync(CollabRequestFiles.Result(item.Home, item.Request.Id), CollabRequestFiles.ResultJson(item.Request.Id, state, reason, identity(), _now()), ct);
}
