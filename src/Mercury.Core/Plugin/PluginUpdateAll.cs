using System.Diagnostics;

namespace Mercury.Core.Plugin;

public enum UpdateAllPhase { None, Confirm, Running, Finished }

/// <summary>Where one machine is in an Update all: each line the person sees.</summary>
public enum MachineStep { Queued, Checking, Updating, WaitingForOthers, WaitingForAgents, Restarting, CheckingGateway, Done, NeedsYou }

public sealed record MachineStepLine(string Id, string Label, MachineStep Step, string Text);

/// <summary>
/// "Update all": one confirm listing every machine whose plugin is out of date or still being read, then each machine runs its own
/// update (install, wait until its agents are idle, restart, check the gateway came back whole) side by side, with one status line
/// each and one summary at the end. A machine still being read joins when its read ends (out of date: updated; current: "Already
/// current"; unreachable: needs the person). This device's gateway restart is held until every other machine has finished installing,
/// so the restart can't cut their installs short. The run is saved while it lasts, so a Mercury that died mid-run (its own gateway
/// restarting can do that) resumes it. Offered only when two or more machines are involved and one is known to be out of date; one
/// machine keeps its own Update button. Rules: <c>docs/mercury-plugin.md</c>.
/// </summary>
public sealed class PluginUpdateAll(Func<IReadOnlyList<MachinePlugin>> plugins, UpdateRunStore? store = null)
{
    private enum Result { None, AlreadyCurrent, Offline }

    private sealed class Entry
    {
        /// <summary>Counted although its read hadn't shown a gap when the person confirmed.</summary>
        public bool Joined;

        /// <summary>Waiting for the machine's read to end.</summary>
        public volatile bool Pending;

        /// <summary>Read the machine again first (after a restart of Mercury, a remembered "ready" may be stale).</summary>
        public bool Recheck;

        public volatile bool Started;
        public volatile Result Outcome;
        public TaskCompletionSource Installed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private readonly Lock _lock = new();
    private volatile Dictionary<string, Entry> _entries = [];

    public UpdateAllPhase Phase { get; private set; }

    /// <summary>The machines the confirm listed (kept while it runs and for its summary).</summary>
    public IReadOnlyList<MachinePlugin> Machines { get; private set; } = [];

    /// <summary>The run was picked up again after Mercury restarted.</summary>
    public bool Resumed { get; private set; }

    public Func<DateTimeOffset> Clock { get; set; } = () => DateTimeOffset.UtcNow;

    /// <summary>A saved run older than this is dropped, not resumed: what it was waiting for has long since passed.</summary>
    public TimeSpan MaxRunAge { get; set; } = TimeSpan.FromHours(2);

    /// <summary>How long a machine that isn't connected is waited for before its line says it is offline.</summary>
    public TimeSpan ConnectWait { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>How often a machine still being read is looked at.</summary>
    public TimeSpan Poll { get; set; } = TimeSpan.FromSeconds(1);

    public event Action? Changed;

    /// <summary>A line for the peer log: the machine's label (or "mercury" for the run) and what happened.</summary>
    public event Action<string, string>? Logged;

    /// <summary>Connected, its plugin not read yet (or being read), and no flow of its own running: it may turn out out of date.</summary>
    public static bool StillChecking(MachinePlugin p) =>
        p.Settled == PluginState.Unknown && p.Gate == PluginGate.Checking && p.Phase is PluginPhase.None or PluginPhase.Done or PluginPhase.Failed;

    /// <summary>Machines out of date, or still being read, whose own flow isn't running or waiting on the person.</summary>
    public static IReadOnlyList<MachinePlugin> Candidates(IEnumerable<MachinePlugin> all) =>
        [.. all.Where(p => (p.Settled == PluginState.Outdated || StillChecking(p)) && p.Phase is PluginPhase.None or PluginPhase.Done or PluginPhase.Failed)];

    /// <summary>The machines an Update all would cover: two or more, at least one known to be out of date.</summary>
    public IReadOnlyList<MachinePlugin> Offered => Candidates(plugins()) is { Count: >= 2 } c && c.Any(p => p.Settled == PluginState.Outdated) ? c : [];

    /// <summary>Shows the one confirm; nothing is written until <see cref="ConfirmAsync"/>.</summary>
    public void Request()
    {
        if (Phase == UpdateAllPhase.Running || Offered is not { Count: >= 2 } offered) return;
        (Machines, Phase, Resumed) = (offered, UpdateAllPhase.Confirm, false);
        Raise();
    }

    /// <summary>The Updates window's Update all: the window already lists every machine it covers, so the button is the confirm.</summary>
    public Task StartAsync(CancellationToken ct = default)
    {
        Request();
        return ConfirmAsync(ct);
    }

    public void Cancel()
    {
        if (Phase != UpdateAllPhase.Confirm) return;
        (Machines, Phase) = ([], UpdateAllPhase.None);
        Raise();
    }

    /// <summary>The confirm's Update all: every listed machine runs its update at once; ends when each is done or needs the person.</summary>
    public async Task ConfirmAsync(CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (Phase != UpdateAllPhase.Confirm) return;
            Phase = UpdateAllPhase.Running;
        }
        var machines = Machines;
        var started = Clock();
        store?.Save(new UpdateRun(started, [.. machines.Select(p => new UpdateRunMachine(p.Id, p.Bundled))]));
        await RunAsync(machines, resumed: false, ct).ConfigureAwait(false);
    }

