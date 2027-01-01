namespace Mercury.Core.Plugin;

public enum UpdateAllPhase { None, Confirm, Running, Finished }

/// <summary>Where one machine is in an Update all: each line the person sees.</summary>
public enum MachineStep { Queued, Updating, WaitingForAgents, Restarting, Done, NeedsYou }

public sealed record MachineStepLine(string Id, string Label, MachineStep Step, string Text);

/// <summary>
/// "Update all": one confirm listing every machine whose plugin is out of date, then each machine runs its own update (install, wait
/// until its agents are idle, restart) side by side, with one status line each and one summary at the end. Offered only when two or
/// more machines are out of date; one machine keeps its own Update button. Rules: <c>docs/mercury-plugin.md</c>.
/// </summary>
public sealed class PluginUpdateAll(Func<IReadOnlyList<MachinePlugin>> plugins)
{
    private readonly Lock _lock = new();

    public UpdateAllPhase Phase { get; private set; }

    /// <summary>The machines the confirm listed (kept while it runs and for its summary).</summary>
    public IReadOnlyList<MachinePlugin> Machines { get; private set; } = [];

    public event Action? Changed;

    /// <summary>Machines out of date whose own flow isn't running or waiting on the person.</summary>
    public static IReadOnlyList<MachinePlugin> Candidates(IEnumerable<MachinePlugin> all) =>
        [.. all.Where(p => p.State == PluginState.Outdated && p.Phase is PluginPhase.None or PluginPhase.Done or PluginPhase.Failed)];

    /// <summary>The machines an Update all would cover, or none when fewer than two need it.</summary>
    public IReadOnlyList<MachinePlugin> Offered => Candidates(plugins()) is { Count: >= 2 } c ? c : [];

    /// <summary>Shows the one confirm; nothing is written until <see cref="ConfirmAsync"/>.</summary>
    public void Request()
    {
        if (Phase == UpdateAllPhase.Running || Offered is not { Count: >= 2 } offered) return;
        (Machines, Phase) = (offered, UpdateAllPhase.Confirm);
        Raise();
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
        foreach (var p in machines) p.Changed += Raise;
        Raise();
        try
        {
            // The update-all confirm listed them, so each machine's own confirm is skipped.
            await Task.WhenAll(machines.Select(p => p.InstallAsync(ct))).ConfigureAwait(false);
        }
        finally
        {
            foreach (var p in machines) p.Changed -= Raise;
            Phase = UpdateAllPhase.Finished;
            Raise();
        }
    }

    /// <summary>Closes the summary.</summary>
    public void Dismiss()
    {
        if (Phase != UpdateAllPhase.Finished) return;
        (Machines, Phase) = ([], UpdateAllPhase.None);
        Raise();
    }

    public IReadOnlyList<MachineStepLine> Lines => [.. Machines.Select(Line)];

    /// <summary>One machine's status line: Updating, Waiting for agents, Restarting, Done, or Needs you with why.</summary>
    public static MachineStepLine Line(MachinePlugin p)
    {
        var (step, text) = p.Phase switch
        {
            PluginPhase.Installing => (MachineStep.Updating, "Updating…"),
            PluginPhase.WaitingForIdle => (MachineStep.WaitingForAgents, p.Work is null ? "Checking for running agents…" : "Waiting for agents to finish"),
            PluginPhase.Restarting => (MachineStep.Restarting, "Restarting gateway…"),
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