    /// <summary>At start: a run the last Mercury left unfinished (and not too old) continues. Each machine is read again (a machine half
    /// updated reads out of date and is run again; the install writes only what is missing), then goes on as in a fresh run.</summary>
    public async Task ResumeAsync(CancellationToken ct = default)
    {
        if (store?.Load() is not { } run) return;
        IReadOnlyList<MachinePlugin> machines;
        lock (_lock)
        {
            if (Phase != UpdateAllPhase.None) return;
            var age = Clock() - run.StartedAt;
            machines = age > MaxRunAge ? [] : [.. run.Machines.Select(m => plugins().FirstOrDefault(p => p.Id == m.Id)).OfType<MachinePlugin>()];
            if (machines.Count == 0)
            {
                store.Clear();
                Log("mercury", age > MaxRunAge ? $"update-all dropped a saved run: it is {age.TotalMinutes:0} minutes old" : "update-all dropped a saved run: none of its machines are known");
                return;
            }
            (Machines, Phase, Resumed) = (machines, UpdateAllPhase.Running, true);
        }
        await RunAsync(machines, resumed: true, ct).ConfigureAwait(false);
    }

    private async Task RunAsync(IReadOnlyList<MachinePlugin> machines, bool resumed, CancellationToken ct)
    {
        var entries = machines.ToDictionary(p => p.Id, p => new Entry
        {
            Joined = !resumed && p.Settled != PluginState.Outdated,
            Pending = resumed || p.State is PluginState.Unknown or PluginState.Checking,
            Recheck = resumed,
        });
        _entries = entries;
        var signals = machines.ToDictionary(p => p.Id, p => (Action)(() =>
        {
            // Past the install: what follows (the wait for idle agents, the restart) no longer needs the other machines to hold still.
            if (entries[p.Id].Started && p.Phase is not (PluginPhase.None or PluginPhase.Confirm or PluginPhase.Installing)) entries[p.Id].Installed.TrySetResult();
        }));
        foreach (var p in machines)
        {
            p.Changed += Raise;
            p.Changed += signals[p.Id];
        }
        Raise();
        Log("mercury", $"update-all {(resumed ? "resumed after Mercury restarted" : "started")}: machines={string.Join(",", machines.Select(p => p.Label))} target=v{machines[0].Bundled}"
            + (entries.Where(e => e.Value.Joined).Select(e => machines.First(p => p.Id == e.Key).Label).ToList() is { Count: > 0 } joined ? $" still-checking={string.Join(",", joined)}" : ""));
        try
        {
            await Task.WhenAll(machines.Select(p => RunOneAsync(p, entries, ct))).ConfigureAwait(false);
        }
        finally
        {
            foreach (var p in machines)
            {
                p.Changed -= Raise;
                p.Changed -= signals[p.Id];
            }
            // Cut short by Mercury leaving: the run stays saved so the next start goes on with it.
            if (!ct.IsCancellationRequested) store?.Clear();
            Phase = UpdateAllPhase.Finished;
            Log("mercury", "update-all finished: " + Summary);
            Raise();
        }
    }

    private async Task RunOneAsync(MachinePlugin p, Dictionary<string, Entry> entries, CancellationToken ct)
    {
        var entry = entries[p.Id];
        var held = false;
        try
        {
            if (entry.Pending)
            {
                var state = await SettleAsync(p, entry.Recheck, ct).ConfigureAwait(false);
                entry.Pending = false;
                if (state is null or PluginState.Failed)
                {
                    entry.Outcome = Result.Offline;
                    Log(p.Label, "update-all: offline, not updated");
                    Raise();
                    return;
                }
                if (state == PluginState.Current)
                {
                    if (entry.Joined)
                    {
                        entry.Outcome = Result.AlreadyCurrent;
                        Log(p.Label, "update-all: already current");
                    }
                    Raise();
                    return;
                }
                if (entry.Joined) Log(p.Label, $"update-all: finished checking, state={state}, joins the update");
                Raise();
            }
            if (p.IsLocal)
            {
                p.BeforeRestart = c => HoldForOthersAsync(p, entries, c);
                held = true;
            }
            entry.Started = true;
            // The update-all confirm listed them, so each machine's own confirm is skipped.
            await p.InstallAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            if (held) p.BeforeRestart = null;
            entry.Installed.TrySetResult();
        }
    }

    // This device's gateway restart can cut Mercury's own connections to every machine, so it waits until the others are installed.
    private async Task HoldForOthersAsync(MachinePlugin local, Dictionary<string, Entry> entries, CancellationToken ct)
    {
        var others = entries.Where(e => e.Key != local.Id).Select(e => e.Value.Installed.Task).ToList();
        if (others.All(t => t.IsCompleted)) return;
        Log(local.Label, "update-all: holding its restart until the other machines finished installing");
        await Task.WhenAll(others).WaitAsync(ct).ConfigureAwait(false);
        Log(local.Label, "update-all: the other machines finished installing, restarting its gateway");
    }

    // The machine's state once its read has ended; null when it isn't reachable (it stayed unconnected for <see cref="ConnectWait"/>).
    private async Task<PluginState?> SettleAsync(MachinePlugin p, bool recheck, CancellationToken ct)
    {
        var waited = Stopwatch.StartNew();
        if (recheck)
        {
            while (!p.IsConnected)
            {
                if (waited.Elapsed >= ConnectWait) return null;
                await Task.Delay(Poll, ct).ConfigureAwait(false);
            }
            await p.CheckAsync(ct).ConfigureAwait(false);
        }
        while (p.State is PluginState.Unknown or PluginState.Checking)
        {
            if (!p.IsConnected && waited.Elapsed >= ConnectWait) return null;
            await Task.Delay(Poll, ct).ConfigureAwait(false);
        }
        return p.State;
    }

    /// <summary>Closes the summary.</summary>
    public void Dismiss()
    {
        if (Phase != UpdateAllPhase.Finished) return;
        (Machines, Phase, Resumed) = ([], UpdateAllPhase.None, false);
        store?.Clear();
        Raise();
    }

    public IReadOnlyList<MachineStepLine> Lines => [.. Machines.Select(LineOf)];

    private MachineStepLine LineOf(MachinePlugin p)
    {
        var entry = _entries.GetValueOrDefault(p.Id);
        return entry switch
        {
            { Outcome: Result.AlreadyCurrent } => new(p.Id, p.Label, MachineStep.Done, "Already current"),
            { Outcome: Result.Offline } => new(p.Id, p.Label, MachineStep.NeedsYou, "Needs you: offline"),
            { Pending: true } => new(p.Id, p.Label, MachineStep.Checking, "Checking…"),
            _ when p.Holding => new(p.Id, p.Label, MachineStep.WaitingForOthers, "Waiting for the other machines to finish installing…"),
            _ => Line(p),
        };
    }

    /// <summary>One machine's status line: Updating, Waiting for agents, Restarting, Done, or Needs you with why.</summary>
    public static MachineStepLine Line(MachinePlugin p)
    {
        var (step, text) = p.Phase switch
        {
            PluginPhase.Installing => (MachineStep.Updating, "Updating…"),
            PluginPhase.WaitingForIdle => (MachineStep.WaitingForAgents, p.Work is null ? "Checking for running agents…" : "Waiting for agents to finish"),
            PluginPhase.Restarting => (MachineStep.Restarting, "Restarting gateway…"),
            PluginPhase.CheckingGateway => (MachineStep.CheckingGateway, "Checking the gateway…"),
            _ when PluginWording.NeedsYou(p) is { } why => (MachineStep.NeedsYou, "Needs you: " + why),
            PluginPhase.Done => (MachineStep.Done, "Done"),
            // A done line that already cleared itself: the read after the install says whether it landed.
            _ when p.State == PluginState.Current => (MachineStep.Done, "Done"),
            _ => (MachineStep.Queued, "Starting…"),
        };
        return new(p.Id, p.Label, step, text);
    }

    /// <summary>"Updated 2 machines." or "Updated 1 of 2 machines. Laptop needs you."</summary>
    public string Summary
    {
        get
        {
            var lines = Lines;
            var needs = lines.Where(l => l.Step != MachineStep.Done).Select(l => l.Label).ToList();
            if (needs.Count == 0) return $"Updated {lines.Count} machines.";
            var who = needs.Count == 1 ? needs[0] : string.Join(", ", needs.Take(needs.Count - 1)) + " and " + needs[^1];
            return $"Updated {lines.Count - needs.Count} of {lines.Count} machines. {who} need{(needs.Count == 1 ? "s" : "")} you.";
        }
    }

    private void Raise() => Changed?.Invoke();

    private void Log(string machine, string line) => Logged?.Invoke(machine, line);
}

/// <summary>
/// "Keep the Mercury plugin up to date automatically" (off by default): a machine read as out of date is updated on its own when its
/// gateway has a service that brings it back, then restarted once its agents are idle, exactly as the person's Update would. Each
/// machine is tried once per bundled version while it stays out of date (a failure never loops); a read that finds it current clears
/// that. Machines without a service, or whose flow the person already started, are left to the person.
/// </summary>
public sealed class PluginAutoUpdate
{
    private readonly Lock _lock = new();
    private readonly HashSet<string> _tried = [];

    public bool Enabled { get; set; }

    /// <summary>A line for the log about what happened on a machine.</summary>
    public event Action<MachinePlugin, string>? Logged;

    public Task ConsiderAsync(MachinePlugin plugin, CancellationToken ct = default)
    {
        var key = plugin.Id + "\n" + plugin.Bundled;
        if (plugin.Settled != PluginState.Outdated)
        {
            // Only a readable answer clears it: a failed or unfinished read proves nothing.
            if (plugin.Settled is PluginState.Current or PluginState.NotInstalled or PluginState.TurnedOff)
                lock (_lock) _tried.Remove(key);
            return Task.CompletedTask;
        }
        if (!Enabled || plugin.Phase != PluginPhase.None) return Task.CompletedTask;
        lock (_lock)
            if (!_tried.Add(key)) return Task.CompletedTask;
        return RunAsync(plugin, ct);
    }

    private async Task RunAsync(MachinePlugin plugin, CancellationToken ct)
    {
        var plan = await plugin.ReadPlanAsync(ct).ConfigureAwait(false);
        if (plan != RestartPlan.Ready)
        {
            Log(plugin, "not updated automatically: " + (plan == RestartPlan.NeedsService ? "no service brings its gateway back" : "couldn't tell how its gateway runs"));
            return;
        }
        // The person may have opened the confirm while the plan was read.
        if (plugin.Phase != PluginPhase.None) return;
        Log(plugin, $"updating the Mercury plugin to v{plugin.Bundled} automatically");
        await plugin.InstallAsync(ct).ConfigureAwait(false);
        Log(plugin, "Mercury plugin updated automatically: " + PluginUpdateAll.Line(plugin).Text);
    }

    private void Log(MachinePlugin p, string line) => Logged?.Invoke(p, line);
}
